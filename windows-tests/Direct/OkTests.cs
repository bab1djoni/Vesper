using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Vesper;

internal sealed class OkTests : HttpMessageHandler
{
    private const string FileUrl = "https://vd12.okcdn.ru/?id=123&expires=1999999999&sig=fixture";
    private const string Title = "Кино (2021) Дубляж";
    private const string Search = """<div tsid="movie-card"><div class="video-card_duration">1:05:00</div><h3 class="video_search_result_name" title="Кино (2021) Дубляж"><a href="/video/123?example">""";
    private const string Playlist = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=200000,QUALITY=sd,RESOLUTION=820x462\nstream.m3u8";
    private static string Page(string id = "123", string title = Title, bool blocked = false, bool paid = false, string url = FileUrl)
    {
        var metadata = new
        {
            movie = new { id, title, duration = "3900", status = "OK", isLive = false, notPublished = false, isPaid = paid },
            provider = "UPLOADED_ODKL", hlsManifestUrl = "https://vd12.okcdn.ru/video.m3u8",
            videos = new[] { new { name = "sd", url, disallowed = blocked } }
        };
        var json = JsonSerializer.Serialize(new { playerId = "VideoPopup_player_" + id, flashvars = new { metadata } });
        return "<div data-options=\"" + WebUtility.HtmlEncode(json) + "\">";
    }

    private bool corrupt;
    private int pageLoads;
    private bool expired;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (req.RequestUri!.AbsolutePath == "/video/123") pageLoads++;
        if (req.RequestUri.AbsolutePath == "/video.m3u8" && expired)
        {
            expired = false;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
        var text = req.RequestUri!.GetLeftPart(UriPartial.Path) switch
        {
            "https://ok.ru/video/search" => Search,
            "https://ok.ru/video/123" => Page(),
            "https://vd12.okcdn.ru/video.m3u8" => Playlist,
            _ => null
        };
        if (text != null) return Task.FromResult(new HttpResponseMessage { Content = new StringContent(text) });
        if (req.RequestUri.AbsoluteUri != FileUrl || req.Headers.Range?.ToString() != "bytes=0-15")
            throw new Exception("Unexpected OK request");
        var bytes = new byte[16];
        bytes[3] = 24;
        if (!corrupt) "ftypisom"u8.CopyTo(bytes.AsSpan(4));
        var body = new ByteArrayContent(bytes);
        body.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        body.Headers.ContentRange = new ContentRangeHeaderValue(0, 15, 123456);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = body });
    }

    internal static async Task RunAsync(Film film, Film series, Action<bool, string> check)
    {
        var handler = new OkTests();
        using var client = new HttpClient(handler);
        var provider = new OkStreams(client);
        var request = VideoRequest.From(film, 0, 0);
        var pipeline = new DirectStreams(new VideoSourceCatalog(provider));
        var sources = await provider.FindAsync(request, default);
        check(sources.Count == 1 && sources[0].Key == "123" && sources[0].Voice == "Дубляж", "OK returns a source without a media URL");
        var rows = await pipeline.ResolveAsync(request, default);
        check(rows.Count == 1 && rows[0].Height == 462 && rows[0].Url == FileUrl && rows[0].Studio == "Дубляж",
            "OK search to exact MP4, voice and playlist height");
        handler.expired = true;
        check((await pipeline.ResolveAsync(request, default)).Count == 1 && handler.pageLoads == 3,
            "OK renews a stale playlist once for the same publication");
        handler.corrupt = true;
        check((await pipeline.ResolveAsync(request, default)).Count == 0, "OK rejects invalid MP4 bytes");
        check(OkStreams.Matches("Кино. Сезон 1. Серия 2", 1400, VideoRequest.From(series, 1, 2))
            && OkStreams.Matches("Кино 1 сезон 2 серия", 1400, VideoRequest.From(series, 1, 2))
            && !OkStreams.Matches("Кино 1 сезон 22 серия", 1400, VideoRequest.From(series, 1, 2))
            && !OkStreams.Matches("Кино 1 сезон 2-3 серии", 1400, VideoRequest.From(series, 1, 2))
            && !OkStreams.Matches("Кино 1 сезон 2 серия", 90, VideoRequest.From(series, 1, 2)), "OK exact episode only");
        foreach (var html in new[] { Page(id: "1234"), Page(title: "Кино (2019)"), Page(title: "Кино 2 (2021)"),
            Page(title: "Кино (2021) трейлер"), Page(blocked: true), Page(paid: true), Page(url: "https://example.org/a.mp4") })
            check(OkStreams.ReadPlayer(html, sources[0]) == null, "OK refuses mismatched or unavailable movie");
        check(!DownloadSources.TryValidateOnlineUrl(FileUrl.Replace("vd12.", "x."), out _, out _, out _)
            && !DownloadSources.TryValidateOnlineUrl(FileUrl.Replace(".ru/", ".ru.invalid/"), out _, out _, out _)
            && !DownloadSources.TryValidateOnlineUrl("https://vd12.okcdn.ru/?id=5", out _, out _, out _),
            "no generic extensionless downloads");
    }

    internal static async Task CheckDownloadAsync(Uri uri, string folder, Action<bool, string> check)
    {
        folder = Directory.CreateDirectory(Path.Combine(folder, "direct-download")).FullName;
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        long bytes = 0;
        try
        {
            await DownloadTransfer.DirectAsync(uri, folder, "direct-test", DownloadHttp.CreatePublicHandler(),
                (n, _) => { bytes = n; if (n >= 128 * 1024) cancel.Cancel(); }, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        check(bytes >= 128 * 1024 && !Directory.EnumerateFiles(folder).Any(), "Real direct transfer and cancellation cleanup");
    }
}
