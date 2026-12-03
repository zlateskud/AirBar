using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace AirBar;

/// <summary>
/// Fetches what the page cannot fetch itself: the Radio Record API sends no CORS headers,
/// ICY "now playing" metadata is only readable from the raw stream bytes, and YouTube's
/// channel feeds (new releases) need parsing plus a check that drops Shorts.
/// </summary>
internal static partial class NetworkBridge
{
    private static readonly string[] AllowedCatalogHosts = ["www.radiorecord.ru", "api.kissfm.md"];
    private static readonly string[] AllowedStreamHostSuffixes =
        ["kissfm.ro", "kissfm.md", "onefm.ro", "magicfm.ro", "rockfm.ro", "hostingradio.ru"];

    private static readonly HttpClient CatalogHttpClient = CreateHttpClient(TimeSpan.FromSeconds(20));
    private static readonly HttpClient StreamHttpClient = CreateHttpClient(TimeSpan.FromSeconds(12));
    private static readonly HttpClient YoutubePageHttpClient = CreateYoutubePageHttpClient();
    private static readonly ConcurrentDictionary<string, bool> IsShortByVideoId = new();
    private static readonly SemaphoreSlim ShortCheckGate = new(4);
    private static readonly JsonSerializerOptions PageJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly XNamespace AtomNamespace = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace YoutubeNamespace = "http://www.youtube.com/xml/schemas/2015";
    private static readonly XNamespace MediaNamespace = "http://search.yahoo.com/mrss/";
    private static readonly string[] YoutubeLinkHosts = ["youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com", "youtu.be"];

    public static async Task<string> GetCatalogTextAsync(string catalogUrl)
    {
        Uri catalogUri = RequireAllowedUri(catalogUrl, host => AllowedCatalogHosts.Contains(host));
        return await CatalogHttpClient.GetStringAsync(catalogUri);
    }

    public static async Task<string?> ReadStreamTitleAsync(string streamUrl)
    {
        Uri streamUri = RequireAllowedUri(streamUrl,
            host => AllowedStreamHostSuffixes.Any(suffix => host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal)));

        using var timeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var icyRequest = new HttpRequestMessage(HttpMethod.Get, streamUri);
        icyRequest.Headers.Add("Icy-MetaData", "1");
        using HttpResponseMessage icyReply = await StreamHttpClient.SendAsync(
            icyRequest, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
        icyReply.EnsureSuccessStatusCode();

        string? metaIntervalHeader =
            (icyReply.Headers.TryGetValues("icy-metaint", out var replyHeaderValues) ? replyHeaderValues.FirstOrDefault() : null)
            ?? (icyReply.Content.Headers.TryGetValues("icy-metaint", out var contentHeaderValues) ? contentHeaderValues.FirstOrDefault() : null);
        if (!int.TryParse(metaIntervalHeader, out int metaInterval) || metaInterval <= 0)
        {
            return null;
        }

        await using Stream audioStream = await icyReply.Content.ReadAsStreamAsync(timeoutSource.Token);
        await ReadExactlyAsync(audioStream, metaInterval, timeoutSource.Token);
        byte[] metadataLengthByte = await ReadExactlyAsync(audioStream, 1, timeoutSource.Token);
        int metadataLength = metadataLengthByte[0] * 16;
        if (metadataLength == 0)
        {
            return null;
        }

        byte[] metadataBytes = await ReadExactlyAsync(audioStream, metadataLength, timeoutSource.Token);
        string metadataText = Encoding.UTF8.GetString(metadataBytes).TrimEnd('\0');
        Match streamTitleMatch = StreamTitlePattern().Match(metadataText);
        return streamTitleMatch.Success ? streamTitleMatch.Groups["title"].Value.Trim() : null;
    }

    /// <summary>
    /// A channel's latest uploads from YouTube's public feed (no API key), as JSON for the page.
    /// Uploads newer than <paramref name="maxAgeDays"/> are checked against /shorts/ so Shorts can be dropped.
    /// </summary>
    public static async Task<string> GetYoutubeFeedJsonAsync(string channelId, int maxAgeDays)
    {
        if (!ChannelIdPattern().IsMatch(channelId))
        {
            throw new InvalidOperationException($"Not a channel id: {channelId}");
        }

        string feedText = await CatalogHttpClient.GetStringAsync($"https://www.youtube.com/feeds/videos.xml?channel_id={channelId}");
        XElement feedRoot = XDocument.Parse(feedText).Root ?? throw new InvalidOperationException("Empty feed");
        string channelTitle = feedRoot.Element(AtomNamespace + "title")?.Value ?? string.Empty;
        DateTimeOffset oldestPublished = DateTimeOffset.UtcNow.AddDays(-maxAgeDays);

        var feedUploads = new List<FeedUpload>();
        foreach (XElement feedEntry in feedRoot.Elements(AtomNamespace + "entry"))
        {
            string videoId = feedEntry.Element(YoutubeNamespace + "videoId")?.Value ?? string.Empty;
            if (!DateTimeOffset.TryParse(feedEntry.Element(AtomNamespace + "published")?.Value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out DateTimeOffset publishedAt)
                || publishedAt < oldestPublished
                || !VideoIdPattern().IsMatch(videoId))
            {
                continue;
            }

            string viewsText = feedEntry.Element(MediaNamespace + "group")?.Element(MediaNamespace + "community")
                ?.Element(MediaNamespace + "statistics")?.Attribute("views")?.Value ?? "0";
            feedUploads.Add(new FeedUpload(
                VideoId: videoId,
                Title: feedEntry.Element(AtomNamespace + "title")?.Value ?? string.Empty,
                PublishedAt: publishedAt.ToUnixTimeMilliseconds(),
                Views: long.TryParse(viewsText, out long viewCount) ? viewCount : 0,
                IsShort: false));
        }

        FeedUpload[] checkedUploads = await Task.WhenAll(feedUploads.Select(async feedUpload =>
            feedUpload with { IsShort = await IsShortAsync(feedUpload.VideoId) }));
        return JsonSerializer.Serialize(new { channelId, channelTitle, uploads = checkedUploads }, PageJsonOptions);
    }

    /// <summary>
    /// Finds the channel behind any YouTube link: a video (watch, youtu.be, shorts), a /channel/ link or an @handle.
    /// Returns JSON <c>{ channelId, channelTitle }</c>.
    /// </summary>
    public static async Task<string> ResolveYoutubeChannelJsonAsync(string pastedLink)
    {
        string normalizedLink = pastedLink.Trim();
        if (normalizedLink.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedLink = "https://" + normalizedLink["http://".Length..];
        }
        else if (!normalizedLink.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedLink = "https://" + normalizedLink;
        }

        Uri linkUri = RequireAllowedUri(normalizedLink, host => YoutubeLinkHosts.Contains(host));
        string? channelId;
        Match channelPathMatch = ChannelPathPattern().Match(linkUri.AbsolutePath);
        if (channelPathMatch.Success)
        {
            channelId = channelPathMatch.Groups["channelId"].Value;
        }
        else
        {
            Uri channelPageUri = linkUri.AbsolutePath.StartsWith("/@", StringComparison.Ordinal)
                ? new Uri($"https://www.youtube.com{linkUri.AbsolutePath}")
                : await FindAuthorPageAsync(linkUri);
            string channelPage = await YoutubePageHttpClient.GetStringAsync(channelPageUri);
            Match externalIdMatch = ExternalIdPattern().Match(channelPage);
            channelId = externalIdMatch.Success ? externalIdMatch.Groups["channelId"].Value : null;
        }

        if (channelId is null)
        {
            throw new InvalidOperationException("Couldn't find the channel for that link.");
        }

        string feedText = await CatalogHttpClient.GetStringAsync($"https://www.youtube.com/feeds/videos.xml?channel_id={channelId}");
        string channelTitle = XDocument.Parse(feedText).Root?.Element(AtomNamespace + "title")?.Value ?? channelId;
        return JsonSerializer.Serialize(new { channelId, channelTitle }, PageJsonOptions);
    }

    private static async Task<Uri> FindAuthorPageAsync(Uri videoLinkUri)
    {
        string oembedUrl = "https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString(videoLinkUri.ToString());
        using JsonDocument oembedDocument = JsonDocument.Parse(await CatalogHttpClient.GetStringAsync(oembedUrl));
        string authorUrl = oembedDocument.RootElement.GetProperty("author_url").GetString() ?? string.Empty;
        return RequireAllowedUri(authorUrl, host => YoutubeLinkHosts.Contains(host));
    }

    /// <summary>A Short answers /shorts/{id} itself; a regular video redirects to /watch.</summary>
    private static async Task<bool> IsShortAsync(string videoId)
    {
        if (IsShortByVideoId.TryGetValue(videoId, out bool isKnownShort))
        {
            return isKnownShort;
        }

        await ShortCheckGate.WaitAsync();
        try
        {
            using var shortRequest = new HttpRequestMessage(HttpMethod.Head, $"https://www.youtube.com/shorts/{videoId}");
            using HttpResponseMessage shortReply = await YoutubePageHttpClient.SendAsync(shortRequest);
            bool isShort = shortReply.StatusCode == HttpStatusCode.OK;
            IsShortByVideoId[videoId] = isShort;
            return isShort;
        }
        catch (Exception shortCheckException) when (shortCheckException is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
        finally
        {
            ShortCheckGate.Release();
        }
    }

    private static HttpClient CreateYoutubePageHttpClient()
    {
        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var httpClient = new HttpClient(socketsHandler) { Timeout = TimeSpan.FromSeconds(12) };
        // Without a browser-like agent and the consent cookies YouTube answers with its consent wall.
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AirBar/1.0");
        httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        httpClient.DefaultRequestHeaders.Add("Cookie", "CONSENT=YES+1; SOCS=CAI");
        return httpClient;
    }

    private sealed record FeedUpload(string VideoId, string Title, long PublishedAt, long Views, bool IsShort);

    [GeneratedRegex("^UC[A-Za-z0-9_-]{22}$")]
    private static partial Regex ChannelIdPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdPattern();

    [GeneratedRegex("^/channel/(?<channelId>UC[A-Za-z0-9_-]{22})")]
    private static partial Regex ChannelPathPattern();

    [GeneratedRegex("\"externalId\":\"(?<channelId>UC[A-Za-z0-9_-]{22})\"")]
    private static partial Regex ExternalIdPattern();

    private static async Task<byte[]> ReadExactlyAsync(Stream sourceStream, int byteCount, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[byteCount];
        await sourceStream.ReadExactlyAsync(buffer, cancellationToken);
        return buffer;
    }

    private static Uri RequireAllowedUri(string candidateUrl, Func<string, bool> isAllowedHost)
    {
        if (!Uri.TryCreate(candidateUrl, UriKind.Absolute, out Uri? candidateUri)
            || candidateUri.Scheme != Uri.UriSchemeHttps
            || !isAllowedHost(candidateUri.Host.ToLowerInvariant()))
        {
            throw new InvalidOperationException($"URL not allowed: {candidateUrl}");
        }

        return candidateUri;
    }

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var socketsHandler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var httpClient = new HttpClient(socketsHandler) { Timeout = timeout };
        httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("AirBar/1.0");
        return httpClient;
    }

    [GeneratedRegex("StreamTitle='(?<title>.*?)';", RegexOptions.Singleline)]
    private static partial Regex StreamTitlePattern();
}
