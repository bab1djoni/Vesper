using System.Text.RegularExpressions;

namespace Vesper.Tests;

/// <summary>
/// Opt-in live checks (--live, --live-animego or --live-aniliberty). Place vesper-engine beside AnimeTests.
/// Site checks also load public HLS manifests. They never start playback.
/// </summary>
internal static class LiveTests
{
    private static readonly Regex AniHost = new(@"\A(?:[a-zA-Z0-9-]+\.)*(?:libria\.fun|aniliberty\.top|anilibria\.top)\z", RegexOptions.Compiled);
    private static readonly Regex VostUrl = new(@"\Ahttps://video\.animetop\.info/(?:720/)?[1-9][0-9]{0,11}\.mp4\z", RegexOptions.Compiled);
    private static readonly Regex MirUrl = new(@"\Ahttps://nero\.studiomir\.club/animes/vids/encoded/[1-9][0-9]{0,7}/[1-9][0-9]{0,7}/hls/(720|1080|4k)/[0-9a-f]{32}_(720|1080|4k)\.m3u8\z", RegexOptions.Compiled);

    internal static void RegisterAnimeGo(List<(string, Func<Task>)> tests)
    {
        tests.Add(("Live AnimeGO: switch from episode 1 to 2", async () =>
        {
            var film = Check.AnimeSeries("Драконий жемчуг: Супер — Бирус", "Dragon Ball Super: Beerus",
                2026, id: "anime-go-3894");
            var first = await AnimeService.ResolveAsync(film, 1, "animego", Token());
            Check.True(first.Count > 0, "episode 1 unavailable");
            var second = await AnimeService.ResolveAsync(film, 2, "animego", Token());
            Check.True(second.Count > 0, "episode 2 unavailable");
            Check.False(first.Any(a => second.Any(b => a.Url == b.Url)), "episodes share a playlist");
        }));
    }

    internal static void RegisterAniLiberty(List<(string, Func<Task>)> tests)
    {
        tests.Add(("Live AniLiberty: series episodes 1 and 2", AniLibertySeriesAsync));
        tests.Add(("Live AniLiberty: movie and Liberty-id route", AniLibertyMovieAsync));
        tests.Add(("Live AniLiberty: wrong year and unknown title are empty", AniLibertyNegativeAsync));
    }

    internal static void Register(List<(string, Func<Task>)> tests)
    {
        RegisterAniLiberty(tests);
        tests.Add(("Live AnimeVost: series, season 2 and movie", AnimeVostLiveAsync));
        tests.Add(("Live AnimeVost: wrong year and unknown title are empty", AnimeVostNegativeAsync));
        tests.Add(("Live StudioMir: episodes 1 and 2, trailer excluded", StudioMirLiveAsync));
        tests.Add(("Live StudioMir: wrong year, season and type are empty", StudioMirNegativeAsync));
    }

    private static CancellationToken Token()
    {
        return new CancellationTokenSource(TimeSpan.FromSeconds(25)).Token;
    }

    private static void SafeAniLiberty(IReadOnlyList<StreamOption> found, string provider = "aniliberty")
    {
        Check.True(found.Count > 0, "expected at least one AniLiberty option");
        int previous = int.MaxValue;
        foreach (StreamOption option in found)
        {
            Check.Same("AniLiberty", option.Studio);
            Check.True(option.Height > 0 && option.Height <= previous);
            Check.Same(option.Height + "p", option.Label);
            previous = option.Height;
            Check.True(option.Url.StartsWith("https://", StringComparison.Ordinal));
            Uri uri = new(option.Url);
            Check.True(AniHost.IsMatch(uri.Host));
            Check.True(uri.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal));
        }
    }

    private static async Task AniLibertySeriesAsync()
    {
        AnimeService.ClearCaches();
        Film film = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, 1, 40748);
        IReadOnlyList<StreamOption> first = await AnimeService.ResolveAsync(film, 1, "aniliberty", Token());
        SafeAniLiberty(first);
        Check.True(first.Any(option => option.Height == 1080), "1080p expected");
        IReadOnlyList<StreamOption> second = await AnimeService.ResolveAsync(film, 2, "aniliberty", Token());
        SafeAniLiberty(second);
        Check.True(!string.Equals(first[0].Url, second[0].Url, StringComparison.Ordinal), "episode URLs should differ");
    }

    private static async Task AniLibertyMovieAsync()
    {
        AnimeService.ClearCaches();
        Film movie = Check.AnimeMovie("Магическая битва 0 Фильм", "Gekijouban Jujutsu Kaisen 0", 2021, 48561);
        SafeAniLiberty(await AnimeService.ResolveAsync(movie, 0, "aniliberty", Token()));
        Film byId = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, 1, 0, 8789, "anime-lib-8789");
        SafeAniLiberty(await AnimeService.ResolveAsync(byId, 1, " AniLiberty ", Token()));
    }

    private static async Task AniLibertyNegativeAsync()
    {
        AnimeService.ClearCaches();
        Film wrongYear = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2019, 1, 40748);
        Check.Empty(await AnimeService.ResolveAsync(wrongYear, 1, "aniliberty", Token()));
        Film unknown = Check.AnimeSeries("Несуществующий тайтл 2026", "No Such Title 2026", 2020, 1, 999999991);
        Check.Empty(await AnimeService.ResolveAsync(unknown, 1, "aniliberty", Token()));
        Film wrongType = Check.AnimeMovie("Магическая битва", "Jujutsu Kaisen", 2020, 40748);
        Check.Empty(await AnimeService.ResolveAsync(wrongType, 0, "aniliberty", Token()));
    }

    private static void SafeVost(IReadOnlyList<StreamOption> found)
    {
        Check.True(found.Count > 0, "expected at least one AnimeVost option");
        int previous = int.MaxValue;
        foreach (StreamOption option in found)
        {
            Check.Same("AnimeVost", option.Studio);
            Check.True(option.Height > 0 && option.Height <= previous);
            Check.Same(option.Height + "p", option.Label);
            previous = option.Height;
            Check.True(VostUrl.IsMatch(option.Url), option.Url);
            Check.False(option.Url.StartsWith("http://", StringComparison.Ordinal));
        }
    }

    private static async Task AnimeVostLiveAsync()
    {
        AnimeService.ClearCaches();
        Film death = Check.AnimeSeries("Тетрадь смерти", "Death Note", 2006, 1, 1535);
        IReadOnlyList<StreamOption> deathOptions = await AnimeService.ResolveAsync(death, 2, "animevost", Token());
        SafeVost(deathOptions);
        Check.True(deathOptions.Any(option => option.Height == 720));

        Film magic2 = Check.AnimeSeries("Магическая битва 2", "Jujutsu Kaisen 2nd Season", 2023, 2, 51009);
        SafeVost(await AnimeService.ResolveAsync(magic2, 2, "animevost", Token()));

        Film movie = Check.AnimeMovie("Твоё имя", "Kimi no Na wa.", 2016, 32281);
        SafeVost(await AnimeService.ResolveAsync(movie, 0, "animevost", Token()));
    }

    private static async Task AnimeVostNegativeAsync()
    {
        AnimeService.ClearCaches();
        Film wrongYear = Check.AnimeSeries("Тетрадь смерти", "Death Note", 2005, 1, 1535);
        Check.Empty(await AnimeService.ResolveAsync(wrongYear, 2, "animevost", Token()));
        Film unknown = Check.AnimeSeries("Несуществующий тайтл 2026", "No Such Title 2026", 2020, 1, 999999991);
        Check.Empty(await AnimeService.ResolveAsync(unknown, 2, "animevost", Token()));
    }

    private static void SafeMir(IReadOnlyList<StreamOption> found, string animeId)
    {
        Check.True(found.Count > 0, "expected at least one StudioMir option");
        int previous = int.MaxValue;
        foreach (StreamOption option in found)
        {
            Check.Same("Студия МИР", option.Studio);
            Check.True(option.Height > 0 && option.Height <= previous);
            Check.Same(option.Height + "p", option.Label);
            previous = option.Height;
            Check.True(MirUrl.IsMatch(option.Url), option.Url);
            Check.True(option.Url.Contains("/encoded/" + animeId + "/", StringComparison.Ordinal), option.Url);
            Check.False(option.Url.Contains("/30001/", StringComparison.Ordinal), "trailer must be excluded");
        }
    }

    private static async Task StudioMirLiveAsync()
    {
        AnimeService.ClearCaches();
        Film film = Check.AnimeSeries("Свадьба светлячков", "Hotaru no Yomeiri", 2026, 1, 63293);
        IReadOnlyList<StreamOption> second = await AnimeService.ResolveAsync(film, 2, "tsm", Token());
        SafeMir(second, "107");
        Check.True(second.Any(option => option.Height == 1080));
        IReadOnlyList<StreamOption> first = await AnimeService.ResolveAsync(film, 1, "tsm", Token());
        SafeMir(first, "107");
        Check.True(first.Any(option => option.Url.Contains("/encoded/107/1/hls/", StringComparison.Ordinal)));
        Check.Empty(await AnimeService.ResolveAsync(film, 99, "tsm", Token()));
    }

    private static async Task StudioMirNegativeAsync()
    {
        AnimeService.ClearCaches();
        Film wrongYear = Check.AnimeSeries("Свадьба светлячков", "Hotaru no Yomeiri", 2025, 1, 63293);
        Check.Empty(await AnimeService.ResolveAsync(wrongYear, 2, "tsm", Token()));
        Film wrongSeason = Check.AnimeSeries("Свадьба светлячков 2", "Firefly Wedding Season 2", 2026, 2, 63293);
        Check.Empty(await AnimeService.ResolveAsync(wrongSeason, 2, "tsm", Token()));
        Film movie = Check.AnimeMovie("Свадьба светлячков", "Hotaru no Yomeiri", 2026, 63293);
        Check.Empty(await AnimeService.ResolveAsync(movie, 0, "tsm", Token()));
    }

    internal static void RegisterSites(List<(string, Func<Task>)> tests)
    {
        var wedding = Check.AnimeSeries("Свадьба светлячков", "Hotaru no Yomeiri", 2026);
        tests.Add(("Live SameBand: two episodes", () => Episodes("sameband", wedding, 1080)));
        tests.Add(("Live AniMedia: two episodes", () => Episodes("animedia", wedding, 720)));
        tests.Add(("Live AniDUB: season 2, two episodes and refresh", () => Episodes("anidub",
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
            if (site == "anidub" && ep == 1)
            {
                var ready = await AnimeService.PrepareAniDubAsync(options[0], DownloadHttp.UserAgent, timeout.Token);
                Check.True(ready != null, "AniDUB variant is unavailable");
                Check.Equal(options[0].AniDubMaster, ready!.AniDubMaster);
                Check.Equal(height, ready.Height);
            }
            Console.WriteLine($"{site} episode {ep}: {string.Join(", ", options.Select(o => o.Height))}");
        }
    }
}
