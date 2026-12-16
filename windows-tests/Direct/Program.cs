using System.IO;
using System.Net.Http;
using System.Text.Json;
using LibVLCSharp.Shared;
using Vesper;

static void Check(bool ok, string description)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + description);
    if (!ok) throw new Exception(description);
}
static Film Movie(string name, int year, bool series = false) =>
    new("qa", name, "", year, series, false, "", "", "", 0);

var film = Movie("Кино", 2021);
var series = Movie("Кино", 2021, true);
string id = new string('a', 32);
string Fixture(string title, bool paid = false, string kind = "Фильм") => JsonSerializer.Serialize(new
{
    results = new[] { new { title, id, duration = 5000, is_locked = false, is_paid = paid, movie_meta = new { content_type = kind } } }
});
var match = RutubeCatalog.Parse(Fixture("Кино (2021) | Cinema (Дубляж)")).Single();
Check(RutubeStreams.Matches(match, film, 0, 0) && match.Voice == "Дубляж", "title/year/voice");
Check(!RutubeStreams.Matches(match, Movie("Кино", 2020), 0, 0), "wrong year");
Check(!RutubeStreams.Matches(match, Movie("Кино 2", 2021), 0, 0), "wrong title");
Check(RutubeCatalog.Parse(Fixture("Кино (2021)", true)).Count == 0, "paid");
Check(RutubeCatalog.Parse(Fixture("Кино (2021) трейлер")).Count == 0, "trailer");
var episode = RutubeCatalog.Parse(Fixture("Кино, 2 сезон, 3 серия", kind: "Сериал")).Single();
Check(RutubeStreams.Matches(episode, series, 2, 3) && !RutubeStreams.Matches(episode, series, 2, 2)
    && !RutubeStreams.Matches(episode, film, 0, 0), "exact episode only");
Check(RutubeCatalog.Parse(Fixture("Кино, 2 сезон, 3-4 серии", kind: "Сериал")).Count == 0, "episode pack");
bool Valid(string url, bool allowed = true, string? drm = null)
{
    var obj = JsonSerializer.SerializeToElement(new { video_id = id, has_video = true, is_licensed = true,
        acl_access = new { allowed }, drm_token = drm, video_balancer = new { m3u8 = url } });
    return RutubeStreams.TryGetMaster(obj, match, out _);
}
const string master = "https://bl.rutube.ru/playlist.m3u8";
Check(Valid(master) && !Valid(master, false) && !Valid(master, drm: "protected"), "access and DRM");
Check(!Valid("http://bl.rutube.ru/a") && !Valid("https://rutube.ru.example.org/a")
    && !Valid("https://localhost/a"), "restricted destinations");
Check(!typeof(Film).Assembly.GetReferencedAssemblies().Any(a => a.Name!.Contains("WebView")), "no WebView in release");

if (!args.Contains("--live")) return;
string temp = Path.Combine(Path.GetTempPath(), "vesper-direct-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", temp);
Environment.SetEnvironmentVariable("VESPER_DATA_DIR", Path.Combine(temp, "profile"));
try
{
    Core.Initialize();
    var page = await CatalogService.LoadPageAsync("search", "Иван Васильевич меняет профессию", 1,
        new CatalogFilter(), CancellationToken.None);
    var found = page.Items.FirstOrDefault(x => x.Title == "Иван Васильевич меняет профессию" && x.Year == 1973);
    Check(found != null, "film found in actual catalog search");
    var displayed = await DirectWindowTest.LoadRowsAsync(found!);
    Check(displayed.Any(o => o.Height == 720) && displayed.Any(o => o.Height == 1080), "real WPF quality button, 720p and 1080p");
    using var vlc = new LibVLC("--quiet", "--vout=dummy", "--aout=dummy", "--no-audio");
    foreach (var target in new[]{ found!,
        Movie("Интерстеллар", 2014), Movie("Сверхъестественное", 2005, true) })
    {
        int n = target.Series ? 1 : 0;
        var options = target == found ? displayed : await RutubeStreams.ResolveAsync(target, n, n, CancellationToken.None);
        Console.WriteLine($"{target.Title} count={options.Count} heights={string.Join(",", options.Select(o => o.Height))}");
        if (options.Count == 0) { Environment.ExitCode = 1; continue; }
        var selected = options.FirstOrDefault(o => o.Height == 720) ?? options[0];
        Check(DownloadSources.TryValidateOnlineUrl(selected.Url, out var kind, out _, out _)
            && kind == OnlineDownloadKind.Hls, "selected HLS accepted by downloader");
        using var player = new MediaPlayer(vlc);
        using var media = new Media(vlc, new Uri(selected.Url));
        player.Play(media);
        for (int i = 0; i < 80 && player.Time < 500 && player.State != VLCState.Error; i++) await Task.Delay(200);
        Console.WriteLine($"native={player.State} time={player.Time} duration={player.Length} height={selected.Height}");
        if (player.Time < 500) Environment.ExitCode = 1;
        player.Stop();
        if (target == found && args.Contains("--sample"))
            await CheckSampleAsync(vlc, new Uri(selected.Url), selected.Height, Path.Combine(temp, "sample.part"));
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("FAIL live " + ex.GetType().Name
        + (ex.GetType() == typeof(Exception) || ex is SegmentedUnsupportedException ? " " + ex.Message : ""));
    Environment.ExitCode = 1;
}
finally
{
    if (Directory.Exists(temp)) Directory.Delete(temp, true);
}

// Bound the live test to two real segments and keep signed URLs in memory.
static async Task CheckSampleAsync(LibVLC vlc, Uri source, int height, string dest)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var ct = timeout.Token;
    using var transport = new SegmentedTransport();
    var response = await transport.GetTextAsync(source, SegmentedVideo.MaxPlaylistBytes, ct);
    var media = SegmentedHlsParser.Parse(response.Text, response.FinalUri).Media!;
    var sample = media.Segments.Take(2).ToList();
    var urls = sample.Select(s => s.Url).ToHashSet();
    var lines = new List<string> { "#EXTM3U", "#EXT-X-VERSION:7", "#EXT-X-TARGETDURATION:" +
        (int)Math.Ceiling(sample.Max(s => s.Duration)) };
    if (media.MapUri != null)
    {
        urls.Add(media.MapUri);
        lines.Add($"#EXT-X-MAP:URI=\"{media.MapUri.AbsoluteUri}\"");
    }
    foreach (var segment in sample)
    {
        lines.Add(FormattableString.Invariant($"#EXTINF:{segment.Duration},"));
        lines.Add(segment.Url.AbsoluteUri);
    }
    lines.Add("#EXT-X-ENDLIST");
    try
    {
        SegmentedVideo.HttpOverride = async (request, token) =>
        {
            var uri = request.RequestUri!;
            if (uri != source && !urls.Contains(uri)) throw new Exception("Unexpected segment");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = uri == source ? new StringContent(string.Join("\n", lines))
                    : new ByteArrayContent(await transport.GetBytesAsync(uri, 32 * 1024 * 1024, 20, token))
            };
        };
        await SegmentedVideo.SaveAsync(source, dest, null, ct, height);
        Check(new FileInfo(dest).Length > 1024, $"two real segments remuxed into MP4, bytes={new FileInfo(dest).Length}");
        using var player = new MediaPlayer(vlc);
        using var clip = new Media(vlc, dest, FromType.FromPath);
        player.Play(clip);
        for (int i = 0; i < 50 && player.Time < 500 && player.State != VLCState.Error; i++) await Task.Delay(150, ct);
        Check(player.Time >= 500, "saved MP4 plays in LibVLC");
        player.Stop();
    }
    finally { SegmentedVideo.HttpOverride = null; }
}
