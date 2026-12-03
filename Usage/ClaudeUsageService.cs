using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace AirBar.Usage;

/// <summary>What the Claude tile shows: the latest reading, how fresh it is, and where the session is heading.</summary>
internal sealed record ClaudeUsageSnapshot(
    ClaudeUsageReading? Reading,
    DateTimeOffset? ReadAt,
    UsageProblem Problem,
    bool IsStale,
    DateTimeOffset? SessionLimitProjectedAt);

internal sealed class ClaudeUsageSettings
{
    public bool IsTileShown { get; set; } = true;
}

/// <summary>
/// Asks for Claude usage every 3 minutes (10 after a 429), keeps the last good reading when a request fails,
/// and projects when the 5-hour session would run out at the current pace.
/// Runs on the UI thread, like the rates service.
/// </summary>
internal sealed class ClaudeUsageService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RateLimitedPause = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PaceWindow = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan ShortestPaceSpan = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions SettingsJson = new(JsonSerializerDefaults.Web);

    private readonly ClaudeUsageClient usageClient = new();
    private readonly DispatcherTimer pollTimer;
    private readonly List<(DateTimeOffset ReadAt, double Percent)> sessionReadings = [];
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
        CurrentSnapshot = new ClaudeUsageSnapshot(null, null, UsageProblem.None, IsStale: false, null);
    }

    public event Action<ClaudeUsageSnapshot>? SnapshotChanged;

    public ClaudeUsageSnapshot CurrentSnapshot { get; private set; }

    public bool IsTileShown => usageSettings.IsTileShown;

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

    /// <summary>A click on the tile: ask now, unless Anthropic just asked us to slow down.</summary>
    public Task RefreshNowAsync()
    {
        if (CurrentSnapshot.Problem != UsageProblem.RateLimited)
        {
            nextPollAt = DateTimeOffset.MinValue;
        }

        return PollIfDueAsync();
    }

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
                Publish(new ClaudeUsageSnapshot(usageReading, now, UsageProblem.None, IsStale: false, ProjectSessionLimit(usageReading.Session, now)));
            }
            else
            {
                // Keep showing the last good numbers, marked stale once they are old.
                ClaudeUsageSnapshot lastSnapshot = CurrentSnapshot;
                bool isStale = lastSnapshot.ReadAt is null || now - lastSnapshot.ReadAt >= StaleAfter;
                Publish(lastSnapshot with { Problem = usageProblem, IsStale = isStale });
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

        // A new 5-hour window starts the pace over.
        if (sessionLimit.ResetsAt != sessionResetsAt || (sessionReadings.Count > 0 && sessionLimit.Percent < sessionReadings[^1].Percent))
        {
            sessionReadings.Clear();
            sessionResetsAt = sessionLimit.ResetsAt;
        }

        sessionReadings.Add((now, sessionLimit.Percent));
        sessionReadings.RemoveAll(sessionReading => now - sessionReading.ReadAt > PaceWindow);
    }

    /// <summary>When the session reaches 100% at the pace of the last hour, if that comes before it resets.</summary>
    private DateTimeOffset? ProjectSessionLimit(UsageLimit? sessionLimit, DateTimeOffset now)
    {
        if (sessionLimit?.ResetsAt is null || sessionReadings.Count < 2)
        {
            return null;
        }

        (DateTimeOffset firstReadAt, double firstPercent) = sessionReadings[0];
        TimeSpan paceSpan = now - firstReadAt;
        double percentGained = sessionLimit.Percent - firstPercent;
        if (paceSpan < ShortestPaceSpan || percentGained <= 0)
        {
            return null;
        }

        double percentPerMinute = percentGained / paceSpan.TotalMinutes;
        DateTimeOffset projectedLimitAt = now + TimeSpan.FromMinutes((100 - sessionLimit.Percent) / percentPerMinute);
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
