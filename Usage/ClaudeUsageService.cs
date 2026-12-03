using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace AirBar.Usage;

/// <summary>One reading of the 5-hour session, for the popup's chart.</summary>
internal sealed record UsageHistoryPoint(DateTimeOffset ReadAt, double Percent);

/// <summary>What the Claude tile and its popup show: the latest reading, how fresh it is, and where the session is heading.</summary>
internal sealed record ClaudeUsageSnapshot(
    ClaudeUsageReading? Reading,
    DateTimeOffset? ReadAt,
    UsageProblem Problem,
    string? ProblemText,
    bool IsStale,
    DateTimeOffset? SessionLimitProjectedAt,
    double? SessionPercentPerHour,
    IReadOnlyList<UsageHistoryPoint> SessionHistory);

internal sealed class ClaudeUsageSettings
{
    public bool IsTileShown { get; set; } = true;
}

/// <summary>
/// Asks for Claude usage every 3 minutes (10 after a 429), keeps the last good reading when a request fails,
/// remembers the current 5-hour session's readings for the chart, and projects when the session would run out
/// at the pace of the last hour. Runs on the UI thread, like the rates service.
/// </summary>
internal sealed class ClaudeUsageService
{
    public const double WarningPercent = 60;
    public const double CriticalPercent = 75;

    private const int SessionHistoryLimit = 150;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RateLimitedPause = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PaceWindow = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan ShortestPaceSpan = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web);

    private readonly ClaudeUsageClient usageClient = new();
    private readonly DispatcherTimer pollTimer;
    private readonly List<UsageHistoryPoint> sessionHistory = [];
    private readonly string settingsPath;
    private readonly ClaudeUsageSettings usageSettings;
    private DateTimeOffset? sessionResetsAt;
    private DateTimeOffset nextPollAt = DateTimeOffset.MinValue;
    private bool isPolling;

    public ClaudeUsageService(string appDataFolder)
    {
        settingsPath = Path.Combine(appDataFolder, "claude-usage.json");
        usageSettings = ReadSettings(settingsPath);
        pollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        pollTimer.Tick += async (_, _) => await PollIfDueAsync();
        CurrentSnapshot = new ClaudeUsageSnapshot(null, null, UsageProblem.None, null, IsStale: false, null, null, []);
    }

    public event Action<ClaudeUsageSnapshot>? SnapshotChanged;

    public ClaudeUsageSnapshot CurrentSnapshot { get; private set; }

    public bool IsTileShown => usageSettings.IsTileShown;

    public bool IsPolling => isPolling;

    public void Start()
    {
        pollTimer.Start();
        _ = PollIfDueAsync();
    }

    public void SetTileShown(bool isTileShown)
    {
        usageSettings.IsTileShown = isTileShown;
        try
        {
            File.WriteAllText(settingsPath, JsonSerializer.Serialize(usageSettings, SettingsJson));
        }
        catch (Exception writeException) when (writeException is IOException or UnauthorizedAccessException)
        {
            // The choice holds for this run.
        }
    }

    /// <summary>Ask now, unless Anthropic just asked us to slow down.</summary>
    public Task RefreshNowAsync()
    {
        if (CurrentSnapshot.Problem != UsageProblem.RateLimited)
        {
            nextPollAt = DateTimeOffset.MinValue;
        }

        return PollIfDueAsync();
    }

    public static string? DescribeProblem(UsageProblem usageProblem) => usageProblem switch
    {
        UsageProblem.NotSignedIn => "Sign in to Claude Code to see usage.",
        UsageProblem.SignInExpired => "The sign-in has expired; using Claude Code renews it.",
        UsageProblem.SignInRejected => "Anthropic did not accept the sign-in; sign in to Claude Code again.",
        UsageProblem.RateLimited => "Anthropic asked to slow down; trying again in 10 minutes.",
        UsageProblem.Unreachable => "Couldn’t reach Anthropic; trying again shortly.",
        UsageProblem.UnexpectedReply => "Anthropic answered in an unexpected way.",
        _ => null,
    };

    private async Task PollIfDueAsync()
    {
        DateTimeOffset now = DateTimeOffset.Now;
        if (isPolling || now < nextPollAt)
        {
            RefreshStaleness(now);
            return;
        }

        isPolling = true;
        try
        {
            (ClaudeUsageReading? usageReading, UsageProblem usageProblem) = await usageClient.FetchAsync(CancellationToken.None);
            nextPollAt = now + (usageProblem == UsageProblem.RateLimited ? RateLimitedPause : PollInterval);
            if (usageReading is not null)
            {
                RememberSessionReading(usageReading.Session, now);
                double? percentPerHour = SessionPercentPerHour(usageReading.Session, now);
                Publish(new ClaudeUsageSnapshot(
                    usageReading,
                    now,
                    UsageProblem.None,
                    null,
                    IsStale: false,
                    ProjectSessionLimit(usageReading.Session, percentPerHour, now),
                    percentPerHour,
                    sessionHistory.ToArray()));
            }
            else
            {
                // Keep showing the last good numbers, marked stale once they are old.
                ClaudeUsageSnapshot lastSnapshot = CurrentSnapshot;
                bool isStale = lastSnapshot.ReadAt is null || now - lastSnapshot.ReadAt >= StaleAfter;
                Publish(lastSnapshot with { Problem = usageProblem, ProblemText = DescribeProblem(usageProblem), IsStale = isStale });
            }
        }
        finally
        {
            isPolling = false;
        }
    }

    private void RefreshStaleness(DateTimeOffset now)
    {
        ClaudeUsageSnapshot lastSnapshot = CurrentSnapshot;
        bool isStale = lastSnapshot.ReadAt is not null && now - lastSnapshot.ReadAt >= StaleAfter;
        if (isStale != lastSnapshot.IsStale)
        {
            Publish(lastSnapshot with { IsStale = isStale });
        }
    }

    private void RememberSessionReading(UsageLimit? sessionLimit, DateTimeOffset now)
    {
        if (sessionLimit is null)
        {
            return;
        }

        // A new 5-hour window (another reset time, or usage that went down) starts the chart and the pace over.
        bool hasWindowChanged = sessionLimit.ResetsAt != sessionResetsAt
            || (sessionHistory.Count > 0 && sessionLimit.Percent < sessionHistory[^1].Percent);
        if (hasWindowChanged)
        {
            sessionHistory.Clear();
            sessionResetsAt = sessionLimit.ResetsAt;
        }

        sessionHistory.Add(new UsageHistoryPoint(now, sessionLimit.Percent));
        if (sessionHistory.Count > SessionHistoryLimit)
        {
            sessionHistory.RemoveAt(0);
        }
    }

    /// <summary>How fast the session has been filling over the last hour, in percent per hour.</summary>
    private double? SessionPercentPerHour(UsageLimit? sessionLimit, DateTimeOffset now)
    {
        if (sessionLimit is null)
        {
            return null;
        }

        UsageHistoryPoint? paceStart = sessionHistory.Find(historyPoint => now - historyPoint.ReadAt <= PaceWindow);
        if (paceStart is null || now - paceStart.ReadAt < ShortestPaceSpan)
        {
            return null;
        }

        return Math.Max(0, (sessionLimit.Percent - paceStart.Percent) / (now - paceStart.ReadAt).TotalHours);
    }

    /// <summary>When the session reaches 100% at the current pace, if that comes before it resets.</summary>
    private static DateTimeOffset? ProjectSessionLimit(UsageLimit? sessionLimit, double? percentPerHour, DateTimeOffset now)
    {
        if (sessionLimit?.ResetsAt is null || percentPerHour is not > 0)
        {
            return null;
        }

        DateTimeOffset projectedLimitAt = now + TimeSpan.FromHours((100 - sessionLimit.Percent) / percentPerHour.Value);
        return projectedLimitAt < sessionLimit.ResetsAt ? projectedLimitAt : null;
    }

    private void Publish(ClaudeUsageSnapshot usageSnapshot)
    {
        CurrentSnapshot = usageSnapshot;
        SnapshotChanged?.Invoke(usageSnapshot);
    }

    private static ClaudeUsageSettings ReadSettings(string settingsPath)
    {
        try
        {
            return File.Exists(settingsPath)
                ? JsonSerializer.Deserialize<ClaudeUsageSettings>(File.ReadAllText(settingsPath), SettingsJson) ?? new ClaudeUsageSettings()
                : new ClaudeUsageSettings();
        }
        catch (Exception readException) when (readException is IOException or JsonException or UnauthorizedAccessException)
        {
            return new ClaudeUsageSettings();
        }
    }
}
