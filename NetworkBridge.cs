using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AirBar;

/// <summary>
/// Fetches what the page cannot fetch itself: the Radio Record API sends no CORS headers,
/// and ICY "now playing" metadata is only readable from the raw stream bytes.
/// </summary>
internal static partial class NetworkBridge
{
    private static readonly string[] AllowedCatalogHosts = ["www.radiorecord.ru", "api.kissfm.md"];
    private static readonly string[] AllowedStreamHostSuffixes =
        ["kissfm.ro", "kissfm.md", "onefm.ro", "magicfm.ro", "rockfm.ro", "hostingradio.ru"];

    private static readonly HttpClient CatalogHttpClient = CreateHttpClient(TimeSpan.FromSeconds(20));
    private static readonly HttpClient StreamHttpClient = CreateHttpClient(TimeSpan.FromSeconds(12));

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
