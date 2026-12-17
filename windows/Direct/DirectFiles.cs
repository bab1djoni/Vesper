using System.Net;
using System.Net.Http.Headers;

namespace Vesper;

internal static class DirectFiles
{
    internal static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(DownloadHttp.CreatePublicHandler())
        {
            MaxResponseContentBufferSize = 3 * 1024 * 1024,
            Timeout = System.Threading.Timeout.InfiniteTimeSpan
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(DownloadHttp.UserAgent);
        return client;
    }

    internal static async Task<StreamOption?> ProbeAsync(HttpClient client, Uri uri, string provider, int height, string voice,
        CancellationToken ct, long? expectedBytes = null)
    {
        if (!DownloadSources.TryValidateOnlineUrl(uri.AbsoluteUri, out var kind, out _, out _)
            || kind != OnlineDownloadKind.DirectMp4) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(0, 15);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var headers = response.Content.Headers;
            if (response.StatusCode != HttpStatusCode.PartialContent || headers.ContentLength != 16
                || headers.ContentRange is not { Unit: "bytes", From: 0, To: 15, Length: long length }
                || length is <= 16 or > DownloadTransfer.MaxDownloadBytes || expectedBytes != null && length != expectedBytes
                || headers.ContentType?.MediaType != "video/mp4") return null;
            var header = new byte[16];
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            return DownloadSources.HasVideoSignature(".mp4", header, length)
                ? new StreamOption(provider + " · MP4", uri.AbsoluteUri, height, voice) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { return null; }
    }
}
