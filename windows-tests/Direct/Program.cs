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
var runtime = new VideoSource(VideoRequest.From(film with { Minutes = 106 }, 0, 0), "ОК", "1", "", 106 * 60);
Check(runtime.RuntimeRank < (runtime with { DurationSeconds = 208 * 60 }).RuntimeRank &&
    (runtime with { DurationSeconds = 116 * 60 }).RuntimeRank == 0, "prefer matching runtime, tolerate alternate cuts");
Check(MainWindow.QualityTier(1072) == MainWindow.QualityTier(1080)
    && MainWindow.QualityTier(720) != MainWindow.QualityTier(1080), "group close resolutions");
string id = new string('a', 32);
string Fixture(string title, bool paid = false, string kind = "Фильм") => JsonSerializer.Serialize(new
{
    results = new[] { new { title, id, duration = 5000, is_locked = false, is_paid = paid, movie_meta = new { content_type = kind } } }
});
var match = RutubeCatalog.Parse(Fixture("Кино (2021) | Cinema (Дубляж)")).Single();
Check(RutubeStreams.Matches(match, VideoRequest.From(film, 0, 0)) && match.Voice == "Дубляж", "title/year/voice");
Check(!RutubeStreams.Matches(match, VideoRequest.From(Movie("Кино", 2020), 0, 0)), "wrong year");
Check(!RutubeStreams.Matches(match, VideoRequest.From(Movie("Кино 2", 2021), 0, 0)), "wrong title");
Check(RutubeCatalog.Parse(Fixture("Кино (2021)", true)).Count == 0, "paid");
Check(RutubeCatalog.Parse(Fixture("Кино (2021) трейлер")).Count == 0, "trailer");
var episode = RutubeCatalog.Parse(Fixture("Кино, 2 сезон, 3 серия", kind: "Сериал")).Single();
Check(RutubeStreams.Matches(episode, VideoRequest.From(series, 2, 3)) && !RutubeStreams.Matches(episode, VideoRequest.From(series, 2, 2))
    && !RutubeStreams.Matches(episode, VideoRequest.From(film, 0, 0)), "exact episode only");
Check(RutubeCatalog.Parse(Fixture("Кино, 2 сезон, 3-4 серии", kind: "Сериал")).Count == 0, "episode pack");
bool Valid(string url, bool allowed = true, string? drm = null)
{
    var obj = JsonSerializer.SerializeToElement(new { video_id = id, has_video = true, is_licensed = true,
        acl_access = new { allowed }, drm_token = drm, video_balancer = new { m3u8 = url } });
    return RutubeStreams.TryGetMaster(obj, match.Id, out _);
}
const string master = "https://bl.rutube.ru/playlist.m3u8";
Check(Valid(master) && !Valid(master, false) && !Valid(master, drm: "protected"), "access and DRM");
Check(!Valid("http://bl.rutube.ru/a") && !Valid("https://rutube.ru.example.org/a")
    && !Valid("https://localhost/a"), "restricted destinations");
Check(CinemaPlayback.ActiveView == null, "site player not started by direct providers");
await OkTests.RunAsync(film, series, Check);
await SourceTests.RunAsync(film, series, Check);
await ProviderTests.RunAsync(Check);
await MobileSourcesTests.RunAsync(Check);
await RewindTests.RunAsync(Check);
if (args.Contains("--mobile-live"))
{
    await MobileSourcesTests.LiveAsync(Check);
    return;
}

if (!args.Contains("--anime-ui") && !args.Contains("--providers-live") && !args.Contains("--live") && !args.Contains("--ok-ui")
    && !args.Contains("--archives-ui") && !args.Contains("--site-ui")) return;
string temp = Path.Combine(Path.GetTempPath(), "vesper-direct-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", temp);
Environment.SetEnvironmentVariable("VESPER_DATA_DIR", Path.Combine(temp, "profile"));
try
{
    Directory.CreateDirectory(temp);
    Core.Initialize();
    if (args.Contains("--anime-ui"))
    {
        await DirectWindowTest.LoadRowsAsync(series with { Anime = true, Episodes = 4 });
        return;
    }
    if (args.Contains("--site-ui"))
    {
        await DirectWindowTest.LoadRowsAsync(film with { Id = "zona/movies/offline" }, siteOnly: true);
        Console.WriteLine("PASS site tab, explicit launch, 451 and return to providers");
        return;
    }
    if (args.Contains("--archives-ui"))
    {
        var movie = Movie("Ночь живых мертвецов", 1968) with { Original = "Night of the Living Dead" };
        var rows = await DirectWindowTest.LoadRowsAsync(movie, playOk: args.Contains("--ok-ui"));
        foreach (var group in rows.GroupBy(r => r.Source?.Provider))
            Console.WriteLine($"{group.Key} heights={string.Join(",", group.Select(r => r.Height))}");
        Check(rows.Any(r => r.Source?.Provider == "Wikimedia Commons" && r.Height == 480),
            "WPF offers Commons WebM in the film quality list");
        return;
    }
    if (args.Contains("--ok-ui"))
    {
        await DirectWindowTest.LoadRowsAsync(Movie("Высокая кухня", 2014, true), playOk: true);
        return;
    }
    if (args.Contains("--providers-live"))
    {
        System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "d3d11.dll"));
        using var native = new LibVLC("--quiet", "--vout=dummy", "--aout=dummy");
        var cases = new (IVideoProvider Provider, Film Film, OnlineDownloadKind Kind)[]
        {
            (new MosfilmStreams(new RutubeStreams()), Movie("Иван Васильевич меняет профессию", 1973), OnlineDownloadKind.Hls),
            (new ArchiveStreams(), Movie("Генерал", 1926) with { Original = "The General" }, OnlineDownloadKind.DirectMp4),
            (new CommonsStreams(), Movie("Ночь живых мертвецов", 1968) with { Original = "Night of the Living Dead" }, OnlineDownloadKind.DirectWebM)
        };
        foreach (var (provider, movie, expectedKind) in cases)
        {
            try
            {
                var streams = new DirectStreams(new VideoSourceCatalog(provider));
                var rows = await streams.ResolveAsync(VideoRequest.From(movie, 0, 0), CancellationToken.None);
                Console.WriteLine($"{provider.Name} heights={string.Join(",", rows.Select(o => o.Height))}");
                Check(rows.Count > 0 && rows.All(r => r.Source?.Provider == provider.Name), "correct publication");
                var selected = rows.MinBy(r => Math.Abs((expectedKind == OnlineDownloadKind.Hls ? 720 : 480) - r.Height))!;
                Check(DownloadSources.TryValidateOnlineUrl(selected.Url, out var kind, out var uri, out _)
                    && kind == expectedKind, "download format " + kind);
                if (args.Contains("--sample"))
                {
                    if (kind == OnlineDownloadKind.Hls)
                        await CheckSampleAsync(native, uri, selected.Height, Path.Combine(temp, "sample.part"));
                    else await OkTests.CheckDownloadAsync(uri, temp, Check);
                }
                if (args.Contains("--rewind"))
                {
                    await using var cached = await RewindSession.TryOpenAsync(PlayerMedia.Resolve(selected.Url), default);
                    Console.WriteLine($"rewind {kind} active={cached != null}");
                    await PlayAsync(native, cached == null ? selected : selected with { Url = cached.Url });
                }
                else await PlayAsync(native, selected);
            }
            catch (Exception ex)
            {
                if (ex is (IOException or DownloadException) && !ex.Message.Contains("://")) Console.WriteLine(ex.Message);
                Console.WriteLine($"FAIL {provider.Name} {ex.GetType().Name} {ex.InnerException?.GetType().Name}");
                Environment.ExitCode = 1;
            }
        }
        return;
    }
    var page = await CatalogService.LoadPageAsync("search", "Иван Васильевич меняет профессию", 1,
        new CatalogFilter(), CancellationToken.None);
    var found = page.Items.FirstOrDefault(x => x.Title == "Иван Васильевич меняет профессию" && x.Year == 1973);
    Check(found != null, "film found in actual catalog search");
    Console.WriteLine($"Mobile catalog ID candidate available={CatalogText.IsZonaPoster(found!.Poster)}");
    var displayed = await DirectWindowTest.LoadRowsAsync(found!);
    Check(displayed.Any(o => o.Height == 720) && displayed.Any(o => o.Height == 1080), "real WPF quality button, 720p and 1080p");
    // Unlike the desktop app the headless checks tear down WPF before starting multiple VLC
    // instances. Keep the system library loaded until process exit across native decoder releases.
    System.Runtime.InteropServices.NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "d3d11.dll"));
    using var vlc = new LibVLC("--quiet", "--vout=dummy", "--aout=dummy");
    foreach (var target in new[]{ found!, Movie("Высокая кухня", 2014, true),
        Movie("Интерстеллар", 2014), Movie("Сверхъестественное", 2005, true) })
    {
        int n = target.Series ? 1 : 0;
        var options = target == found ? displayed : await DirectStreams.Default.ResolveAsync(VideoRequest.From(target, n, n), CancellationToken.None);
        var groups = options.GroupBy(o => o.Source?.Provider).ToArray();
        foreach (var group in groups) Console.WriteLine($"{target.Title} {group.Key}={string.Join(",", group.Select(o => o.Height))}");
        if (options.Count == 0) { Environment.ExitCode = 1; continue; }
        if (target == found && !options.Any(o => o.Source?.Provider == "ОК"))
        {
            var ok = new OkStreams();
            foreach (var candidate in await ok.FindAsync(VideoRequest.From(target, 0, 0), CancellationToken.None))
            {
                try { Console.WriteLine($"OK {candidate.Key}: {(await ok.ExtractAsync(candidate, CancellationToken.None)).Count} files"); }
                catch (Exception ex) { Console.WriteLine($"OK {candidate.Key}: {ex.GetType().Name} {(ex as HttpRequestException)?.StatusCode}"); }
            }
        }
        if (target == found || target.Title == "Высокая кухня")
            Check(options.Any(o => DownloadSources.IsOkVideoFile(new Uri(o.Url))), "OK returned direct MP4");
        foreach (var group in groups)
        {
            var selected = group.FirstOrDefault(o => o.Height == 720) ?? group.First();
            Check(DownloadSources.TryValidateOnlineUrl(selected.Url, out var kind, out _, out _),
                $"selected {kind} accepted by downloader");
            await PlayAsync(vlc, selected);
            if (target == found && args.Contains("--sample"))
            {
                if (kind != OnlineDownloadKind.Hls) await OkTests.CheckDownloadAsync(new Uri(selected.Url), temp, Check);
                else await CheckSampleAsync(vlc, new Uri(selected.Url), selected.Height, Path.Combine(temp, group.Key + ".part"));
            }
        }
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

static async Task PlayAsync(LibVLC vlc, StreamOption selected)
{
    using var player = new MediaPlayer(vlc);
    var source = PlayerMedia.Resolve(selected.Url);
    using var media = new Media(vlc, source.Location, FromType.FromLocation, PlayerMedia.BuildMediaOptions(source.Kind, 0));
    player.Play(media);
    for (int i = 0; i < 80 && player.Time < 500 && player.State != VLCState.Error; i++) await Task.Delay(200);
    Console.WriteLine($"native={player.State} time={player.Time} duration={player.Length} height={selected.Height}");
    if (player.Time < 500) Environment.ExitCode = 1;
    player.Stop();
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
