using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AirBar.Usage;

/// <summary>One usage limit: the 5-hour session, the week, or a model's own weekly limit.</summary>
internal sealed record UsageLimit(string Label, double Percent, DateTimeOffset? ResetsAt);

/// <summary>What Anthropic reports for the signed-in Claude account.</summary>
internal sealed record ClaudeUsageReading(UsageLimit? Session, UsageLimit? Weekly, IReadOnlyList<UsageLimit> ModelWeeklyLimits, string? PlanName = null);

internal enum UsageProblem
{
    None,
    NotSignedIn,
    SignInExpired,
    SignInRejected,
    RateLimited,
    Unreachable,
    UnexpectedReply,
}

/// <summary>
/// Reads Claude Code's own sign-in (<c>~/.claude/.credentials.json</c>, written by the CLI and renewed by it as you
/// use it) and asks Anthropic for the same usage numbers the CLI's <c>/usage</c> shows. The token is only ever
/// sent to api.anthropic.com, and only read, never written: renewing it is left to Claude Code.
/// </summary>
internal sealed class ClaudeUsageClient
{
    private const string UsageUrl = "https://api.anthropic.com/api/oauth/usage";

    private static readonly HttpClient UsageHttpClient = CreateHttpClient();
    private static readonly string CredentialsPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", ".credentials.json");

    public async Task<(ClaudeUsageReading? Reading, UsageProblem Problem)> FetchAsync(CancellationToken cancellationToken)
    {
        (string? accessToken, long? expiresAtMilliseconds, string? planName) = ReadSignIn();
        if (accessToken is null)
        {
            return (null, UsageProblem.NotSignedIn);
        }

        if (expiresAtMilliseconds is not null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expiresAtMilliseconds)
        {
            return (null, UsageProblem.SignInExpired);
        }

        using var usageRequest = new HttpRequestMessage(HttpMethod.Get, UsageUrl);
        usageRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        usageRequest.Headers.Add("anthropic-beta", "oauth-2025-04-20");
        try
        {
            using HttpResponseMessage usageReply = await UsageHttpClient.SendAsync(usageRequest, cancellationToken);
            if (usageReply.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return (null, UsageProblem.SignInRejected);
            }

            if (usageReply.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return (null, UsageProblem.RateLimited);
            }

            if (!usageReply.IsSuccessStatusCode)
            {
                return (null, UsageProblem.Unreachable);
            }

            string usageJson = await usageReply.Content.ReadAsStringAsync(cancellationToken);
            ClaudeUsageReading? usageReading = ParseUsage(usageJson);
            return usageReading is null ? (null, UsageProblem.UnexpectedReply) : (usageReading with { PlanName = planName }, UsageProblem.None);
        }
        catch (Exception requestException) when (requestException is HttpRequestException or TaskCanceledException)
        {
            return (null, UsageProblem.Unreachable);
        }
        catch (JsonException)
        {
            return (null, UsageProblem.UnexpectedReply);
        }
    }

    /// <summary>The token, when it expires, and the plan's name ("max" → "Max"), which is not secret.</summary>
    private static (string? AccessToken, long? ExpiresAtMilliseconds, string? PlanName) ReadSignIn()
    {
        try
        {
            if (!File.Exists(CredentialsPath))
            {
                return (null, null, null);
            }

            using JsonDocument credentialsDocument = JsonDocument.Parse(File.ReadAllText(CredentialsPath));
            if (!credentialsDocument.RootElement.TryGetProperty("claudeAiOauth", out JsonElement oauthSignIn)
                || !oauthSignIn.TryGetProperty("accessToken", out JsonElement accessTokenElement)
                || accessTokenElement.ValueKind != JsonValueKind.String)
            {
                return (null, null, null);
            }

            long? expiresAtMilliseconds = oauthSignIn.TryGetProperty("expiresAt", out JsonElement expiresAtElement)
                && expiresAtElement.TryGetInt64(out long expiresAt) ? expiresAt : null;
            string? planName = oauthSignIn.TryGetProperty("subscriptionType", out JsonElement planElement) && planElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(planElement.GetString())
                ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(planElement.GetString()!.ToLowerInvariant())
                : null;
            return (accessTokenElement.GetString(), expiresAtMilliseconds, planName);
        }
        catch (Exception readException) when (readException is IOException or JsonException or UnauthorizedAccessException)
        {
            return (null, null, null);
        }
    }

    /// <summary>
    /// The newer <c>limits</c> list first (session, weekly, and per-model weekly limits such as Fable),
    /// with the older <c>five_hour</c> / <c>seven_day</c> buckets as a fallback.
    /// </summary>
    private static ClaudeUsageReading? ParseUsage(string usageJson)
    {
        using JsonDocument usageDocument = JsonDocument.Parse(usageJson);
        JsonElement usageRoot = usageDocument.RootElement;
        UsageLimit? sessionLimit = null;
        UsageLimit? weeklyLimit = null;
        var modelWeeklyLimits = new List<UsageLimit>();

        if (usageRoot.TryGetProperty("limits", out JsonElement limitEntries) && limitEntries.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement limitEntry in limitEntries.EnumerateArray())
            {
                string limitKind = limitEntry.TryGetProperty("kind", out JsonElement kindElement) ? kindElement.GetString() ?? string.Empty : string.Empty;
                // Anthropic's whole percent (34 for 33.4) is what Claude Code's /usage shows, so it comes first.
                double? limitPercent = ReadPercent(limitEntry, "percent") ?? ReadPercent(limitEntry, "percent_precise");
                if (limitPercent is null)
                {
                    continue;
                }

                DateTimeOffset? resetsAt = ReadResetTime(limitEntry);
                string? modelName = ReadModelName(limitEntry);
                if (modelName is not null)
                {
                    modelWeeklyLimits.Add(new UsageLimit(modelName, limitPercent.Value, resetsAt));
                }
                else if (limitKind == "session")
                {
                    sessionLimit = new UsageLimit("5h", limitPercent.Value, resetsAt);
                }
                else if (limitKind == "weekly_all")
                {
                    weeklyLimit = new UsageLimit("7d", limitPercent.Value, resetsAt);
                }
            }
        }

        sessionLimit ??= ReadBucket(usageRoot, "five_hour", "5h");
        weeklyLimit ??= ReadBucket(usageRoot, "seven_day", "7d");
        return sessionLimit is null && weeklyLimit is null ? null : new ClaudeUsageReading(sessionLimit, weeklyLimit, modelWeeklyLimits);
    }

    private static UsageLimit? ReadBucket(JsonElement usageRoot, string bucketName, string label)
    {
        if (!usageRoot.TryGetProperty(bucketName, out JsonElement usageBucket) || usageBucket.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        double? bucketPercent = ReadPercent(usageBucket, "utilization") ?? ReadPercent(usageBucket, "utilization_precise");
        return bucketPercent is null ? null : new UsageLimit(label, bucketPercent.Value, ReadResetTime(usageBucket));
    }

    private static double? ReadPercent(JsonElement usageEntry, string propertyName) =>
        usageEntry.TryGetProperty(propertyName, out JsonElement percentElement) && percentElement.ValueKind == JsonValueKind.Number
            && percentElement.TryGetDouble(out double usagePercent) && double.IsFinite(usagePercent) && usagePercent >= 0
            ? usagePercent
            : null;

    private static DateTimeOffset? ReadResetTime(JsonElement usageEntry) =>
        usageEntry.TryGetProperty("resets_at", out JsonElement resetElement) && resetElement.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(resetElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset resetsAt)
            ? resetsAt
            : null;

    private static string? ReadModelName(JsonElement limitEntry)
    {
        if (!limitEntry.TryGetProperty("scope", out JsonElement limitScope) || limitScope.ValueKind != JsonValueKind.Object
            || !limitScope.TryGetProperty("model", out JsonElement scopedModel) || scopedModel.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (string namePropertyName in new[] { "display_name", "id" })
        {
            if (scopedModel.TryGetProperty(namePropertyName, out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(nameElement.GetString()))
            {
                return nameElement.GetString();
            }
        }

        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var httpClient = new HttpClient(socketsHandler) { Timeout = TimeSpan.FromSeconds(20) };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("AirBar/1.0");
        return httpClient;
    }
}
