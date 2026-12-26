using System.Diagnostics;
using Vesper;

namespace GalleryTests;

internal static class Program
{
    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        int failures = 0;
        bool live = args.Contains("--live", StringComparer.Ordinal);
        foreach (string arg in args)
        {
            if (arg.StartsWith("--cache=", StringComparison.Ordinal))
                Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", arg.Substring("--cache=".Length));
        }

        async Task Check(string name, Func<Task> test)
        {
            try
            {
                await test();
                Console.WriteLine("PASS " + name);
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL " + name + ": " + ex);
            }
        }

        void Assert(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        async Task WithIsolatedCache(Func<Task> test)
        {
            string root = Path.Combine(Path.GetTempPath(), "vesper-gallery-fixture-" + Guid.NewGuid().ToString("N"));
            string? previous = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
            Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
            CatalogHttp.NetworkOverride = null;
            CatalogHttp.ImageCheckOverride = null;
            CatalogHttp.ClearMemory();
            try
            {
                await test();
            }
            finally
            {
                CatalogHttp.NetworkOverride = null;
                CatalogHttp.ImageCheckOverride = null;
                CatalogHttp.ClearMemory();
                Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previous);
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
            }
        }

        await Check("invalid input and pre-cancelled token avoid network", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                int networkCalls = 0;
                int imageCalls = 0;
                CatalogHttp.NetworkOverride = (_, _, _) =>
                {
                    networkCalls++;
                    throw new IOException("network must not be used");
                };
                CatalogHttp.ImageCheckOverride = (_, _) =>
                {
                    imageCalls++;
                    return Task.FromResult(true);
                };
                Film[] invalid =
                {
                    new("other-1", "Чужой", "", 2025, false, false, "", "", "", 0),
                    new("zona/movies/../evil", "Плохой путь", "", 2025, false, false, "", "", "", 0),
                    new("zona/tvseries/vesper-guard", "Не тот тип", "", 2025, false, false, "", "", "", 0),
                    new("num-movie-1", "", "", 2025, false, false, "", "", "", 0),
                    new("num-movie-2", "Без года", "", 1800, false, false, "", "", "", 0),
                    new("anime-0", "Без id", "", 2020, true, true, "", "", "", 0),
                };
                foreach (Film film in invalid)
                    Assert((await GalleryService.LoadAsync(film, CancellationToken.None)).Count == 0,
                        "invalid film produced gallery: " + film.Id);
                Assert((await GalleryService.LoadAsync(null!, CancellationToken.None)).Count == 0, "null film");

                using CancellationTokenSource pre = new();
                pre.Cancel();
                bool canceled = false;
                try { await GalleryService.LoadAsync(invalid[0], pre.Token); }
                catch (OperationCanceledException) { canceled = true; }
                Assert(canceled, "pre-cancelled token was swallowed");
                Assert(networkCalls == 0 && imageCalls == 0,
                    "invalid input reached network: " + networkCalls + "/" + imageCalls);
            });
        });

        await Check("zona film reads entity-player frames only and filters broken urls", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string slug = "/movies/vesper-film-fixture";
                const string detailUrl = "https://w140.zona.plus" + slug;
                const string html = """
                    <div class="entity-player promo" data-id="9999999"></div>
                    <a class="entity-default-btn trailer-btn js-trailer" data-id="3043364">Трейлер</a>
                    <div class="entity-title-wrap" data-id="89515"></div>
                    <div itemprop="video" itemscope itemtype="http://schema.org/VideoObject" class="entity-player" data-id="2790709" data-abuse="">
                      <video id="player" poster="https://img2.zonapic.com/images/backdrop_640/83/83927.jpg"></video>
                    </div>
                    """;
                Film film = new("zona" + slug, "Фикстурный фильм", "Fixture Film", 2025, false, false,
                    "https://img4.zonapic.com/images/film_240/89/89515.jpg",
                    "https://img2.zonapic.com/images/backdrop_1280/83/83927.jpg", "", 7.9);
                int networkCalls = 0;
                List<string> imageChecks = new();
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    networkCalls++;
                    if (url == detailUrl) return Task.FromResult(html);
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = (url, _) =>
                {
                    imageChecks.Add(url);
                    return Task.FromResult(url.StartsWith("https://img-vibio.imgzona.video/2790/2790709/frame", StringComparison.Ordinal));
                };

                IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
                string[] expected = Enumerable.Range(1, 8)
                    .Select(n => "https://img-vibio.imgzona.video/2790/2790709/frame" + n.ToString("D5") + ".jpg")
                    .ToArray();
                Assert(urls.SequenceEqual(expected), "frames: " + string.Join(",", urls));
                Assert(urls.All(url => url.StartsWith("https://", StringComparison.Ordinal)), "non-https frame");
                Assert(urls.All(url => !url.Contains("3043364", StringComparison.Ordinal) && !url.Contains("9999999", StringComparison.Ordinal)),
                    "trailer or promo id leaked");
                Assert(urls.All(url => url != film.Poster && url != film.Backdrop), "poster/backdrop repeated");
                Assert(networkCalls == 1 && imageChecks.Count == 8, "calls " + networkCalls + "/" + imageChecks.Count);

                CatalogHttp.ImageCheckOverride = (url, _) =>
                    Task.FromResult(!url.EndsWith("frame00002.jpg", StringComparison.Ordinal));
                IReadOnlyList<string> filtered = await GalleryService.LoadAsync(film, CancellationToken.None);
                Assert(filtered.Count == 7 && !filtered.Contains(expected[1]) && filtered.SequenceEqual(expected.Where((_, i) => i != 1)),
                    "broken frame was not removed: " + string.Join(",", filtered));
                Assert(networkCalls == 1, "raw response was fetched again: " + networkCalls);

                CatalogHttp.ImageCheckOverride = (url, _) => Task.FromResult(
                    !url.Contains("img-vibio.imgzona.video", StringComparison.Ordinal));
                var mirrored = await GalleryService.LoadAsync(film, CancellationToken.None);
                Assert(mirrored.SequenceEqual(expected), "a missing primary host hid mirrored frames");
            });
        });

        await Check("zona series combines frames and episode previews without backdrop", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string slug = "/tvseries/vesper-series-fixture";
                const string detailUrl = "https://w140.zona.plus" + slug;
                const string html = """
                    <div itemprop="video" class="entity-player" data-id="3096150" data-abuse="">
                      <video poster="https://img-vibio.imgzona.video/3096/3096150/frame00002.jpg"></video>
                    </div>
                    <span class="entity-episode-link" data-episode="1" data-id="3096150">
                      <span class="entity-episode-img-wrap is-selected">
                        <span class="entity-episode-img js-b-lazy b-loaded " style="background-image: url(https://img1.zonapic.com/3096/3096150/bigthumb0.jpg);"></span>
                      </span>
                    </span>
                    <span class="entity-episode-link" data-episode="2" data-id="3096149">
                      <span class="entity-episode-img-wrap">
                        <span class="entity-episode-img js-b-lazy" style="background-image: url('https://img1.zonapic.com/3096/3096149/bigthumb0.jpg');"></span>
                      </span>
                    </span>
                    <span class="entity-episode-img" style="background-image: url(https://img1.zonapic.com/3096/3096150/bigthumb0.jpg);"></span>
                    <span class="entity-episode-img" style="background-image: url(https://evil.test/3096/3096666/bigthumb0.jpg);"></span>
                    <span class="entity-episode-img" style="background-image: url(http://img1.zonapic.com/3096/3096666/bigthumb0.jpg);"></span>
                    <span class="entity-episode-img" style="background-image: url(https://img1.zonapic.com/9999/3096666/bigthumb0.jpg);"></span>
                    <span class="not-entity-episode-img" style="background-image: url(https://img1.zonapic.com/3096/3096666/bigthumb0.jpg);"></span>
                    """;
                Film film = new("zona" + slug, "Фикстурный сериал", "Fixture Series", 2025, true, false,
                    "https://img1.zonapic.com/images/film_240/5512/5512084.jpg",
                    "https://img-vibio.imgzona.video/3096/3096150/frame00002.jpg", "", 8.3, 2);
                List<string> imageChecks = new();
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    if (url == detailUrl) return Task.FromResult(html);
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = (url, _) =>
                {
                    imageChecks.Add(url);
                    return Task.FromResult(true);
                };

                IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
                string[] expectedFrames = new[] { 1, 3, 4, 5, 6, 7, 8 }
                    .Select(n => "https://img-vibio.imgzona.video/3096/3096150/frame" + n.ToString("D5") + ".jpg")
                    .ToArray();
                string[] expectedPreviews =
                {
                    "https://img1.zonapic.com/3096/3096150/bigthumb0.jpg",
                    "https://img1.zonapic.com/3096/3096149/bigthumb0.jpg"
                };
                string[] expected = expectedFrames.Concat(expectedPreviews).ToArray();
                Assert(urls.SequenceEqual(expected), "series gallery: " + string.Join(",", urls));
                Assert(urls.Distinct(StringComparer.Ordinal).Count() == urls.Count, "duplicates kept");
                Assert(!urls.Contains(film.Backdrop) && !urls.Contains(film.Poster), "backdrop or poster repeated");
                Assert(urls.All(url => url.StartsWith("https://", StringComparison.Ordinal)), "non-https url");
                Assert(imageChecks.All(url => !url.Contains("evil.test", StringComparison.Ordinal) &&
                                             !url.StartsWith("http://", StringComparison.Ordinal) &&
                                             !url.Contains("3096666", StringComparison.Ordinal)),
                    "rejected preview URL reached image check");
            });
        });

        await Check("zona feed film resolves exact title, year and type", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string title = "Фикстурный фильм";
                string searchUrl = "https://w140.zona.plus/search/" + Uri.EscapeDataString(title);
                string detailUrl = "https://w140.zona.plus" + "/movies/vesper-feed-film";
                const string searchHtml = """
                    <ul class="results">
                      <li class="results-item-wrap">
                        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927239.jpg">
                        <a class="results-item" href="/movies/vesper-feed-film" title="Фикстурный фильм (2025)">
                          <div class="results-item-title">Фикстурный фильм</div>
                          <span class="results-item-year">2025</span>
                        </a>
                      </li>
                      <li class="results-item-wrap">
                        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927240.jpg">
                        <a class="results-item" href="/movies/vesper-feed-older" title="Фикстурный фильм (2024)">
                          <div class="results-item-title">Фикстурный фильм</div>
                          <span class="results-item-year">2024</span>
                        </a>
                      </li>
                      <li class="results-item-wrap">
                        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927241.jpg">
                        <a class="results-item" href="/tvseries/vesper-feed-other" title="Другой (2025)">
                          <div class="results-item-title">Другой</div>
                          <span class="results-item-year">2025</span>
                        </a>
                      </li>
                    </ul>
                    """;
                const string detailHtml = """
                    <div itemprop="video" class="entity-player" data-id="2790495"></div>
                    """;
                Film film = new("num-movie-424242", title, "", 2025, false, false, "", "", "", 0);
                List<string> calls = new();
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    calls.Add(url);
                    if (url == searchUrl) return Task.FromResult(searchHtml);
                    if (url == detailUrl) return Task.FromResult(detailHtml);
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = (_, _) => Task.FromResult(true);

                IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
                Assert(urls.Count == 8 && urls[0] == "https://img-vibio.imgzona.video/2790/2790495/frame00001.jpg",
                    "feed film frames: " + string.Join(",", urls));
                Assert(calls.Count == 2 && calls[0] == searchUrl && calls[1] == detailUrl,
                    "feed calls: " + string.Join(",", calls));
                IReadOnlyList<string> cached = await GalleryService.LoadAsync(film, CancellationToken.None);
                Assert(cached.SequenceEqual(urls) && calls.Count == 2, "feed cache missed: " + calls.Count);

                const string ambiguousTitle = "Двойной фильм";
                string ambiguousSearchUrl = "https://w140.zona.plus/search/" + Uri.EscapeDataString(ambiguousTitle);
                const string ambiguousSearchHtml = """
                    <ul class="results">
                      <li class="results-item-wrap">
                        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927239.jpg">
                        <a class="results-item" href="/movies/vesper-double-one" title="Двойной фильм (2025)">
                          <div class="results-item-title">Двойной фильм</div>
                          <span class="results-item-year">2025</span>
                        </a>
                      </li>
                      <li class="results-item-wrap">
                        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927240.jpg">
                        <a class="results-item" href="/movies/vesper-double-two" title="Двойной фильм (2025)">
                          <div class="results-item-title">Двойной фильм</div>
                          <span class="results-item-year">2025</span>
                        </a>
                      </li>
                    </ul>
                    """;
                Film ambiguous = new("num-movie-424243", ambiguousTitle, "", 2025, false, false, "", "", "", 0);
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    if (url == ambiguousSearchUrl) return Task.FromResult(ambiguousSearchHtml);
                    throw new IOException("unexpected URL " + url);
                };
                IReadOnlyList<string> ambiguousResult = await GalleryService.LoadAsync(ambiguous, CancellationToken.None);
                Assert(ambiguousResult.Count == 0, "ambiguous feed match produced gallery");
            });
        });

        await Check("aniliberty episodes.preview uses full images, sorted, without backdrop", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string expectedUrl = "https://api.anilibria.app/api/v1/anime/releases/list?ids=9827&include=id,episodes.ordinal,episodes.release_id,episodes.preview";
                const string json = """
                    {"data":[
                      {"id":9999,"episodes":[{"ordinal":1,"release_id":9827,"preview":{"preview":"/storage/releases/episodes/previews/9827/9/wrongrow.jpg"}}]},
                      {"id":9827,"episodes":[
                        {"ordinal":3,"release_id":9827,"preview":{"preview":"/storage/releases/episodes/previews/9827/3/ep3.jpg","thumbnail":"/storage/releases/episodes/previews/9827/3/thumb__x.jpg","optimized":{"src":"/storage/releases/episodes/previews/9827/3/ep3__x.webp"}}},
                        {"ordinal":1,"release_id":9827,"preview":{"src":"/storage/releases/episodes/previews/9827/1/ep1.jpg"}},
                        {"ordinal":2,"release_id":9827,"preview":{"preview":"/storage/releases/episodes/previews/9827/2/backdrop.jpg"}},
                        {"ordinal":4,"release_id":123,"preview":{"preview":"/storage/releases/episodes/previews/9827/4/wrongrel.jpg"}},
                        {"ordinal":5,"release_id":9827,"preview":{"preview":"/storage/releases/episodes/previews/9827/5/../../evil.jpg"}},
                        {"ordinal":6,"release_id":9827,"preview":{"preview":"/storage/releases/episodes/previews/9827/7/wrongfolder.jpg"}},
                        {"ordinal":7,"release_id":9827,"preview":{"preview":"/storage/releases/episodes/previews/9827/7/ep7.webp"}}
                      ]}
                    ]}
                    """;
                Film film = new("anime-lib-9827", "Фикстурное аниме", "Fixture Anime", 2024, true, true,
                    "https://aniliberty.top/storage/releases/posters/9827/poster.jpg",
                    "https://aniliberty.top/storage/releases/episodes/previews/9827/2/backdrop.jpg",
                    "", 8.1, 3, 1, 0, 9827);
                List<string> calls = new();
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    calls.Add(url);
                    if (url == expectedUrl) return Task.FromResult(json);
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = (_, _) => Task.FromResult(true);

                IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
                string[] expected =
                {
                    "https://api.anilibria.app/storage/releases/episodes/previews/9827/1/ep1.jpg",
                    "https://api.anilibria.app/storage/releases/episodes/previews/9827/3/ep3.jpg"
                };
                using var document = System.Text.Json.JsonDocument.Parse(json);
                var shared = System.Text.Encoding.UTF8.GetBytes(document.RootElement.GetProperty("data")[1].GetRawText());
                CatalogHttp.NetworkOverride = (_, _, _) => { calls.Add("duplicate"); throw new IOException(); };
                var reused = await GalleryService.LoadAsync(film, CancellationToken.None, shared);
                Assert(reused.SequenceEqual(expected), "shared AniLiberty episode previews");
                Assert(urls.SequenceEqual(expected), "aniliberty previews: " + string.Join(",", urls));
                Assert(!urls.Contains(film.Backdrop), "backdrop preview repeated");
                Assert(urls.All(url => url.StartsWith("https://api.anilibria.app/", StringComparison.Ordinal)), "foreign host");
                Assert(calls.Count == 1 && calls[0] == expectedUrl, "requests: " + string.Join(",", calls));
            });
        });

        await Check("shikimori-only anime uses original screenshots without aniliberty", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string apiUrl = "https://shikimori.io/api/animes/1535/screenshots";
                string hashA = new('a', 40);
                string hashB = new('b', 40);
                string hashC = new('c', 40);
                string json = $$"""
                    [
                      {"original":"/system/screenshots/original/{{hashA}}.jpg?1511673367","preview":"/system/screenshots/x332/{{hashA}}.jpg?1511673367"},
                      {"original":"/system/screenshots/x332/{{hashB}}.jpg?1511673367","preview":"/system/screenshots/x332/{{hashB}}.jpg?1511673367"},
                      {"original":"https://evil.test/system/screenshots/original/{{hashC}}.jpg?1511673369","preview":""},
                      {"original":"/system/screenshots/original/{{hashB}}.png","preview":""},
                      {"original":"/system/screenshots/original/{{hashC}}.jpg?1511673368","preview":""},
                      {"original":"/system/screenshots/original/{{hashC}}.jpg?1511673368","preview":""}
                    ]
                    """;
                Film film = new("anime-1535", "Тетрадь смерти", "Death Note", 2006, true, true,
                    "https://shikimori.io/system/animes/original/1535.jpg", "", "", 8.6, 37, 1, 1535, 0);
                List<string> calls = new();
                int anilibertyCalls = 0;
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    calls.Add(url);
                    if (url.StartsWith("https://api.anilibria.app/api/v1/", StringComparison.Ordinal))
                    {
                        anilibertyCalls++;
                        throw new IOException("aniliberty must not be called");
                    }
                    if (url == apiUrl) return Task.FromResult(json);
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = (_, _) => Task.FromResult(true);

                IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
                string[] expected =
                {
                    "https://shikimori.io/system/screenshots/original/" + hashA + ".jpg?1511673367",
                    "https://shikimori.io/system/screenshots/original/" + hashB + ".png",
                    "https://shikimori.io/system/screenshots/original/" + hashC + ".jpg?1511673368"
                };
                Assert(urls.SequenceEqual(expected), "shikimori urls: " + string.Join(",", urls));
                Assert(anilibertyCalls == 0, "aniliberty was requested for shikimori-only film");
                Assert(calls.Count == 1 && calls[0] == apiUrl, "calls: " + string.Join(",", calls));
                IReadOnlyList<string> cached = await GalleryService.LoadAsync(film, CancellationToken.None);
                Assert(cached.SequenceEqual(urls) && calls.Count == 1, "shikimori response cache missed");
            });
        });

        await Check("anime falls back to shikimori when aniliberty fails", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string shikiApi = "https://shikimori.io/api/animes/1535/screenshots";
                string hashA = new('d', 40);
                string json = $$"""[{"original":"/system/screenshots/original/{{hashA}}.jpg?1511673399","preview":""}]""";
                Film film = new("anime-10359", "Фикстурное аниме", "", 2024, true, true,
                    "https://aniliberty.top/storage/releases/posters/10359/poster.jpg", "", "", 8.0, 5, 1, 1535, 10359);
                int anilibertyCalls = 0;
                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    if (url.StartsWith("https://api.anilibria.app/api/v1/", StringComparison.Ordinal))
                    {
                        anilibertyCalls++;
                        throw new IOException("offline simulation");
                    }
                    if (url == shikiApi) return Task.FromResult(json);
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = (_, _) => Task.FromResult(true);

                IReadOnlyList<string> urls = await GalleryService.LoadAsync(film, CancellationToken.None);
                string expected = "https://shikimori.io/system/screenshots/original/" + hashA + ".jpg?1511673399";
                Assert(urls.Count == 1 && urls[0] == expected, "fallback urls: " + string.Join(",", urls));
                Assert(anilibertyCalls == 1, "aniliberty attempts: " + anilibertyCalls);
            });
        });

        await Check("cancellation during network and image checks propagates promptly", async () =>
        {
            await WithIsolatedCache(async () =>
            {
                const string slug = "/movies/vesper-gallery-cancel";
                const string detailUrl = "https://w140.zona.plus" + slug;
                Film film = new("zona" + slug, "Отмена", "", 2025, false, false, "", "", "", 0);
                CatalogHttp.NetworkOverride = async (_, _, ct) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), ct);
                    return string.Empty;
                };
                CatalogHttp.ImageCheckOverride = null;
                using CancellationTokenSource first = new();
                first.CancelAfter(150);
                Stopwatch watch = Stopwatch.StartNew();
                bool canceled = false;
                try { await GalleryService.LoadAsync(film, first.Token); }
                catch (OperationCanceledException) { canceled = true; }
                watch.Stop();
                Assert(canceled && watch.ElapsedMilliseconds < 3000,
                    "network cancellation: " + canceled + " in " + watch.ElapsedMilliseconds + " ms");

                CatalogHttp.NetworkOverride = (url, _, _) =>
                {
                    if (url == detailUrl) return Task.FromResult("<div class=\"entity-player\" data-id=\"2790709\"></div>");
                    throw new IOException("unexpected URL " + url);
                };
                CatalogHttp.ImageCheckOverride = async (_, ct) =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(20), ct);
                    return true;
                };
                using CancellationTokenSource second = new();
                second.CancelAfter(150);
                watch.Restart();
                canceled = false;
                try { await GalleryService.LoadAsync(film, second.Token); }
                catch (OperationCanceledException) { canceled = true; }
                watch.Stop();
                Assert(canceled && watch.ElapsedMilliseconds < 3000,
                    "image cancellation: " + canceled + " in " + watch.ElapsedMilliseconds + " ms");
            });
        });

        if (live)
        {
            string liveRoot = Path.Combine(Path.GetTempPath(), "vesper-gallery-live-" + Guid.NewGuid().ToString("N"));
            string? previous = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
            Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", liveRoot);
            CatalogHttp.NetworkOverride = null;
            CatalogHttp.ImageCheckOverride = null;
            CatalogHttp.ClearMemory();
            try
            {
                failures += await LiveGalleryChecks.RunAsync();
            }
            finally
            {
                CatalogHttp.NetworkOverride = null;
                CatalogHttp.ImageCheckOverride = null;
                CatalogHttp.ClearMemory();
                Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previous);
                try { if (Directory.Exists(liveRoot)) Directory.Delete(liveRoot, true); } catch (Exception) { }
            }
        }

        Console.WriteLine(failures == 0 ? "ALL PASS" : "FAILURES: " + failures);
        return failures == 0 ? 0 : 1;
    }
}
