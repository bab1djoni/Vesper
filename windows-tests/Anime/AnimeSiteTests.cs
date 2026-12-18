namespace Vesper.Tests;

internal static class AnimeSiteTests
{
    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("SameBand: exact Russian episode, quality order and cache", SameBand));
        tests.Add(("AniMedia: select own player only and constrain HLS variants", AniMedia));
        tests.Add(("AniDUB: season, episode, movie and foreign frames", AniDub));
    }

    private static readonly Film Series = Check.AnimeSeries("Звезда", "Star", 2026);

    private static async Task SameBand()
    {
        int calls = 0;
        var provider = new SameBandProvider((url, _) =>
        {
            calls++;
            return Task.FromResult(new Uri(url).AbsolutePath switch
            {
                "/index.php" => """<a class="info" href="/anime/1-star.html"><div class="info-title">Звезда</div>Аниме, 2026 г.</a>""",
                "/anime/1-star.html" => """
                    <h1>Звезда</h1><div class="first-info"><span>2026</span><span>Аниме</span></div>
                    <div><strong>Озвучка:</strong></div><div>Дубляж</div><iframe src="/v/play/Star.html"></iframe>
                    """,
                "/v/play/Star.html" => """file: "/v/list/Star_list.txt" """,
                "/v/list/Star_list.txt" => """
                    [{"title":"Серия 02","file":"[480p]/v/anime/Star/Star - 02_RUS_2/index.m3u8,[720p]/v/anime/Star/Star - 01_RUS_1/index.m3u8,[1080p]/v/anime/Star/Star - 02_RUS_0/index.m3u8"}]
                    """,
                _ => throw new Exception("Unexpected host or path")
            });
        });
        var rows = await provider.ResolveAsync(Series, 2, default);
        Check.True(rows.Select(o => o.Height).SequenceEqual(new[] { 1080, 480 }));
        Check.True(rows.All(o => o.Url.StartsWith("https://sameband.studio/") && !o.Url.Contains(' ')));
        await provider.ResolveAsync(Series, 2, default);
        Check.Equal(4, calls);
        provider.Clear();
        Check.Empty(await provider.ResolveAsync(Series, 1, default));
        Check.Empty(await provider.ResolveAsync(Series with { Year = 2025 }, 2, default));
        Check.Empty(await provider.ResolveAsync(Series with { Season = 2 }, 2, default));
    }

    private static async Task AniMedia()
    {
        const string master = "https://a1.aser.pro/content/stream/star/002_555/hls/index.m3u8";
        var provider = new AniMediaProvider((url, _) => Task.FromResult(url switch
        {
            "https://amd.online/1-star.html" => """
                <h1>Звезда</h1><div class="amd-meta"><a href="https://amd.online/anime/god/2026/">2026</a></div>
                <a data-vid="1" data-vlnk="https://aser.pro.invalid/vod/555"></a>
                <a data-vid="2" data-vlnk="https://aser.pro/vod/555"></a>
                <a data-vid="2" data-vlnk="https://another.invalid/vod/555"></a>
                """,
            "https://aser.pro/vod/555" => $"play(\"{master}\")",
            master => """
                #EXTM3U
                #EXT-X-STREAM-INF:RESOLUTION=1280x720,BANDWIDTH=1200000
                ./720/index.m3u8
                #EXT-X-STREAM-INF:RESOLUTION=640x360
                https://other.invalid/360/index.m3u8
                """,
            _ when url.StartsWith("https://amd.online/index.php?") =>
                """<a href="/1-star.html" class="poster__link"><h3>Звезда</h3></a>""",
            _ => throw new Exception("Unexpected request")
        }));
        var rows = await provider.ResolveAsync(Series, 2, default);
        Check.Count(1, rows);
        Check.Equal(720, rows[0].Height);
        Check.Same(master.Replace("index.", "720/index."), rows[0].Url);
        Check.Empty(await provider.ResolveAsync(Series, 1, default));
        Check.Empty(await provider.ResolveAsync(Series with { Year = 2025 }, 2, default));
    }

    private static async Task AniDub()
    {
        const string player = "https://player.ladonyvesna2005.info";
        string path = "/s11/" + new string('a', 32);
        string frame = $"{player}/index.php?v={path}&playlist";
        string master = $"{player}/vid.php?v={Uri.EscapeDataString(path)}";
        bool movie = false;
        int masters = 0;
        int probes = 0;
        string host = player;
        string Card(int season) => $"""
            <a class="th-in" href="/{season}-star.html"><div class="th-title">Звезда</div>
            <div class="th-subtitle">{season} сезон</div><div class="th-subtitle">2026 • Аниме</div></a>
            """;
        var provider = new AniDubProvider((url, _) => Task.FromResult(url switch
        {
            _ when url.StartsWith("https://anidub.com/index.php?") => movie ? Card(1) : Card(1) + Card(2),
            _ when url == $"https://anidub.com/{(movie ? 1 : 2)}-star.html" => $"""
                <h1>Звезда</h1><h4>Сезон {(movie ? 1 : 2)}, серии 2 из 2</h4>
                <div class="fmeta"><a href="https://anidub.com/xfsearch/year/2026/">2026</a>
                <a href="https://anidub.com/{(movie ? "anime_movie" : "full")}/">Аниме</a></div>
                <iframe id="playeriframe" src="{frame.Replace(player, host)}"></iframe>
                """,
            _ when url == frame => $"<option value=\"{path}\">{(movie ? 0 : 2)} серия</option>",
            _ when url == master => $"#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=1280x720\nhttps://cdn{++masters}.anivids.link/vod7{path}/fhd.mp4/chunk.m3u8?temporary",
            _ when url.Contains(".anivids.link/") => ++probes == 1
                ? throw new IOException("CDN unavailable") : "#EXTM3U\n#EXTINF:8,\n1.ts\n#EXT-X-ENDLIST",
            _ => throw new Exception("Wrong season or host")
        }));
        var season2 = Series with { Title = "Звезда (2 сезон)" };
        var option = (await provider.ResolveAsync(season2, 2, default)).Single();
        Check.Same(path, option.AniDubMaster!);
        Check.Equal(720, option.Height);
        var retry = await provider.PrepareAsync(option, DownloadHttp.UserAgent, default);
        Check.Same("cdn2.anivids.link", new Uri(retry!.Url).Host);
        Check.Equal(2, probes);
        Check.Equal(720, retry.Height);
        Check.Same(path, retry.AniDubMaster!);
        var expired = option with { ResolvedAt = Environment.TickCount64 - 120_000 };
        var renewed = await provider.PrepareAsync(expired, DownloadHttp.UserAgent, default);
        Check.Same("cdn3.anivids.link", new Uri(renewed!.Url).Host);
        Check.True(await provider.PrepareAsync(expired with { Height = 1080 }, DownloadHttp.UserAgent, default) == null);
        Check.Empty(await provider.ResolveAsync(season2, 1, default));
        movie = true;
        var film = Check.AnimeMovie("Звезда", "Star", 2026);
        Check.Same(path, (await provider.ResolveAsync(film, 0, default)).Single().AniDubMaster!);
        provider.Clear();
        host += ".invalid";
        Check.Empty(await provider.ResolveAsync(film, 0, default));
    }

    internal static void RegisterLive(List<(string, Func<Task>)> tests)
    {
        var wedding = Check.AnimeSeries("Свадьба светлячков", "Hotaru no Yomeiri", 2026);
        tests.Add(("Live SameBand: two episodes", () => Episodes("sameband", wedding, 1080)));
        tests.Add(("Live AniMedia: two episodes", () => Episodes("animedia", wedding, 720)));
        tests.Add(("Live AniDUB: season 2, two episodes", () => Episodes("anidub",
            Check.AnimeSeries("Ледяная стена", "Koori no Jouheki", 2026, 2), 720)));
        tests.Add(("Live AniDUB: movie", async () =>
        {
            var film = Check.AnimeMovie("Ты, фейерверки и обещание", "Kimi to Hanabi to Yakusoku to", 2026);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var options = await AnimeService.ResolveAsync(film, 0, "anidub", timeout.Token);
            Check.True(options.Count > 0);
            Check.Same("AniDUB", options[0].Studio);
        }));
    }

    private static async Task Episodes(string site, Film film, int height)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        string previous = "";
        for (int ep = 1; ep <= 2; ep++)
        {
            var options = await AnimeService.ResolveAsync(film, ep, site, timeout.Token);
            Check.True(options.Count > 0, $"No {site} options for episode {ep}");
            Check.Equal(height, options[0].Height);
            Check.True(options[0].Url != previous);
            previous = options[0].Url;
            Console.WriteLine($"{site} episode {ep}: {string.Join(", ", options.Select(o => o.Height))}");
        }
    }
}
