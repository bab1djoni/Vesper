using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Vesper;

if (args.Length >= 2 && args[0] == "--probe-image")
{
    using HttpClient probe = new() { Timeout = TimeSpan.FromSeconds(12) };
    using HttpResponseMessage r = await probe.GetAsync(args[1], HttpCompletionOption.ResponseHeadersRead);
    Console.WriteLine($"status={(int)r.StatusCode}");
    foreach (var h in r.Headers) Console.WriteLine("H " + h.Key + "=" + string.Join(",", h.Value));
    foreach (var h in r.Content.Headers) Console.WriteLine("C " + h.Key + "=" + string.Join(",", h.Value));
    return 0;
}

int failures = 0;
bool live = args.Contains("--live");
bool offline = args.Contains("--offline");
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

await Check("desktop streams preview before final reply and drain the session", async () =>
{
    const string preview = """{"preview":true,"streams":[{"height":720}]}""";
    const string final = """{"streams":[{"height":1080},{"height":720}]}""";
    const string end = """{"end":true}""";
    using var replies = new StringReader($"{preview}\n{final}\n{end}\nnext");
    int updates = 0;
    var result = await ProviderEngine.ReadReplyAsync(replies, snapshot =>
    {
        Assert(snapshot.GetProperty("streams")[0].GetProperty("height").GetInt32() == 720, "bad preview");
        Assert(replies.Peek() == '{', "reader waited for the final reply");
        updates++;
        return Task.CompletedTask;
    }, default);
    Assert(updates == 1 && result == final && replies.ReadLine() == "next", "lost reply framing");
    foreach (string malformed in new[] { $"{preview}\n{end}", $"{preview}\n{final}", $"{final}\n{preview}\n{end}" })
    {
        using var incomplete = new StringReader(malformed);
        try
        {
            await ProviderEngine.ReadReplyAsync(incomplete, _ => Task.CompletedTask, default);
            throw new Exception("incomplete or misordered stream accepted");
        }
        catch (IOException) { }
    }
    using var cancelled = new CancellationTokenSource();
    using var stale = new StringReader($"{preview}\n{preview}\n{final}\n{end}");
    try
    {
        await ProviderEngine.ReadReplyAsync(stale, _ =>
        {
            ++updates;
            cancelled.Cancel();
            return Task.CompletedTask;
        }, cancelled.Token);
        throw new Exception("late snapshot accepted");
    }
    catch (OperationCanceledException) { Assert(updates == 2, "stale update delivered"); }
});

if (args.Length >= 2 && args[0] == "--probe-search")
{
    Stopwatch sw = Stopwatch.StartNew();
    IReadOnlyList<Film> rows = await CatalogService.LoadAsync("search", args[1], CancellationToken.None);
    sw.Stop();
    Console.WriteLine($"search '{args[1]}': {rows.Count} rows in {sw.ElapsedMilliseconds} ms");
    foreach (Film f in rows)
        Console.WriteLine($"{f.Id} | {f.Title} | {f.Original} | {f.Year} | S={f.Series} A={f.Anime} ep={f.Episodes} s={f.Season} sh={f.Shiki} lib={f.Liberty} | P={(f.Poster.Length > 0)} B={(f.Backdrop.Length > 0)}");
    return 0;
}

if (args.Length >= 2 && args[0] == "--probe-pages")
{
    string[] sections = args[1].Split(',', StringSplitOptions.RemoveEmptyEntries);
    string query = args.Length >= 3 ? args[2] : "";
    CatalogFilter filter = new();
    bool withFilter = args.Contains("--filter");
    bool withGenre = args.Contains("--genre");
    if (withGenre) filter = filter with { Include = new[] { "Драма" } };
    if (withFilter) filter = filter with { Start = 2024, End = 2024, Rating = 7 };
    if (args.Contains("--country")) filter = filter with { Yes = new[] { "США" } };
    if (args.Contains("--fresh-cache")) { }
    bool allOk = true;
    foreach (string section in sections)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        int total = 0;
        for (int page = 1; page <= 3; page++)
        {
            Stopwatch sw = Stopwatch.StartNew();
            try
            {
                CatalogPage result = await CatalogService.LoadPageAsync(section, query, page, filter, CancellationToken.None);
                sw.Stop();
                List<Film> dupList = new();
                foreach (Film f in result.Items)
                {
                    if (!ids.Add(f.Id)) dupList.Add(f);
                }
                int dupes = dupList.Count;
                if (dupes > 0)
                {
                    foreach (Film d in dupList.Take(3))
                        Console.WriteLine($"  DUP {section} p{page}: {d.Id} | {d.Title} | {d.Year}");
                }
                total += result.Items.Count;
                bool metadataOk = result.Items.All(f => (f.Genres?.Length ?? 0) > 0 &&
                    (f.Anime ? (f.Countries?.Length ?? 0) == 0 : (f.Countries?.Length ?? 0) > 0));
                if (!metadataOk)
                {
                    foreach (Film bad in result.Items.Where(f => (f.Genres?.Length ?? 0) == 0 ||
                        (f.Anime ? (f.Countries?.Length ?? 0) != 0 : (f.Countries?.Length ?? 0) == 0)).Take(3))
                        Console.WriteLine($"  NO-META {bad.Id} | {bad.Title} | g=[{string.Join("/", bad.Genres)}] c=[{string.Join("/", bad.Countries)}]");
                }
                bool filterOk = result.Items.All(f => filter.Count == 0 || (f.Rating >= filter.Rating &&
                    (filter.Start == 0 || f.Year >= filter.Start) &&
                    (filter.End == 0 || (f.Year > 0 && f.Year <= filter.End)) &&
                    (filter.Include.Length == 0 || f.Genres.Any(g => filter.Include.Contains(g, StringComparer.Ordinal))) &&
                    (filter.Yes.Length == 0 || f.Countries.Any(c => filter.Yes.Contains(c, StringComparer.Ordinal)))));
                Console.WriteLine($"PAGE {section} p{page}: {result.Items.Count} items hasMore={result.HasMore} dupes={dupes} meta={metadataOk} filter={filterOk} {sw.ElapsedMilliseconds}ms");
                if (result.Items.Count == 0 || dupes > 0 || !filterOk) allOk = false;
                if (page == 1)
                {
                    foreach (Film f in result.Items.Take(3))
                        Console.WriteLine($"  {f.Id} | {f.Title} | {f.Year} | {f.Rating:F1} | g={string.Join("/", f.Genres)} | c={string.Join("/", f.Countries)}");
                }
                else
                {
                    foreach (Film f in result.Items.Take(10))
                        Console.WriteLine($"  p{page} {f.Id} | {f.Title} | {f.Year} | S={f.Series} A={f.Anime}");
                }
            }
            catch (Exception ex)
            {
                sw.Stop();
                Console.WriteLine($"PAGE {section} p{page}: ERROR {ex.Message} ({sw.ElapsedMilliseconds}ms)");
                allOk = false;
            }
        }
        Console.WriteLine($"SECTION {section}: total={total}");
    }
    return allOk ? 0 : 1;
}

if (args.Length >= 2 && args[0] == "--probe-seasons")
{
    Stopwatch sw = Stopwatch.StartNew();
    IReadOnlyList<Film> rows = await CatalogService.LoadAsync("search", args[1], CancellationToken.None);
    sw.Stop();
    Film? film = rows.FirstOrDefault(f => f.Series && !f.Anime && f.Id.StartsWith("zona/tvseries/", StringComparison.Ordinal));
    if (film == null)
    {
        Console.WriteLine($"no zona series for '{args[1]}' in {rows.Count} rows");
        return 1;
    }
    Console.WriteLine($"probe '{args[1]}': {film.Id} | {film.Title} | {film.Year} loaded in {sw.ElapsedMilliseconds} ms");
    sw.Restart();
    IReadOnlyList<int> seasons = await SeasonService.SeasonsAsync(film, CancellationToken.None);
    sw.Stop();
    Console.WriteLine($"seasons [{string.Join(",", seasons)}] in {sw.ElapsedMilliseconds} ms");
    bool ok = seasons.Count > 0;
    int[] lastEpisodes = Array.Empty<int>();
    foreach (int season in seasons)
    {
        sw.Restart();
        IReadOnlyList<int> episodes = await SeasonService.EpisodesAsync(film, season, CancellationToken.None);
        sw.Stop();
        Console.WriteLine($"season {season}: {episodes.Count} episodes [{string.Join(",", episodes)}] in {sw.ElapsedMilliseconds} ms");
        if (episodes.Count == 0 || !episodes.SequenceEqual(episodes.Distinct().OrderBy(n => n))) ok = false;
        lastEpisodes = episodes.ToArray();
    }
    sw.Restart();
    IReadOnlyList<int> cachedSeasons = await SeasonService.SeasonsAsync(film, CancellationToken.None);
    sw.Stop();
    Console.WriteLine($"cached seasons [{string.Join(",", cachedSeasons)}] in {sw.ElapsedMilliseconds} ms");
    if (!cachedSeasons.SequenceEqual(seasons)) ok = false;
    if (seasons.Count > 0)
    {
        int lastSeason = seasons[seasons.Count - 1];
        sw.Restart();
        IReadOnlyList<int> cachedEpisodes = await SeasonService.EpisodesAsync(film, lastSeason, CancellationToken.None);
        sw.Stop();
        Console.WriteLine($"cached season {lastSeason}: {cachedEpisodes.Count} episodes [{string.Join(",", cachedEpisodes)}] in {sw.ElapsedMilliseconds} ms");
        if (!cachedEpisodes.SequenceEqual(lastEpisodes)) ok = false;
    }
    return ok ? 0 : 1;
}

await Check("shared session fixtures", async () =>
{
    using var cold = new ColdCatalog();
    using var cases = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "session-v1.json")));
    foreach (var item in cases.RootElement.EnumerateArray())
    {
        var result = await DesktopEngine.RunAsync(item.GetProperty("request"), default);
        Assert(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse(item.GetProperty("reply").GetRawText()),
            System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText())), result.GetRawText());
    }
});

await Check("reused engines isolate cancelled leases", async () =>
{
    static async Task<bool> Healthy(EngineWorker worker)
    {
        using var reply = JsonDocument.Parse(await worker.Child.StandardOutput.ReadLineAsync() ?? "{}");
        return reply.RootElement.GetProperty("ok").GetBoolean() &&
            reply.RootElement.GetProperty("protocol").GetString() == "vesper-session-v1";
    }
    using var other = EngineWorker.Rent();
    int pid;
    using (var worker = EngineWorker.Rent())
    {
        pid = worker.Child.Id;
        await worker.SendAsync("{\"op\":\"health\"}"u8.ToArray(), default);
        Assert(await Healthy(worker), "health");
        Assert(await worker.Child.StandardOutput.ReadLineAsync() == "{\"end\":true}", "missing end");
        worker.Complete = true;
    }
    using var next = EngineWorker.Rent();
    Assert(next.Child.Id == pid, "started a second worker");
    other.Stop();
    await next.SendAsync("{\"op\":\"health\"}"u8.ToArray(), default);
    Assert(await Healthy(next), "cancelled other worker");
});

await Check("catalog sessions isolate concurrent pages and survive rejected documents", async () =>
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    await Task.WhenAll(Enumerable.Range(0, 8).Select(async page =>
    {
        async Task Query(int index)
        {
            string label = $"page-{page}-item-{index}";
            var reply = await CatalogCore.CallAsync("query", w =>
            {
                w.WriteString("query", label + " (2020)");
                w.WriteNumber("latest", 2026);
            }, timeout.Token);
            Assert(reply.GetProperty("title").GetString() == label && reply.GetProperty("year").GetInt32() == 2020,
                "catalog responses crossed");
        }
        await Task.WhenAll(Enumerable.Range(0, 16).Select(Query));
        try
        {
            await CatalogCore.CallAsync("unknown", _ => { }, timeout.Token);
            throw new Exception("unknown operation accepted");
        }
        catch (InvalidDataException) { }
        await Query(17);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await CatalogCore.CallAsync("version", _ => { }, cancelled.Token);
            throw new Exception("pre-cancelled call succeeded");
        }
        catch (OperationCanceledException) { }
        await Query(18);
    }));
});

await Check("Shikimori cached searches do not wait for a pending network request", async () =>
{
    string? previous = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    string root = Path.Combine(Path.GetTempPath(), "vesper-shiki-" + Guid.NewGuid().ToString("N"));
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int calls = 0;
    CatalogHttp.ClearMemory();
    CatalogHttp.NetworkOverride = async (url, _, ct) =>
    {
        Interlocked.Increment(ref calls);
        if (url.Contains("pending"))
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
        }
        return "[]";
    };
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    try
    {
        Task<string> Search(string query) => Documents.GetAsync(
            "https://shikimori.io/api/animes?search=" + query, CatalogFetchKind.Api, timeout.Token);
        var seed = await Search("cached");
        Assert(seed == "[]", "cannot seed cache");
        CatalogHttp.ClearMemory();
        var pending = Search("pending");
        await started.Task.WaitAsync(timeout.Token);
        var duplicate = Search("pending");
        try
        {
            var cached = await Search("cached").WaitAsync(TimeSpan.FromSeconds(3));
            Assert(cached == "[]" && !pending.IsCompleted && calls == 2, "fresh disk entry waited for the network");
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAll(pending, duplicate);
        }
        Assert(pending.Result == "[]" && duplicate.Result == "[]" && calls == 2, "duplicate fetch");
    }
    finally
    {
        release.TrySetResult();
        timeout.Cancel();
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previous);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
});

static bool AllowedArtwork(string? url) => PlaybackCore.ArtworkUrl(url) != null;

await Check("shared query and artwork rules", () =>
{
    static bool Query(string query, out string text, out int year)
    {
        var result = PlaybackCore.Call(new { op = "catalog.query", query, latest = 2028 });
        text = result.GetProperty("title").GetString()!;
        year = result.GetProperty("year").GetInt32();
        return text.Length > 0;
    }
    static int Season(string title) => CatalogCore.Call("anime.season", w => w.WriteString("title", title)).GetProperty("season").GetInt32();
    Assert(Query("Интерстеллар 2014", out string text, out int year) && text == "Интерстеллар" && year == 2014, "space year");
    Assert(Query("Тайный дневник Верити (2026)", out text, out year) && text == "Тайный дневник Верити" && year == 2026, "paren year");
    Assert(Query("1917 2019", out text, out year) && text == "1917" && year == 2019, "numeric title with year");
    Assert(Query("1917", out text, out year) && text == "1917" && year == 0, "1917 stays a title");
    Assert(Query("Бегущий по лезвию 2049", out text, out year) && text == "Бегущий по лезвию 2049" && year == 0, "2049 stays a title");
    Assert(Query("   ", out _, out _) == false, "empty query");
    Assert(Season("Аниме 2 сезон") == 2, "season ru");
    Assert(Season("Example 3rd Season") == 3, "season en");
    Assert(Season("Обычный сериал") == 1, "season default");
    Assert(AllowedArtwork("https://img4.zonapic.com/images/film_240/5927/5927239.jpg"), "zona poster");
    Assert(!AllowedArtwork("https://evil.test/x.jpg"), "poster host");
    Assert(AllowedArtwork("https://img-vibio.imgzona.video/3112/3112358/frame00005.jpg"), "zona frame");
    Assert(!AllowedArtwork("https://img-vibio.imgzona.video/3112/3112358/frame00005.png"), "zona frame ext");
    Assert(PlaybackCore.ArtworkUrl("https://aniliberty.top/storage/releases/posters/7/a.jpg") ==
           "https://api.anilibria.app/storage/releases/posters/7/a.jpg", "saved poster rebase");
    Assert(AllowedArtwork("https://aniliberty.top/storage/releases/posters/10359/08mQev33s4SX705mMea1CXuyoY89rR8K.jpg"), "liberty poster");
    Assert(AllowedArtwork("https://aniliberty.top/storage/releases/episodes/previews/10359/5/n5FD4m1y3rMX4pCI.jpg"), "liberty preview");
    Assert(!AllowedArtwork("https://aniliberty.top/storage/releases/posters/10359/../../evil.jpg"), "liberty traversal");
    Assert(AllowedArtwork("https://api.anilibria.app/storage/releases/posters/7/poster.jpg")
        && AllowedArtwork("https://api.anilibria.app/storage/releases/episodes/previews/7/1/frame.jpg")
        && !AllowedArtwork("https://api.anilibria.app.example.org/storage/releases/posters/7/poster.jpg")
        && !AllowedArtwork("https://api.anilibria.app/api/v1/anime/releases/7"), "AniLiberty app images");
    Assert(AllowedArtwork("https://shikimori.io/system/animes/original/1535.jpg"), "shiki poster");
    Assert(AllowedArtwork("https://pic.rtbcdn.ru/pic.jpg")
        && !AllowedArtwork("https://pic.rtbcdn.ru.example.org/pic.jpg")
        && !AllowedArtwork("https://pic.rtbcdn.ru:1234/pic.jpg")
        && !AllowedArtwork("https://someone@pic.rtbcdn.ru/pic.jpg")
        && !AllowedArtwork("https://pic.rtbcdn.ru/pic.jpg#fragment"), "RUTUBE poster host");
    Assert(AllowedArtwork("https://shikimori.io/uploads/poster/animes/64459/main_alt-5e0687e9cc73c52696a235efdb7cb75e.jpeg"), "modern shiki poster");
    Assert(!AllowedArtwork("http://img1.zonapic.com/images/film_240/1/1.jpg"), "http image");
    Assert(CatalogText.Normalized("Тетрадь смерти!") == "тетрадь смерти", "normalized");
    return Task.CompletedTask;
});

static string EmptySearch(string url) =>
    url.StartsWith("https://releases.yourok.ru/") ? """{"items":[]}""" :
    url.StartsWith(ZonaCatalog.Base) ? "<html></html>" : "[]";

await Check("RUTUBE cards keep the year in the cache key", async () =>
{
    using var cold = new ColdCatalog();
    int calls = 0;
    CatalogHttp.NetworkOverride = (key, _, _) =>
    {
        if (!key.StartsWith("https://rutube.ru/")) return Task.FromResult(EmptySearch(key));
        calls++;
        Assert(key.Contains("vesper=cards-v1"), "raw API cache collision");
        return Task.FromResult(key.Contains("year=2021&") ? """
            [{"id":"rutube-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","name":"Кино","year":2021,
              "poster":"https://pic.rtbcdn.ru/pic.jpg","type":"series","imdbRating":8.4}]
            """ : "[]");
    };
    try
    {
        async Task<IReadOnlyList<Film>> Search(int year, int rating = 0) =>
            (await CatalogService.LoadPageAsync("search", $"Кино ({year})", 1, new() { Rating = rating }, default)).Items;
        var film = (await Search(2021)).Single();
        Assert(film.Series && film.Title == "Кино" && film.Year == 2021 && film.Rating == 8.4
            && film.Poster == film.Backdrop, "RUTUBE mapping");
        Assert((await Search(2021, 5)).Count == 1 && calls == 1, "cache miss");
        Assert((await Search(2020)).Count == 0 && calls == 2, "wrong year reused");
    }
    finally { CatalogHttp.NetworkOverride = null; }
});

await Check("Rust release feed ignores torrent links and filters junk", async () =>
{
    const string json = """
    {"items":[
      {"id":10,"media_type":"movie","release_date":"02.09.2026","vote_average":7.5,
       "torrent":[{"name":"Натиск","date":"15.12.2026","magnet":"magnet:?xt=urn:btih:abc","link":"/torrent/1/natisk"}]},
      {"id":11,"media_type":"tv","release_date":"23.04.2025","vote_average":20,
       "torrent":[{"name":"Я, Джек Райт","date":"14.12.2026","magnet":"magnet:?xt=urn:btih:def"}]},
      {"id":12,"media_type":"movie","release_date":"01.01.2025","torrent":[{"name":"magnet:?xt=urn:btih:zzz"}]},
      {"id":13,"media_type":"movie","release_date":"","torrent":[{"name":"Без года"}]},
      {"id":14,"media_type":"movie","release_date":"01.01.2025","torrent":[{"name":"http://bad.example/file"}]},
      {"id":10,"media_type":"movie","release_date":"02.09.2026","torrent":[{"name":"Дубль"}]},
      {"id":15,"media_type":"movie","release_date":"10.10.2024","torrent":[{"name":"Без оценки"}]}
    ]}
    """;
    List<CatalogFeedItem> all = await CatalogReleaseFeed.ParseAsync(json, null, CancellationToken.None);
    Assert(all.Count == 3, "expected 3 valid feed rows, got " + all.Count);
    Assert(all.All(i => i.Id != 12 && i.Id != 13 && i.Id != 14 && i.Id != 10 || i.Title == "Натиск"), "junk leaked");
    Assert(all.Count(i => i.Id == 10) == 1, "duplicate id kept");
    CatalogFeedItem movie = all.Single(i => i.Id == 10);
    Assert(movie.Title == "Натиск" && movie.Year == 2026 && !movie.Series && movie.Rating == 7.5 && movie.FilmId == "num-movie-10", "movie fields");
    CatalogFeedItem tv = all.Single(i => i.Id == 11);
    Assert(tv.Series && tv.Year == 2025 && tv.Rating == 10 && tv.FilmId == "num-tv-11", "tv fields");
    Assert(all[0].Id == 10 && movie.FreshTicks == new DateTime(2026, 12, 15).Ticks, "newest torrent date first");
    var series = await CatalogReleaseFeed.ParseAsync(json, true, CancellationToken.None);
    Assert(series.Single().Id == 11, "series filter");
    Assert(movie.FilmId == "num-movie-10", "movie id");
    string serialized = JsonSerializer.Serialize(all);
    Assert(!serialized.Contains("magnet", StringComparison.OrdinalIgnoreCase) && !serialized.Contains("torrent/1", StringComparison.Ordinal), "torrent link leaked into model");
});

await Check("Rust release feed reads a complete batch larger than the pipe buffer", async () =>
{
    string rows = string.Join(',', Enumerable.Range(1, 3000).Select(id =>
        $$$"""{"id":{{{id}}},"media_type":"movie","release_date":"12.05.2024","torrent":[{"name":"Фильм {{{id}}}"}]}"""));
    string raw = "{\"items\":[" + rows + "]}";
    var movies = await CatalogReleaseFeed.ParseAsync(raw, false, CancellationToken.None);
    Assert(movies.Count == 3000 && movies[0].Title == "Фильм 1" && movies[^1].Title == "Фильм 3000",
        "expected the entire batch in stable order");
});

await Check("release feed caches each media mode and propagates cancellation", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-feed-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    int fetches = 0;
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        fetches++;
        return Task.FromResult(url.EndsWith("broken.json") ? "{}" : """
        {"items":[
          {"id":7,"media_type":"movie","release_date":"02.09.2025","torrent":[{"name":"Фильм"}]},
          {"id":7,"media_type":"tv","release_date":"02.09.2024","torrent":[{"name":"Сериал"}]}
        ]}
        """);
    };
    try
    {
        var all = await CatalogReleaseFeed.GetNamedAsync("mixed", null, CancellationToken.None);
        var tv = await CatalogReleaseFeed.GetNamedAsync("mixed", true, CancellationToken.None);
        var cached = await CatalogReleaseFeed.GetNamedAsync("mixed", true, CancellationToken.None);
        var invalid = await CatalogReleaseFeed.GetNamedAsync("broken", null, CancellationToken.None);
        Assert(all.Ok && all.Items.Count == 2, "same numeric id is valid for movie and tv");
        Assert(tv.Ok && tv.Items.Single().FilmId == "num-tv-7", "mixed feed leaked through cache");
        Assert(cached.Ok && tv.Items.SequenceEqual(cached.Items) && fetches == 2, "shared raw response");
        Assert(!invalid.Ok && invalid.Items.Count == 0, "engine error is not an empty catalog");
        try
        {
            await CatalogReleaseFeed.GetNamedAsync("mixed", true, new CancellationToken(true));
            throw new Exception("cancelled request returned cached rows");
        }
        catch (OperationCanceledException) { }
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
});

await Check("zona list and detail parser", () =>
{
    const string list = """
    <ul class="results">
      <li class="results-item-wrap" itemscope itemtype="http://schema.org/Movie">
        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927239.jpg">
        <a class="results-item" itemprop="url" href="/movies/golodnye-igry-rassvet-zhatvy" title="Голодные игры: Рассвет Жатвы (2026)">
          <div class="results-item-footer">
            <div class="results-item-title" itemprop="name">Голодные игры: Рассвет Жатвы</div>
            <span class="results-item-rating"><span>7.5</span></span>
            <span class="results-item-year">2026</span>
          </div>
        </a>
      </li>
      <li class="results-item-wrap" itemscope itemtype="http://schema.org/Movie">
        <meta itemprop="image" content="https://img1.zonapic.com/images/film_240/5512/5512084.jpg">
        <a class="results-item" itemprop="url" href="/tvseries/gangsterlend" title="Гангстерленд (2025)">
          <div class="results-item-title" itemprop="name">Гангстерленд</div>
          <span class="results-item-rating"><span>8,3</span></span>
          <span class="results-item-year">2025</span>
        </a>
      </li>
      <li class="results-item-wrap">
        <meta itemprop="image" content="https://img1.zonapic.com/img/nocover.png">
        <a class="results-item" href="/movies/no-poster" title="Без постера (2025)">
          <div class="results-item-title" itemprop="name">Без постера</div>
          <span class="results-item-year">2025</span>
        </a>
      </li>
      <li class="results-item-wrap">
        <meta itemprop="image" content="http://evil.test/poster.jpg">
        <a class="results-item" href="/movies/bad-host" title="Плохой хост (2025)">
          <div class="results-item-title" itemprop="name">Плохой хост</div>
          <span class="results-item-year">2025</span>
        </a>
      </li>
      <li class="results-item-wrap">
        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927239.jpg">
        <a class="results-item" href="/movies/golodnye-igry-rassvet-zhatvy" title="Дубль (2026)">
          <div class="results-item-title" itemprop="name">Дубль</div>
          <span class="results-item-year">2026</span>
        </a>
      </li>
    </ul>
    """;
    List<ZonaCard> cards = ZonaCatalog.ParseList(list);
    Assert(cards.Count == 2, "list count " + cards.Count);
    Assert(cards[0].Path == "/movies/golodnye-igry-rassvet-zhatvy" && cards[0].Title == "Голодные игры: Рассвет Жатвы" && cards[0].Year == 2026 && !cards[0].Series && cards[0].Rating == 7.5, "movie card");
    Assert(cards[1].Path == "/tvseries/gangsterlend" && cards[1].Series && cards[1].Year == 2025 && cards[1].Rating == 8.3, "series card");

    const string detail = """
    <h1 class="entity-title-text"><span class="js-title" itemprop="name">Гангстерленд 18+</span>
      <meta itemprop="alternativeHeadline" content="MobLand"/></h1>
    <div class="entity-desc-poster"><meta itemprop="image" content="https://img1.zonapic.com/images/film_240/5512/5512084.jpg"></div>
    <meta itemprop="ratingValue" content="8.3" />
    <video id="player" class="video-js" poster="https://img2.zonapic.com/images/backdrop_640/29/29603.jpg" x-webkit-airplay="allow">
    <div class="entity-desc-description" itemprop="description">Лондон. Две семьи ведут войну.</div>
    <span class="entity-episode-link" data-episode="1"></span>
    <span class="entity-episode-link" data-episode="2"></span>
    <span class="entity-episode-link" data-episode="2"></span>
    <span class="entity-episode-link" data-episode="3"></span>
    """;
    ZonaDetail parsed = ZonaCatalog.ParseDetail(detail, cards[1]);
    Assert(parsed.Title == "Гангстерленд", "title age stripped: " + parsed.Title);
    Assert(parsed.Original == "MobLand", "original");
    Assert(parsed.Poster == cards[1].Poster, "poster");
    Assert(parsed.Backdrop == "https://img2.zonapic.com/images/backdrop_1280/29/29603.jpg", "backdrop upgraded: " + parsed.Backdrop);
    Assert(parsed.Overview == "Лондон. Две семьи ведут войну." && parsed.Rating == 8.3, "overview/rating");
    Assert(parsed.Episodes == 3, "episodes " + parsed.Episodes);
    return Task.CompletedTask;
});

await Check("season service fixture seasons, episodes, binding and cache", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-season-fixture-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    try
    {
        const string slug = "/tvseries/vesper-season-fixture-a1";
        Film series = new("zona" + slug, "Фикстурный сериал", "", 2025, true, false, "", "", "", 0, 7, 1, 0, 0);
        string baseUrl = ZonaCatalog.Base + slug;
        string season1Url = baseUrl + "/season-1";
        string season2Url = baseUrl + "/season-2";
        string season3Url = baseUrl + "/season-3";
        const string seasonsHtml = """
            <div class="entity-seasons-list">
              <a class="entity-season js-entity-season is-selected" href="/tvseries/vesper-season-fixture-a1/season-1" title="Сезон 1">99</a>
              <a href='/tvseries/vesper-season-fixture-a1/season-2' class='entity-season js-entity-season '>x</a>
              <a class="entity-season" href="/tvseries/vesper-season-fixture-a1/season-2">2</a>
              <a class='entity-season' href='https://w140.zona.plus/tvseries/vesper-season-fixture-a1/season-3'>3</a>
              <a class="entity-season" href="https://w140.zona.plus/tvseries/vesper-season-fixture-a1/season-3">3</a>
              <a class="entity-season" href="/tvseries/vesper-other/season-2">2</a>
              <a class="entity-season" href="/tvseries/other-vesper-season-fixture-a1/season-4">4</a>
              <a class="entity-season" href="/movies/vesper-season-fixture-a1/season-2">2</a>
              <a class="entity-season" href="/tvseries/vesper-season-fixture-a1/season-0">0</a>
              <a class="entity-season" href="/tvseries/vesper-season-fixture-a1/season-1000">1000</a>
              <a class="entity-season" href="/tvseries/vesper-season-fixture-a1/season-1/extra">1</a>
              <a class="entity-season" href="https://evil.example/tvseries/vesper-season-fixture-a1/season-2">2</a>
              <a class="other" href="/tvseries/vesper-season-fixture-a1/season-7">7</a>
            </div>
            """;
        const string episode1Html = """
            <link itemprop="url" href="https://w140.zona.plus/tvseries/vesper-season-fixture-a1/season-1">
            <a class="entity-season is-selected" href="/tvseries/vesper-season-fixture-a1/season-1">1</a>
            <a class="entity-season" href="/tvseries/vesper-season-fixture-a1/season-2">2</a>
            <span class="entity-episode-link" data-episode="2" data-id="1"></span>
            <span data-episode="1" class="entity-episode-link is-something"></span>
            <button class='entity-episode-link' data-episode='2'>dup</button>
            <button class="entity-episode-link" data-episode="10"></button>
            <span class="entity-episode-link" data-episode="3"></span>
            <span class="entity-episode-link" data-episode="0"></span>
            <span class="entity-episode-link" data-episode="01"></span>
            <span class="entity-episode-link" data-episode="abc"></span>
            <span class="entity-episode-link" data-episode="100000"></span>
            <span class="not-entity-episode-link" data-episode="9"></span>
            """;
        const string episode2Html = """
            <a class="entity-season" href="/tvseries/vesper-season-fixture-a1/season-1">1</a>
            <a class="entity-season is-selected" href="https://w140.zona.plus/tvseries/vesper-season-fixture-a1/season-2">2</a>
            <span class="entity-episode-link" data-episode="7"></span>
            <span class="entity-episode-link" data-episode="4"></span>
            """;
        const string episode3Html = """
            <a class='entity-season is-selected' href='/tvseries/vesper-season-fixture-a1/season-3'>3</a>
            <a class='entity-season' href='/tvseries/vesper-season-fixture-a1/season-2'>2</a>
            <span class="entity-episode-link extra" data-episode="7"></span>
            <span class="entity-episode-link" data-episode="3"></span>
            <span class="entity-episode-link" data-episode="7"></span>
            <button class='entity-episode-link' data-episode='1'></button>
            """;
        List<string> calls = new();
        CatalogHttp.NetworkOverride = (url, kind, _) =>
        {
            calls.Add(url + "|" + kind);
            if (url == baseUrl) return Task.FromResult(seasonsHtml);
            if (url == season1Url) return Task.FromResult(episode1Html);
            if (url == season2Url) return Task.FromResult(episode2Html);
            if (url == season3Url) return Task.FromResult(episode3Html);
            throw new IOException("unexpected URL " + url);
        };
        IReadOnlyList<int> seasons = await SeasonService.SeasonsAsync(series, CancellationToken.None);
        Assert(seasons.SequenceEqual(new[] { 1, 2, 3 }), "seasons: " + string.Join(",", seasons));
        Assert(calls.Count == 1 && calls[0] == baseUrl + "|Detail", "season fetch " + string.Join(",", calls));
        IReadOnlyList<int> episodes1 = await SeasonService.EpisodesAsync(series, 1, CancellationToken.None);
        Assert(episodes1.SequenceEqual(new[] { 1, 2, 3, 10 }), "episodes 1: " + string.Join(",", episodes1));
        IReadOnlyList<int> episodes2 = await SeasonService.EpisodesAsync(series, 2, CancellationToken.None);
        Assert(episodes2.SequenceEqual(new[] { 4, 7 }), "episodes 2: " + string.Join(",", episodes2));
        IReadOnlyList<int> episodes3 = await SeasonService.EpisodesAsync(series, 3, CancellationToken.None);
        Assert(episodes3.SequenceEqual(new[] { 1, 3, 7 }), "episodes 3: " + string.Join(",", episodes3));
        Assert(calls.Count == 4 && calls[1] == season1Url + "|Detail" && calls[2] == season2Url + "|Detail" && calls[3] == season3Url + "|Detail", "episode fetches " + string.Join(",", calls));
        Assert((await SeasonService.SeasonsAsync(series, CancellationToken.None)).SequenceEqual(seasons), "cached seasons");
        Assert((await SeasonService.EpisodesAsync(series, 1, CancellationToken.None)).SequenceEqual(episodes1), "cached episodes 1");
        Assert((await SeasonService.EpisodesAsync(series, 2, CancellationToken.None)).SequenceEqual(episodes2), "cached episodes 2");
        Assert((await SeasonService.EpisodesAsync(series, 3, CancellationToken.None)).SequenceEqual(episodes3), "cached episodes 3");
        Assert(calls.Count == 4, "cache miss on repeat: " + calls.Count);

        const string minimalSlug = "/tvseries/vesper-season-minimal-a1";
        Film minimal = new("zona" + minimalSlug, "Минимальный", "", 2025, true, false, "", "", "", 0);
        CatalogHttp.NetworkOverride = (url, _, _) =>
        {
            if (url == ZonaCatalog.Base + minimalSlug + "/season-5")
                return Task.FromResult("""
                    <span class='entity-episode-link' data-episode='5'></span><span class='entity-episode-link' data-episode='2'></span>
                    <span class="entity-episode-link" data-episode="3"></span><span class="entity-episode-link" data-episode="1"></span>
                    """);
            throw new IOException("unexpected URL " + url);
        };
        IReadOnlyList<int> minimalEpisodes = await SeasonService.EpisodesAsync(minimal, 5, CancellationToken.None);
        Assert(minimalEpisodes.SequenceEqual(new[] { 1, 2, 3, 5 }), "minimal fixture: " + string.Join(",", minimalEpisodes));
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("season service rejects unsupported input without network", async () =>
{
    int calls = 0;
    CatalogHttp.NetworkOverride = (_, _, _) =>
    {
        calls++;
        throw new IOException("network must not be used");
    };
    try
    {
        Film movie = new("zona/tvseries/vesper-guard-b2", "Фильм", "", 2025, false, false, "", "", "", 0);
        Film anime = new("zona/tvseries/vesper-guard-b2", "Аниме", "", 2025, true, true, "", "", "", 0);
        Film foreign = new("other/tvseries/vesper-guard-b2", "Чужой", "", 2025, true, false, "", "", "", 0);
        Film unknown = new("other-1", "Other", "", 2020, true, false, "", "", "", 0);
        Film badPath = new("zona/tvseries/../vesper-guard-b2", "Плохой", "", 2025, true, false, "", "", "", 0);
        Film feedMovie = new("num-movie-1", "Movie", "", 2020, false, false, "", "", "", 0);
        Film series = new("zona/tvseries/vesper-guard-b2", "Сериал", "", 2025, true, false, "", "", "", 0);
        Assert((await SeasonService.SeasonsAsync(null!, CancellationToken.None)).Count == 0, "null film");
        Assert((await SeasonService.SeasonsAsync(movie, CancellationToken.None)).Count == 0, "movie seasons");
        Assert((await SeasonService.SeasonsAsync(anime, CancellationToken.None)).Count == 0, "anime seasons");
        Assert((await SeasonService.SeasonsAsync(foreign, CancellationToken.None)).Count == 0, "foreign id");
        Assert((await SeasonService.SeasonsAsync(unknown, CancellationToken.None)).Count == 0, "unknown id");
        Assert((await SeasonService.SeasonsAsync(badPath, CancellationToken.None)).Count == 0, "bad path id");
        Assert((await SeasonService.SeasonsAsync(feedMovie, CancellationToken.None)).Count == 0, "feed movie");
        Assert((await SeasonService.EpisodesAsync(movie, 1, CancellationToken.None)).Count == 0, "movie episodes");
        Assert((await SeasonService.EpisodesAsync(anime, 1, CancellationToken.None)).Count == 0, "anime episodes");
        Assert((await SeasonService.EpisodesAsync(series, 0, CancellationToken.None)).Count == 0, "season zero");
        Assert((await SeasonService.EpisodesAsync(series, -1, CancellationToken.None)).Count == 0, "negative season");
        Assert((await SeasonService.EpisodesAsync(series, 1000, CancellationToken.None)).Count == 0, "season too large");
        Assert(calls == 0, "invalid input reached network: " + calls);

        using CancellationTokenSource pre = new();
        pre.Cancel();
        bool seasonsCanceled = false, episodesCanceled = false;
        try { await SeasonService.SeasonsAsync(series, pre.Token); } catch (OperationCanceledException) { seasonsCanceled = true; }
        try { await SeasonService.EpisodesAsync(series, 1, pre.Token); } catch (OperationCanceledException) { episodesCanceled = true; }
        Assert(seasonsCanceled && episodesCanceled, "pre-cancelled token was not propagated");
        Assert(calls == 0, "cancellation must not call network: " + calls);
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
    }
});

await Check("season service binds season pages and recovers from failures", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-season-guard-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    try
    {
        const string wrongSlug = "/tvseries/vesper-wrong-b2";
        Film wrongFilm = new("zona" + wrongSlug, "Не тот сезон", "", 2025, true, false, "", "", "", 0);
        const string wrongPage = """
            <a class="entity-season is-selected" href="/tvseries/vesper-wrong-b2/season-1">1</a>
            <span class="entity-episode-link" data-episode="1"></span>
            <span class="entity-episode-link" data-episode="2"></span>
            """;
        CatalogHttp.NetworkOverride = (_, _, _) => Task.FromResult(wrongPage);
        Assert((await SeasonService.EpisodesAsync(wrongFilm, 2, CancellationToken.None)).Count == 0, "wrong selected season accepted");
        Assert((await SeasonService.EpisodesAsync(wrongFilm, 1, CancellationToken.None)).SequenceEqual(new[] { 1, 2 }), "matching season page");

        const string offlineSlug = "/tvseries/vesper-offline-b2";
        Film offlineFilm = new("zona" + offlineSlug, "Оффлайн", "", 2025, true, false, "", "", "", 0);
        CatalogHttp.NetworkOverride = (_, _, _) => throw new IOException("offline simulation");
        Assert((await SeasonService.SeasonsAsync(offlineFilm, CancellationToken.None)).Count == 0, "offline seasons");
        Assert((await SeasonService.EpisodesAsync(offlineFilm, 1, CancellationToken.None)).Count == 0, "offline episodes");
        CatalogHttp.NetworkOverride = (url, _, _) => Task.FromResult(url == ZonaCatalog.Base + offlineSlug
            ? "<a class='entity-season' href='/tvseries/vesper-offline-b2/season-1'>1</a>"
            : "<a class='entity-season is-selected' href='/tvseries/vesper-offline-b2/season-1'>1</a><span class='entity-episode-link' data-episode='1'></span>");
        Assert((await SeasonService.SeasonsAsync(offlineFilm, CancellationToken.None)).SequenceEqual(new[] { 1 }), "recovery seasons");
        Assert((await SeasonService.EpisodesAsync(offlineFilm, 1, CancellationToken.None)).SequenceEqual(new[] { 1 }), "recovery episodes");

        const string cancelSlug = "/tvseries/vesper-cancel-b2";
        Film cancelFilm = new("zona" + cancelSlug, "Отмена", "", 2025, true, false, "", "", "", 0);
        CatalogHttp.NetworkOverride = async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
            return "never";
        };
        using CancellationTokenSource cts = new();
        cts.CancelAfter(150);
        Stopwatch sw = Stopwatch.StartNew();
        bool underwayCanceled = false;
        try { await SeasonService.SeasonsAsync(cancelFilm, cts.Token); } catch (OperationCanceledException) { underwayCanceled = true; }
        sw.Stop();
        Assert(underwayCanceled, "cancellation was not thrown");
        Assert(sw.ElapsedMilliseconds < 3000, "cancellation took too long: " + sw.ElapsedMilliseconds);
        using CancellationTokenSource cts2 = new();
        cts2.CancelAfter(150);
        sw.Restart();
        underwayCanceled = false;
        try { await SeasonService.EpisodesAsync(cancelFilm, 1, cts2.Token); } catch (OperationCanceledException) { underwayCanceled = true; }
        sw.Stop();
        Assert(underwayCanceled, "episode cancellation was not thrown");
        Assert(sw.ElapsedMilliseconds < 3000, "episode cancellation took too long: " + sw.ElapsedMilliseconds);
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("season service resolves feed series by exact match", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-season-feed-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    try
    {
        const string slug = "/tvseries/vesper-feed-c3";
        const string title = "Фикстурный сериал";
        Film feed = new("num-tv-424242", title, "", 2025, true, false, "", "", "", 0);
        string baseUrl = ZonaCatalog.Base + slug;
        string season2Url = baseUrl + "/season-2";
        const string searchHtml = """
            <ul class="results">
              <li class="results-item-wrap">
                <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/7777/7777777.jpg">
                <a class="results-item" href="/tvseries/vesper-feed-c3" title="Фикстурный сериал (2025)">
                  <div class="results-item-title">Фикстурный сериал</div>
                  <span class="results-item-rating"><span>7.1</span></span>
                  <span class="results-item-year">2025</span>
                </a>
              </li>
              <li class="results-item-wrap">
                <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/7777/7777778.jpg">
                <a class="results-item" href="/tvseries/vesper-feed-other" title="Другой (2025)">
                  <div class="results-item-title">Другой</div>
                  <span class="results-item-year">2025</span>
                </a>
              </li>
              <li class="results-item-wrap">
                <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927240.jpg">
                <a class="results-item" href="/tvseries/vesper-feed-older" title="Фикстурный сериал (2024)">
                  <div class="results-item-title">Фикстурный сериал</div>
                  <span class="results-item-year">2024</span>
                </a>
              </li>
            </ul>
            """;
        const string seasonsHtml = """
            <a class="entity-season is-selected" href="/tvseries/vesper-feed-c3/season-1">1</a>
            <a class="entity-season" href="/tvseries/vesper-feed-c3/season-2">2</a>
            """;
        const string season2Html = """
            <a class="entity-season is-selected" href="/tvseries/vesper-feed-c3/season-2">2</a>
            <span class="entity-episode-link" data-episode="2"></span>
            <span class="entity-episode-link" data-episode="1"></span>
            """;
        List<string> calls = new();
        CatalogHttp.NetworkOverride = (url, _, _) =>
        {
            calls.Add(url);
            if (url.StartsWith(ZonaCatalog.Base + "/search/", StringComparison.Ordinal)) return Task.FromResult(searchHtml);
            if (url == baseUrl) return Task.FromResult(seasonsHtml);
            if (url == season2Url) return Task.FromResult(season2Html);
            throw new IOException("unexpected URL " + url);
        };
        IReadOnlyList<int> seasons = await SeasonService.SeasonsAsync(feed, CancellationToken.None);
        Assert(seasons.SequenceEqual(new[] { 1, 2 }), "feed seasons: " + string.Join(",", seasons));
        Assert(calls.Count == 2, "search + title calls: " + calls.Count + " [" + string.Join(",", calls) + "]");
        IReadOnlyList<int> episodes = await SeasonService.EpisodesAsync(feed, 2, CancellationToken.None);
        Assert(episodes.SequenceEqual(new[] { 1, 2 }), "feed episodes: " + string.Join(",", episodes));
        Assert(calls.Count == 3, "feed calls: " + calls.Count + " [" + string.Join(",", calls) + "]");
        Assert((await SeasonService.SeasonsAsync(feed, CancellationToken.None)).SequenceEqual(seasons), "feed cached seasons");
        Assert((await SeasonService.EpisodesAsync(feed, 2, CancellationToken.None)).SequenceEqual(episodes), "feed cached episodes");
        Assert(calls.Count == 3, "feed cache missed: " + calls.Count);
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("aniliberty safety checks", () =>
{
    using JsonDocument ok = JsonDocument.Parse("""{"is_blocked_by_geo":false,"is_blocked_by_copyrights":false,"age_rating":{"is_adult":false}}""");
    using JsonDocument geo = JsonDocument.Parse("""{"is_blocked_by_geo":true,"is_blocked_by_copyrights":false}""");
    using JsonDocument cp = JsonDocument.Parse("""{"is_blocked_by_geo":false,"is_blocked_by_copyrights":true}""");
    using JsonDocument adult = JsonDocument.Parse("""{"is_blocked_by_geo":false,"is_blocked_by_copyrights":false,"age_rating":{"is_adult":true}}""");
    using JsonDocument missing = JsonDocument.Parse("""{"is_blocked_by_geo":false}""");
    Assert(AniLibertyCatalog.Allowed(ok.RootElement), "allowed row");
    Assert(!AniLibertyCatalog.Allowed(geo.RootElement) && !AniLibertyCatalog.Allowed(cp.RootElement) &&
           !AniLibertyCatalog.Allowed(adult.RootElement) && !AniLibertyCatalog.Allowed(missing.RootElement), "blocked rows");
    Assert(AniLibertyCatalog.VideoAllowed("https://cache.libria.fun/videos/media/ts/10359/5/720/a.m3u8?countryIso=DE&isAuthorized=0"), "trusted hls");
    Assert(!AniLibertyCatalog.VideoAllowed("http://cache.libria.fun/x.m3u8"), "http hls");
    Assert(!AniLibertyCatalog.VideoAllowed("https://cache.libria.fun.example.org/x.m3u8"), "lookalike host");
    Assert(!AniLibertyCatalog.VideoAllowed("https://cache.libria.fun@evil.test/x.m3u8"), "userinfo host");
    Assert(!AniLibertyCatalog.VideoAllowed("https://cache.libria.fun/x.mp4"), "non hls");
    Assert(!AniLibertyCatalog.VideoAllowed("https://cache.libria.fun/x/../a.m3u8"), "traversal");
    return Task.CompletedTask;
});

await Check("shikimori russian voiceover confirmation (fixtures)", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-catalog-unit-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    try
    {
        int local = 0;
        string animeFixture = "";
        string seriesFixture = "";
        string translationsFixture = "";
        int calls = 0;
        CatalogHttp.NetworkOverride = (url, _, _) =>
        {
            if (url.StartsWith("https://shikimori.io/api/animes?")) return Task.FromResult(animeFixture);
            if (!url.StartsWith("https://smotret-anime.org/")) return Task.FromResult(EmptySearch(url));
            Interlocked.Increment(ref calls);
            string body = url.Contains("/api/series?") ? seriesFixture : translationsFixture;
            return Task.FromResult(body.Length > 0 ? body : throw new IOException("no fixture"));
        };
        async Task<bool> Confirm(long mal, string kind, bool isSeries, int episodes, string tr)
        {
            local++;
            int localId = 2000 + local;
            string seriesBody = $$"""{"id":{{localId}},"myAnimeListId":{{mal}},"year":2006,"type":"{{kind}}","isActive":1,"isHentai":0}""";
            seriesFixture = $$"""{"data":[{{seriesBody}}]}""";
            translationsFixture = tr.Replace("{SID}", localId.ToString()).Replace("{MAL}", mal.ToString());
            string title = "Тетрадь смерти " + mal;
            animeFixture = JsonSerializer.Serialize(new[] { new {
                id = mal, kind, name = "Death Note", russian = title, score = "8.6", status = "released",
                aired_on = "2006-01-01", released_on = "2006-11-30", episodes, episodes_aired = episodes,
                image = new { original = $"/system/animes/original/{mal}.jpg" }
            } });
            var result = await CatalogService.LoadPageAsync("search", title, 1, new(), default);
            return result.Items.Any(f => f.Shiki == mal && f.Series == isSeries);
        }
        string Track(int n, int currentlyActive = 1, string lang = "ru", string episodeType = "tv", string intValue = "1")
        {
            string ep = $$"""{"seriesId":{SID},"episodeType":"{{episodeType}}","isActive":1,"id":"{{100 + n}}","episodeInt":{{n}}}""";
            if (n == 1 && intValue != "1") ep = ep.Replace("\"episodeInt\":1", "\"episodeInt\":" + intValue);
            return $$"""{"seriesId":{SID},"type":"voiceRu","typeLang":"{{lang}}","typeKind":"voice","isActive":{{currentlyActive}},"episodeId":"{{100 + n}}","series":{"id":{SID},"myAnimeListId":{MAL},"year":2006,"type":"{{episodeType}}","isActive":1,"isHentai":0},"episode":{{ep}}}""";
        }
        string Tr(params string[] tracks) => """{"data":[""" + string.Join(",", tracks) + "]}";
        Assert(!await Confirm(1535, "tv", true, 37, Tr(Track(1), Track(2, 0))), "single active episode is not enough for a series");
        Assert(await Confirm(1536, "tv", true, 37, Tr(Track(1), Track(3))), "two distinct active episodes confirm series");
        Assert(await Confirm(1537, "tv", true, 37, Tr(Track(2), Track(1), Track(1, episodeType: "preview"))), "trailer entry is ignored");
        Assert(!await Confirm(1538, "tv", true, 37, Tr(Track(2), Track(1, lang: "uk"))), "uk track is not russian");
        Assert(!await Confirm(1539, "tv", true, 37, Tr(Track(2), Track(1, intValue: "1.5"))), "fractional episode ignored");
        Assert(await Confirm(1540, "movie", false, 1, Tr(Track(1, episodeType: "movie"))), "movie single episode confirms");
        Assert(calls >= 8, "fixtures were not used");
        CatalogHttp.NetworkOverride = null;
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("aniliberty anime leaves unknown country empty and keeps ordinary output", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-anime-country-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();
    const string catalogFixture = """
        {"data":[{
          "id":90001,
          "type":{"value":"TV"},
          "year":2024,
          "name":{"main":"Фикстурное аниме","english":"Fixture Anime","alternative":null},
          "shikimori":{"id":9001,"rating":8.1},
          "poster":{"preview":"/storage/releases/posters/90001/poster.jpg"},
          "description":"Описание",
          "episodes_total":2,
          "is_blocked_by_geo":false,
          "is_blocked_by_copyrights":false,
          "age_rating":{"is_adult":false},
          "genres":[{"name":"Драма"}]
        }],"meta":{"pagination":{"current_page":1,"total_pages":1}}}
        """;
    const string releaseFixture = """
        {"data":[{
          "id":90001,
          "genres":[{"name":"Драма"}],
          "members":[{"role":{"value":"voicing"}}],
          "episodes":[
            {"release_id":90001,"ordinal":1,"hls_1080":"https://cache.libria.fun/videos/media/ts/90001/1/1080/a.m3u8"},
            {"release_id":90001,"ordinal":2,"hls_1080":"https://cache.libria.fun/videos/media/ts/90001/2/1080/b.m3u8"}
          ]
        }]}
        """;
    List<string> calls = new();
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        calls.Add(url);
        if (url.StartsWith("https://api.anilibria.app/api/v1/anime/catalog/releases?", StringComparison.Ordinal))
            return Task.FromResult(catalogFixture);
        if (url.StartsWith("https://api.anilibria.app/api/v1/anime/releases/list?ids=90001", StringComparison.Ordinal))
            return Task.FromResult(releaseFixture);
        throw new IOException("unexpected URL " + url);
    };
    try
    {
        CatalogPage regular = await CatalogService.LoadPageAsync("anime-series", "", 1, new CatalogFilter(), CancellationToken.None);
        Assert(regular.Items.Count == 1, "regular anime output lost unknown-country card: " + regular.Items.Count);
        Film anime = regular.Items[0];
        Assert(anime.Id == "anime-9001" && anime.Anime && anime.Genres.Contains("Драма"), "fixture card fields");
        Assert(anime.Countries.Length == 0, "aniliberty guessed country: " + string.Join("/", anime.Countries));
        Assert(calls.Count >= 2, "aniliberty fixture was not used: " + calls.Count);

        CatalogPage japan = await CatalogService.LoadPageAsync("anime-series", "", 1,
            new CatalogFilter { Yes = new[] { "Япония" } }, CancellationToken.None);
        Assert(japan.Items.Count == 0, "unknown-country anime matched Japan filter");

        Film confirmedJapan = new("confirmed-jp", "Подтверждённая Япония", "", 2024, true, true,
            "https://aniliberty.top/storage/releases/posters/90001/poster.jpg", "", "", 8.1, 2, 1, 9001, 0)
        {
            Genres = new[] { "Драма" },
            Countries = new[] { "Япония" }
        };
        Film confirmedUsa = new("confirmed-us", "Подтверждённые США", "", 2024, true, true,
            "https://aniliberty.top/storage/releases/posters/90001/poster.jpg", "", "", 8.1, 2, 1, 9001, 0)
        {
            Genres = new[] { "Драма" },
            Countries = new[] { "США" }
        };
        Film[] mixed = { anime, confirmedJapan, confirmedUsa };
        Assert(new CatalogFilter().Apply(mixed, _ => false).Count == 3, "ordinary filter dropped unknown-country anime");
        Assert(new CatalogFilter { Include = new[] { "Драма" } }.Apply(mixed, _ => false).Count == 3,
            "genre filter dropped unknown-country anime");
        IReadOnlyList<Film> onlyJapan = new CatalogFilter { Yes = new[] { "Япония" } }.Apply(mixed, _ => false);
        Assert(onlyJapan.Count == 1 && onlyJapan[0].Id == "confirmed-jp", "country filter must use confirmed countries only");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("shikimori anime leaves unknown country empty", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-shiki-country-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();
    const string listFixture = """
        [{"id":9002,"name":"Fixture Anime","russian":"Фикстурное аниме",
          "image":{"original":"/system/animes/original/9002.jpg"},"kind":"tv","score":"8.2",
          "status":"released","aired_on":"2024-01-01","released_on":"2024-03-31",
          "episodes":12,"episodes_aired":12,"description":"Описание"}]
        """;
    const string translationsFixture = """
        {"data":[
          {"seriesId":7002,"type":"voiceRu","typeLang":"ru","typeKind":"voice","isActive":1,"episodeId":101,
           "series":{"id":7002,"myAnimeListId":9002,"year":2024,"type":"tv","isActive":1,"isHentai":0},
           "episode":{"id":101,"seriesId":7002,"isActive":1,"episodeType":"tv","episodeInt":1}},
          {"seriesId":7002,"type":"voiceRu","typeLang":"ru","typeKind":"voice","isActive":1,"episodeId":102,
           "series":{"id":7002,"myAnimeListId":9002,"year":2024,"type":"tv","isActive":1,"isHentai":0},
           "episode":{"id":102,"seriesId":7002,"isActive":1,"episodeType":"tv","episodeInt":2}}
        ]}
        """;
    List<string> calls = new();
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        lock (calls) calls.Add(url);
        if (url.StartsWith("https://shikimori.io/api/animes?search=", StringComparison.Ordinal))
            return Task.FromResult(listFixture);
        if (url == "https://smotret-anime.org/api/series?myAnimeListId=9002&isHentai=0&limit=2")
            return Task.FromResult("""{"data":[{"id":7002,"myAnimeListId":9002,"year":2024,"type":"tv","isActive":1,"isHentai":0}]}""");
        if (url == "https://smotret-anime.org/api/translations?type=voiceRu&seriesId=7002&limit=20")
            return Task.FromResult(translationsFixture);
        if (url == "https://shikimori.io/api/animes/9002")
            return Task.FromResult("""{"id":9002,"genres":[{"russian":"Драма","name":"Drama"}]}""");
        return Task.FromResult(EmptySearch(url));
    };
    try
    {
        var films = (await CatalogService.LoadPageAsync("search", "Фикстурное аниме (2024)", 1, new(), default)).Items;
        Assert(films.Count == 1, "shikimori fixture count: " + films.Count);
        Film anime = films[0];
        Assert(anime.Id == "anime-9002" && anime.Anime && anime.Genres.Contains("Драма"), "shikimori fixture fields");
        Assert(anime.Countries.Length == 0, "shikimori guessed country: " + string.Join("/", anime.Countries));
        Assert(calls.Any(url => url == "https://shikimori.io/api/animes/9002"), "genre request fixture missing");
        IReadOnlyList<Film> onlyJapan = new CatalogFilter { Yes = new[] { "Япония" } }.Apply(new[] { anime }, _ => false);
        Assert(onlyJapan.Count == 0, "shikimori anime matched Japan filter without confirmation");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("catalog cache invalidates legacy guessed-country results", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-cache-country-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    try
    {
        Directory.CreateDirectory(Documents.ResultsDir);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const string animeScope = "q=|p=1|f=s0,e0,r0,o0,w0,i,x,y,n|go1";
        string legacy = $$"""
            {"Version":2,"Section":"anime","Query":"{{animeScope}}","Saved":{{now}},"HasMore":false,
             "Items":[{"Id":"anime-9001","Title":"Фикстура","Original":"Fixture","Year":2024,
               "Series":true,"Anime":true,"Poster":"https://aniliberty.top/storage/releases/posters/90001/poster.jpg",
               "Backdrop":"","Overview":"","Rating":8.1,"Episodes":2,"Season":1,"Shiki":9001,"Liberty":90001,
               "Genres":["Драма"],"Countries":["Япония"]}]}
            """;
        string path = Path.Combine(Documents.ResultsDir, Documents.Hash("anime|" + animeScope) + ".json");
        File.WriteAllText(path, legacy);
        CatalogHttp.NetworkOverride = (_, _, _) => throw new IOException("offline");
        Assert((await CatalogService.LoadAsync("anime", "", default)).Count == 0, "legacy version accepted");
        File.WriteAllText(path, legacy.Replace("\"Version\":2", "\"Version\":3").Replace("[\"Япония\"]", "[]"));
        var loaded = await CatalogService.LoadAsync("anime", "", default);
        Assert(loaded.Count == 1 && loaded[0].Countries.Length == 0, "fresh cache must keep empty countries");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("unknown section is empty", async () =>
{
    IReadOnlyList<Film> rows = await CatalogService.LoadAsync("unknown", "", CancellationToken.None);
    Assert(rows.Count == 0, "unknown section");
});

await Check("search combines providers, removes duplicates and honors the query year", async () =>
{
    string? previous = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    string root = Path.Combine(Path.GetTempPath(), "vesper-merged-" + Guid.NewGuid().ToString("N"));
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();
    int firstPageRequests = 0, totalCalls = 0;
    int outdatedDetails = 0;
    int rutubeYear = 2024;
    string Card(string slug, string title, int year = 2024) => $"""
        <li class="results-item-wrap">
          <meta itemprop="image" content="https://img1.zonapic.com/images/film_240/123/42.jpg">
          <a class="results-item" href="/movies/{slug}" title="{title} ({year})">
            <div class="results-item-title">{title}</div><span class="results-item-year">{year}</span>
          </a>
        </li>
        """;
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        Interlocked.Increment(ref totalCalls);
        if (url == ZonaCatalog.SearchUrl("Ёж") || url.StartsWith("https://api.anilibria.app/", StringComparison.Ordinal))
            Interlocked.Increment(ref firstPageRequests);
        if (url == ZonaCatalog.SearchUrl("Ёж"))
            return Task.FromResult(Card("woods", "Лесной ёж") + Card("other", "Лиса") + Card("old", "Ёж", 2021));
        if (url == ZonaCatalog.Base + "/movies/old") Interlocked.Increment(ref outdatedDetails);
        if (url.StartsWith(ZonaCatalog.Base + "/movies/", StringComparison.Ordinal))
            return Task.FromResult("<html><body></body></html>");
        if (url.StartsWith("https://rutube.ru/", StringComparison.Ordinal))
        {
            Assert(url.Contains($"year={rutubeYear}&"), "query year not sent to RUTUBE");
            return Task.FromResult("""
                [
                  {"id":"rutube-11111111111111111111111111111111","name":"Еж","year":2024,
                   "type":"movie","poster":"https://pic.rtbcdn.ru/a.jpg"},
                  {"id":"rutube-22222222222222222222222222222222","name":"Ёж","year":2020,
                   "type":"movie","poster":"https://pic.rtbcdn.ru/b.jpg"},
                  {"id":"rutube-33333333333333333333333333333333","name":"Лесной — ёж","year":2024,
                   "type":"movie","poster":"https://pic.rtbcdn.ru/c.jpg"}
                ]
                """);
        }
        if (url.StartsWith("https://releases.yourok.ru/", StringComparison.Ordinal))
            return Task.FromResult("""{"items":[]}""");
        if (url.StartsWith("https://api.anilibria.app/", StringComparison.Ordinal) ||
            url.StartsWith("https://shikimori.io/", StringComparison.Ordinal)) return Task.FromResult("[]");
        throw new IOException("unexpected catalog URL " + url);
    };
    try
    {
        var result = await CatalogService.LoadPageAsync("search", "Ёж (2024)", 1, new(), CancellationToken.None);
        Assert(result.Items.Select(row => row.Id).SequenceEqual(
            new[] { "rutube-11111111111111111111111111111111", "zona/movies/woods" }), "search order or duplicates");
        Assert(!result.HasMore, "complete search is not partial");
        int beforeSort = totalCalls;
        var resorted = await CatalogService.LoadPageAsync("search", "Ёж (2024)", 1, new() { Sort = 2, Fresh = true }, CancellationToken.None);
        Assert(JsonSerializer.Serialize(result) == JsonSerializer.Serialize(resorted),
            "display options must reuse the fetched page");
        Assert(firstPageRequests == 2 && beforeSort == totalCalls, "repeated first-page sources");
        CatalogHttp.ClearMemory();
        if (Directory.Exists(Documents.RawDir)) Directory.Delete(Documents.RawDir, true);
        await CatalogService.LoadPageAsync("search", "Ёж (2024)", 2, new(), CancellationToken.None);
        Assert(firstPageRequests == 2, "repeated first-page searches on page 2");
        rutubeYear = 0;
        var filtered = await CatalogService.LoadPageAsync("search", "Ёж", 1, new() { Start = 2024, End = 2024 }, CancellationToken.None);
        Assert(filtered.Items.Select(row => row.Id).SequenceEqual(result.Items.Select(row => row.Id)), "exact year filter");
        Assert(outdatedDetails == 0, "requested details outside the selected year");
        var range = await CatalogService.LoadPageAsync("search", "Ёж", 1, new() { Start = 2021, End = 2024 }, CancellationToken.None);
        Assert(range.Items.Any(row => row.Id == "zona/movies/old"), "range excluded older film");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previous);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
});

const string artworkUrl = "https://img1.zonapic.com/images/film_240/5512/5512084.jpg";
static Task<string?> DecodeArtwork(byte[] bytes, CancellationToken ct) =>
    Task.FromResult(bytes is [1, 2, 3] ? "decoded" : null);

await Check("artwork retries a stalled body, a bad image and an HTTP error, then remembers the working host", async () =>
{
    var handler = new ArtworkDownloads(attempt => attempt switch
    {
        1 => new() { Content = new StreamContent(new StalledImageStream()) },
        2 => new() { Content = new ByteArrayContent([9]) },
        3 => new(System.Net.HttpStatusCode.NotFound),
        _ => new() { Content = new ByteArrayContent([1, 2, 3]) },
    });
    using var client = new HttpClient(handler);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var result = await ArtworkDownload.LoadAsync(client, artworkUrl, DecodeArtwork, deadline.Token);
    Assert(result is { Image: "decoded", Bytes: [1, 2, 3] }, "bad image returned for the poster cache");
    Assert(handler.Requests.Select(uri => uri.Host).Distinct().Count() == 4, "did not switch hosts");
    Assert(handler.Requests.All(uri => uri.AbsolutePath == new Uri(artworkUrl).AbsolutePath), "different image requested");

    await ArtworkDownload.LoadAsync(client, artworkUrl, DecodeArtwork, deadline.Token);
    Assert(handler.Requests.Count == 5 && handler.Requests[4] == handler.Requests[3], "working mirror not preferred");
});

await Check("artwork stops on caller cancellation without trying a mirror", async () =>
{
    var handler = new ArtworkDownloads(_ => new() { Content = new StreamContent(new StalledImageStream()) });
    using var client = new HttpClient(handler);
    using var cancellation = new CancellationTokenSource();
    var pending = ArtworkDownload.LoadAsync(client, artworkUrl, DecodeArtwork, cancellation.Token);
    cancellation.Cancel();
    try
    {
        await pending;
        throw new Exception("caller cancellation was swallowed");
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    Assert(handler.Requests.Count == 1, "caller cancellation triggered another request");
});

await Check("artwork skips forbidden URLs and isolates a single-source failure", async () =>
{
    var handler = new ArtworkDownloads(_ => throw new TaskCanceledException("request timed out"));
    using var client = new HttpClient(handler);
    var blocked = await ArtworkDownload.LoadAsync(client, "https://example.org/bad.jpg", DecodeArtwork, default);
    Assert(blocked == null && handler.Requests.Count == 0, "unknown host requested");
    var failed = await ArtworkDownload.LoadAsync(client, "https://aniliberty.top/storage/releases/posters/7/test.jpg",
        DecodeArtwork, default);
    Assert(failed == null && handler.Requests.Count == 1 && handler.Requests[0].Host == "api.anilibria.app",
        "single-source timeout was not isolated");
});

await Check("artwork probe checks a ranged GET when HEAD is inconclusive", async () =>
{
    foreach (int status in new[] { 200, 400, 403, 405 })
    {
        var handler = new ArtworkHandler(status, 206);
        using var client = new HttpClient(handler);
        bool? valid = await CatalogHttp.ProbeAsync(client, "https://example.org/frame.jpg", default);
        Assert(valid == true && handler.Range == "bytes=0-0", $"HEAD {status} hid a valid image");
    }
    foreach (int status in new[] { 200, 404, 410 })
    {
        var handler = new ArtworkHandler(status, 206, headLength: 4096);
        using var client = new HttpClient(handler);
        bool? valid = await CatalogHttp.ProbeAsync(client, "https://example.org/frame.jpg", default);
        Assert(valid == (status == 200) && handler.Range == null, $"retried a definitive HEAD {status}");
    }
});

await Check("a rejected range request does not mark artwork as missing", async () =>
{
    foreach (int head in new[] { 405, 400, 403 })
    foreach (int get in new[] { 400, 403 })
    {
        var handler = new ArtworkHandler(head, get);
        using var client = new HttpClient(handler);
        bool? valid = await CatalogHttp.ProbeAsync(client, "https://example.org/frame.jpg", default);
        Assert(valid == null && handler.Range == "bytes=0-0", $"cached HEAD {head} and ranged GET {get} as missing");
    }
});

await Check("artwork probe rejects empty GET responses and accepts small images", async () =>
{
    foreach (var (status, size) in new[] { (200, 0), (200, 100), (206, 100) })
    {
        using var client = new HttpClient(new ArtworkHandler(405, status, size));
        bool? valid = await CatalogHttp.ProbeAsync(client, "https://example.org/frame.jpg", default);
        Assert(valid == (size > 0), $"incorrect GET {status} verdict for an image of {size} bytes");
    }
});

await Check("catalog pager shares keys across pages and stops repeated pages", () =>
{
    var pager = new CatalogPager();
    Film film = new("a", "Лесной — ёж", "", 2024, false, false, "", "", "", 7);
    Assert(pager.ApplyPage(new([film], true)) == 1, "first film");
    Film[] rows = [
        film with { Id = "b", Title = "Лесной еж" },
        film with { Id = "c", Title = "Леснойеж" },
        film with { Id = "d", Year = 2023 },
        film with { Id = "e", Series = true }
    ];
    Assert(pager.ApplyPage(new(rows, true)) == 3 && pager.HasMore, "alias, punctuation, type and year");
    Assert(pager.ApplyPage(new(rows, true)) == 0 && pager.Finished, "page cycle");
    var reply = PlaybackCore.Call(new
    {
        op = "catalog.order", sort = 1,
        rows = pager.Films.Select(f => new { f.Year, f.Rating, f.Title, watched = f.Id == "a" })
    });
    Assert(CatalogCore.Select(reply, pager.Films).Select(f => f.Id).SequenceEqual(["c", "e", "d"]), "global order");
    return Task.CompletedTask;
});

await Check("catalog filter preserves records and uses watched flags only on request", async () =>
{
    Film[] rows = [
        new("a", "Первый", "", 2023, false, false, "", "", "", 7.5) { Genres = ["Короткий метр"] },
        new("b", "Второй", "", 2024, false, false, "", "", "", 8) { Genres = ["Короткометражка"] },
        new("c", "Третий", "", 2024, false, false, "", "", "", 8) { Genres = ["Короткий метр"] }
    ];
    var filter = new CatalogFilter { Include = ["Короткометражка"], Sort = 2 };
    var sorted = await CatalogCore.FilterAsync(rows, filter, _ => throw new Exception("unexpected history access"), default);
    Assert(sorted.SequenceEqual(new[] { rows[1], rows[2], rows[0] }) && ReferenceEquals(sorted[0], rows[1]), "stable indices");
    var fresh = await CatalogCore.FilterAsync(rows, filter with { Fresh = true }, id => id == "c", default);
    Assert(fresh.SequenceEqual(new[] { rows[1], rows[0] }), "watched filtering");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try
    {
        await CatalogCore.FilterAsync(rows, filter, null, canceled.Token);
        throw new Exception("filter cancellation ignored");
    }
    catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
});

await Check("search empty query is empty", async () =>
{
    IReadOnlyList<Film> rows = await CatalogService.LoadAsync("search", "   ", CancellationToken.None);
    Assert(rows.Count == 0, "empty search");
});

await Check("pre-cancelled token throws", async () =>
{
    using CancellationTokenSource cts = new();
    cts.Cancel();
    try
    {
        await CatalogService.LoadAsync("home", "", cts.Token);
        throw new Exception("cancellation was not propagated");
    }
    catch (OperationCanceledException)
    {
    }
});

await Check("cancellation during network is prompt", async () =>
{
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", Path.Combine(Path.GetTempPath(), "vesper-catalog-cancel-" + Guid.NewGuid().ToString("N")));
    CatalogHttp.NetworkOverride = async (_, _, ct) =>
    {
        await Task.Delay(TimeSpan.FromSeconds(20), ct);
        return "{}";
    };
    try
    {
        using CancellationTokenSource cts = new();
        cts.CancelAfter(150);
        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            await CatalogService.LoadAsync("search", "cancel-probe-" + Guid.NewGuid().ToString("N"), cts.Token);
            throw new Exception("cancellation was not thrown");
        }
        catch (OperationCanceledException)
        {
        }
        sw.Stop();
        Assert(sw.ElapsedMilliseconds < 3000, "cancellation took too long: " + sw.ElapsedMilliseconds);
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
    }
});

await Check("offline fallback does not renew raw cache or mark a page fresh", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-ttl-" + Guid.NewGuid().ToString("N"));
    string? previous = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    try
    {
        const string url = "https://example.test/ttl";
        Directory.CreateDirectory(Documents.RawDir);
        string file = Path.Combine(Documents.RawDir, Documents.Hash(url) + ".json");
        void Seed(int days) => File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new
        {
            Url = url, Saved = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds(), Body = "old"
        }));
        int calls = 0;
        CatalogHttp.NetworkOverride = (_, _, _) => { calls++; throw new IOException("offline"); };
        Seed(6);
        for (int i = 0; i < 2; i++)
            Assert(await Documents.GetAsync(url, CatalogFetchKind.Api, default) == "old", "missing fallback");
        Assert(calls == 2, "stale treated as fresh");

        string feed = CatalogReleaseFeed.NamedUrl("offline");
        File.WriteAllText(Path.Combine(Documents.RawDir, Documents.Hash(feed) + ".json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                Url = feed, Saved = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds(),
                Body = """{"items":[{"id":7,"media_type":"tv","release_date":"02.09.2024","torrent":[{"name":"Сериал"}]}]}"""
            }));
        for (int i = 0; i < 2; i++)
        {
            var result = await CatalogReleaseFeed.GetNamedAsync("offline", true, default);
            Assert(result.Ok && result.Items.Count == 1, "offline parsed feed");
        }
        Assert(calls == 4, "parsed feed extended the lifetime of a stale response");
        Seed(7);
        try
        {
            await Documents.GetAsync(url, CatalogFetchKind.Api, default);
            throw new Exception("expired fallback accepted");
        }
        catch (IOException) { }
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previous);
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }
});

await Check("Rust reads Windows v3 genres, countries and hasMore", async () =>
{
    using var cold = new ColdCatalog();
    var film = new Film("test-1", "Тестовый фильм", "Test Film", 2024, false, false, "", "", "Описание", 7.5)
    {
        Genres = ["Драма", "Триллер"], Countries = ["США", "Канада"]
    };
    const string scope = "q=|p=1|f=s0,e0,r0,o0,w0,i,x,y,n";
    Directory.CreateDirectory(Documents.ResultsDir);
    var file = Path.Combine(Documents.ResultsDir, Documents.Hash("movies|" + scope) + ".json");
    var record = new { Version = 3, Section = "movies", Query = scope, HasMore = true,
        Saved = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Items = new[] { film } };
    File.WriteAllText(file, JsonSerializer.Serialize(record));
    CatalogHttp.NetworkOverride = (_, _, _) => throw new IOException("offline");
    try
    {
        var page = await CatalogService.LoadPageAsync("movies", "", 1, new CatalogFilter(), default);
        var row = page.Items.Single();
        Assert(page.HasMore && row.Genres.SequenceEqual(film.Genres) && row.Countries.SequenceEqual(film.Countries), "metadata");
    }
    finally { CatalogHttp.NetworkOverride = null; }
});

await Check("zona detail metadata and server filter path", async () =>
{
    const string listing = """
        <select name="genre">
          <option value="0" label="Жанры">Жанры</option>
          <option value="genre-drama" label="драма">драма</option>
          <option value="genre-komediia" label="комедия">комедия</option>
        </select>
        <select name="country">
          <option value="country-ssha" label="США">США</option>
        </select>
        """;
    CatalogFilter filter = new()
    {
        Include = new[] { "Драма" },
        Start = 2024,
        End = 2024,
        Rating = 7,
        Yes = new[] { "США" }
    };
    using var cold = new ColdCatalog();
    var urls = new System.Collections.Concurrent.ConcurrentBag<string>();
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        urls.Add(url);
        return Task.FromResult(listing);
    };
    try
    {
        async Task Load(CatalogFilter query, int page) =>
            await CatalogService.LoadPageAsync("movies", "", page, query, default);
        await Load(filter, 11);
        Assert(urls.Contains(ZonaCatalog.Base + "/movies/filter/genre-drama/year-2024/country-ssha/rating-7?page=11"),
            "filter path: " + string.Join(",", urls));
        await Load(new CatalogFilter { Include = ["Драма", "Комедия"] }, 12);
        Assert(urls.Contains(ZonaCatalog.Base + "/movies?page=12"), "multiple genres must not build an AND server rule");
    }
    finally { CatalogHttp.NetworkOverride = null; CatalogHttp.ClearMemory(); }
    ZonaCard card = new("/tvseries/fixture", "Сериал", 2024, true,
        "https://img4.zonapic.com/images/film_240/5927/5927239.jpg", 7.5);
    const string detail = """
        <span class="js-title" itemprop="name">Сериал 18+</span>
        <meta itemprop="alternativeHeadline" content="Fixture Show"/>
        <meta itemprop="image" content="https://img4.zonapic.com/images/film_240/5927/5927239.jpg"/>
        <meta itemprop="ratingValue" content="7.5"/>
        <video poster="https://img-vibio.imgzona.video/3112/3112358/frame00005.jpg"></video>
        <dd class="entity-desc-value js-genres" itemprop="genre">
          <a class="entity-desc-link" href="/tvseries/filter/genre-boevik"><span class="entity-desc-link-u">боевик</span></a>,
          <a class="entity-desc-link" href="/tvseries/filter/genre-kriminal"><span class="entity-desc-link-u">криминал</span></a>,
        </dd>
        <dd class="entity-desc-value js-countries">
          <a class="entity-desc-link" href="/tvseries/filter/country-ssha"><span class="entity-desc-link-u">США</span></a>
          <a class="entity-desc-link" href="/tvseries/filter/country-velikobritaniia"><span class="entity-desc-link-u">Великобритания</span></a>
        </dd>
        """;
    ZonaDetail parsed = ZonaCatalog.ParseDetail(detail, card);
    Assert(parsed.Genres.SequenceEqual(new[] { "Боевик", "Криминал" }), "genres: " + string.Join("|", parsed.Genres));
    Assert(parsed.Countries.SequenceEqual(new[] { "США", "Великобритания" }), "countries: " + string.Join("|", parsed.Countries));
});

await Check("paged catalog loads real pages, filters, dedups and caches by params", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-paged-fixture-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();
    CatalogHttp.ImageCheckOverride = (_, _) => Task.FromResult(true);
    List<string> calls = new();
    const string poster = "https://img4.zonapic.com/images/film_240/5927/5927239.jpg";
    const string backdrop = "https://img-vibio.imgzona.video/3112/3112358/frame00005.jpg";
    string DetailHtml(string path)
    {
        string tail = path.Substring(path.LastIndexOf('/') + 1);
        string genre = tail.StartsWith("comedy", StringComparison.Ordinal) ? "комедия" : "драма";
        string genreSlug = tail.StartsWith("comedy", StringComparison.Ordinal) ? "komediia" : "drama";
        string title = "Фильм " + tail;
        return $"""
            <span class="js-title" itemprop="name">{title}</span>
            <meta itemprop="alternativeHeadline" content="Original {tail}"/>
            <meta itemprop="image" content="{poster}"/>
            <meta itemprop="ratingValue" content="7.5"/>
            <video poster="{backdrop}"></video>
            <dd class="entity-desc-value js-genres" itemprop="genre">
              <a class="entity-desc-link" href="/movies/filter/genre-{genreSlug}"><span class="entity-desc-link-u">{genre}</span></a>,
            </dd>
            <dd class="entity-desc-value js-countries">
              <a class="entity-desc-link" href="/movies/filter/country-ssha"><span class="entity-desc-link-u">США</span></a>
            </dd>
            """;
    }
    string Card(string tail, string title) => $"""
        <li class="results-item-wrap">
          <meta itemprop="image" content="{poster}">
          <a class="results-item" href="/movies/{tail}" title="{title} (2024)">
            <div class="results-item-title" itemprop="name">{title}</div>
            <span class="results-item-rating"><span>7.5</span></span>
            <span class="results-item-year">2024</span>
          </a>
        </li>
        """;
    string ListingHtml(int page, string kind)
    {
        string prefix = kind == "comedy" ? "comedy" : "fixture";
        string cards = Card($"{prefix}-{page}-1", $"Фильм {prefix} {page} один") +
                       Card($"{prefix}-{page}-2", $"Фильм {prefix} {page} два");
        string nav = page < 3
            ? $"""<link rel="next" href="/movies/filter/genre-{(kind == "comedy" ? "komediia" : "drama")}?page={page + 1}">"""
            : """<div class="pagination"></div>""";
        return $"<ul class=\"results\">{cards}</ul>{nav}";
    }
    string Selects = """
        <select name="genre">
          <option value="0" label="Жанры">Жанры</option>
          <option value="genre-drama" label="драма">драма</option>
          <option value="genre-komediia" label="комедия">комедия</option>
        </select>
        <select name="country">
          <option value="country-ssha" label="США">США</option>
        </select>
        """;
    CatalogHttp.NetworkOverride = (url, kind, _) =>
    {
        calls.Add(url);
        if (url.EndsWith("/movies", StringComparison.Ordinal))
            return Task.FromResult(Selects + ListingHtml(1, "drama"));
        if (url.Contains("/movies/filter/genre-drama", StringComparison.Ordinal))
        {
            int page = url.Contains("page=2", StringComparison.Ordinal) ? 2 : url.Contains("page=3", StringComparison.Ordinal) ? 3 : 1;
            return Task.FromResult(ListingHtml(page, "drama"));
        }
        if (url.Contains("/movies/filter/genre-komediia", StringComparison.Ordinal))
            return Task.FromResult(Selects + ListingHtml(1, "comedy"));
        if (url.StartsWith(ZonaCatalog.Base + "/movies/", StringComparison.Ordinal) && !url.Contains("/filter/", StringComparison.Ordinal))
            return Task.FromResult(DetailHtml(url));
        if (url.StartsWith("https://releases.yourok.ru/releases/", StringComparison.Ordinal))
            return Task.FromResult("""{"items":[]}""");
        throw new IOException("unexpected URL " + url);
    };
    try
    {
        CatalogFilter drama = new()
        {
            Include = new[] { "Драма" },
            Start = 2024,
            End = 2024,
            Rating = 7
        };
        CatalogPage p1 = await CatalogService.LoadPageAsync("movies", "", 1, drama, CancellationToken.None);
        CatalogPage p2 = await CatalogService.LoadPageAsync("movies", "", 2, drama, CancellationToken.None);
        CatalogPage p3 = await CatalogService.LoadPageAsync("movies", "", 3, drama, CancellationToken.None);
        Assert(p1.Items.Count == 2 && p2.Items.Count == 2 && p3.Items.Count == 2, "page sizes");
        Assert(p1.HasMore && p2.HasMore && !p3.HasMore, "hasMore flags");
        HashSet<string> ids = p1.Items.Concat(p2.Items).Concat(p3.Items).Select(f => f.Id).ToHashSet();
        Assert(ids.Count == 6, "duplicate ids across pages");
        string[] genreNames = p1.Items.Concat(p2.Items).Concat(p3.Items).SelectMany(f => f.Genres).Distinct().ToArray();
        Assert(genreNames.SequenceEqual(new[] { "Драма" }), "genres missing: " + string.Join("|", genreNames));
        Assert(p1.Items.All(f => f.Countries.Contains("США")), "countries missing");
        Assert(calls.Any(u => u.Contains("/movies/filter/genre-drama/year-2024", StringComparison.Ordinal) &&
                              u.Contains("?page=2", StringComparison.Ordinal)),
            "page 2 must be a real provider page: " + string.Join(" ; ", calls));
        Assert(calls.Any(u => u.Contains("/movies/filter/genre-drama/year-2024", StringComparison.Ordinal) &&
                              u.Contains("?page=3", StringComparison.Ordinal)),
            "page 3 must be a real provider page");
        Assert(p1.Items.All(f => drama.Apply(new[] { f }, _ => false).Count == 1), "filter mismatch");

        int callsBeforeCache = calls.Count;
        CatalogPage again = await CatalogService.LoadPageAsync("movies", "", 1, drama, CancellationToken.None);
        Assert(again.Items.Select(f => f.Id).SequenceEqual(p1.Items.Select(f => f.Id)), "memory cache content");
        Assert(calls.Count == callsBeforeCache, "memory cache should avoid network");

        CatalogPage comedy = await CatalogService.LoadPageAsync("movies", "", 1, new CatalogFilter { Include = new[] { "Комедия" } }, CancellationToken.None);
        Assert(comedy.Items.Count == 2 && comedy.Items.All(f => f.Genres.Contains("Комедия")), "filter-specific cache page");
        Assert(calls.Any(u => u.Contains("/movies/filter/genre-komediia", StringComparison.Ordinal)), "comedy filter not sent");

        int callsBeforeDisk = calls.Count;
        CatalogPage disk = await CatalogService.LoadPageAsync("movies", "", 1, drama, CancellationToken.None);
        Assert(disk.Items.Count == 2 && disk.HasMore, "disk cache page");
        Assert(disk.Items[0].Genres.SequenceEqual(p1.Items[0].Genres), "disk cache metadata");
        Assert(calls.Count == callsBeforeDisk, "disk cache should avoid network");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ImageCheckOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("paged catalog skips invalid candidates without holes and never treats failure as end", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-hole-fixture-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();
    CatalogHttp.ImageCheckOverride = (_, _) => Task.FromResult(true);
    const string poster = "https://img4.zonapic.com/images/film_240/5927/5927239.jpg";
    const string backdrop = "https://img-vibio.imgzona.video/3112/3112358/frame00005.jpg";
    string DetailHtml(string title, bool withBackdrop) => $"""
        <span class="js-title" itemprop="name">{title}</span>
        <meta itemprop="alternativeHeadline" content="Original"/>
        <meta itemprop="image" content="{poster}"/>
        <meta itemprop="ratingValue" content="7.1"/>
        {(withBackdrop ? $"<video poster=\"{backdrop}\"></video>" : "")}
        <dd itemprop="genre"><a href="/movies/filter/genre-drama"><span>драма</span></a></dd>
        <dd><a href="/movies/filter/country-ssha"><span>США</span></a></dd>
        """;
    string Card(string tail, string title) => $"""
        <li class="results-item-wrap">
          <meta itemprop="image" content="{poster}">
          <a class="results-item" href="/movies/{tail}" title="{title} (2024)">
            <div class="results-item-title">{title}</div>
            <span class="results-item-rating"><span>7.1</span></span>
            <span class="results-item-year">2024</span>
          </a>
        </li>
        """;
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        if (url == ZonaCatalog.Base + "/movies")
            return Task.FromResult("<div class=\"pagination\"></div>" +
                Card("fixture-nobackdrop", "Без кадра") + Card("fixture-good", "С кадром"));
        if (url == ZonaCatalog.Base + "/movies/fixture-nobackdrop")
            return Task.FromResult(DetailHtml("Без кадра", false));
        if (url == ZonaCatalog.Base + "/movies/fixture-good")
            return Task.FromResult(DetailHtml("С кадром", true));
        if (url == "https://releases.yourok.ru/releases/movies_id.json")
            return Task.FromResult("""
                {"items":[
                  {"id":1,"media_type":"movie","release_date":"01.01.2024","vote_average":7.0,
                   "torrent":[{"name":"Нет в зоне","date":"10.12.2026"}]},
                  {"id":2,"media_type":"movie","release_date":"01.01.2024","vote_average":7.0,
                   "torrent":[{"name":"Есть в зоне","date":"09.12.2026"}]}
                ]}
                """);
        if (url.StartsWith(ZonaCatalog.Base + "/search/", StringComparison.Ordinal))
        {
            if (url.Contains("%D0%95%D1%81%D1%82%D1%8C", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult("<ul class=\"results\">" +
                    Card("fixture-found", "Есть в зоне") + "</ul>");
            }
            return Task.FromResult("<div class=\"results-not-found\">Ничего не найдено</div>");
        }
        if (url == ZonaCatalog.Base + "/movies/fixture-found")
            return Task.FromResult(DetailHtml("Есть в зоне", true));
        if (url == "https://releases.yourok.ru/releases/tv_id.json")
            return Task.FromResult("""{"items":[]}""");
        throw new IOException("unexpected URL " + url);
    };
    try
    {
        CatalogPage page = await CatalogService.LoadPageAsync("movies", "", 1, new CatalogFilter(), CancellationToken.None);
        Assert(page.Items.Any(f => f.Id == "zona/movies/fixture-good"), "valid item after skipped candidate missing");
        Assert(page.Items.All(f => !string.IsNullOrEmpty(f.Backdrop)), "item without backdrop leaked");
        Assert(page.Items.Any(f => f.Id == "num-movie-2" && f.Genres.Contains("Драма") && f.Countries.Contains("США")),
            "feed candidate after miss missing: " + string.Join(",", page.Items.Select(f => f.Id)));

        CatalogHttp.NetworkOverride = (_, _, _) => throw new IOException("down");
        bool failed = false;
        try { await CatalogService.LoadPageAsync("anime-series", "", 1, new CatalogFilter(), CancellationToken.None); }
        catch (IOException) { failed = true; }
        Assert(failed, "total network failure must not look like an empty end page");

        string cancelRoot = Path.Combine(Path.GetTempPath(), "vesper-cancel-page-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", cancelRoot);
        CatalogHttp.ClearMemory();
        CatalogHttp.NetworkOverride = async (_, _, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct);
            return "{}";
        };
        using CancellationTokenSource cts = new();
        cts.CancelAfter(150);
        Stopwatch sw = Stopwatch.StartNew();
        bool canceled = false;
        try { await CatalogService.LoadPageAsync("movies", "", 1, new CatalogFilter(), cts.Token); }
        catch (OperationCanceledException) { canceled = true; }
        sw.Stop();
        Assert(canceled && sw.ElapsedMilliseconds < 3000, "LoadPageAsync cancellation was not prompt");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ImageCheckOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("cold home keeps verified Shikimori fallback when AniLiberty verify and Zona fail", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-home-fallback-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();

    static string FeedFixture(string media, int offset, int count)
    {
        string rows = string.Join(",", Enumerable.Range(1, count).Select(i =>
            $"{{\"id\":{offset + i},\"media_type\":\"{media}\",\"release_date\":\"01.01.2024\",\"vote_average\":7.0," +
            $"\"torrent\":[{{\"name\":\"Feed {media} {i}\",\"date\":\"10.12.2026\"}}]}}"));
        return "{\"items\":[" + rows + "]}";
    }

    const string libertyCatalog = """
        {"data":[{
          "id":90001,
          "type":{"value":"TV"},
          "year":2024,
          "name":{"main":"Проверяемый тайтл","english":"Verify Candidate","alternative":null},
          "shikimori":{"id":9001,"rating":8.1},
          "poster":{"preview":"/storage/releases/posters/90001/poster.jpg"},
          "description":"Описание",
          "episodes_total":2,
          "is_blocked_by_geo":false,
          "is_blocked_by_copyrights":false,
          "age_rating":{"is_adult":false},
          "genres":[{"name":"Драма"}]
        }],"meta":{"pagination":{"current_page":1,"total_pages":1}}}
        """;
    const string shikiList = """
        [
          {"id":9101,"name":"Verified Fallback","russian":"Проверенный резерв",
           "image":{"original":"/system/animes/original/9101.jpg"},"kind":"tv","score":"8.4",
           "status":"released","aired_on":"2024-01-01","released_on":"2024-03-31",
           "episodes":2,"episodes_aired":2,"description":"Описание"},
          {"id":9102,"name":"Unvoiced Fallback","russian":"Без озвучки",
           "image":{"original":"/system/animes/original/9102.jpg"},"kind":"tv","score":"7.1",
           "status":"released","aired_on":"2024-01-01","released_on":"2024-03-31",
           "episodes":2,"episodes_aired":2,"description":"Описание"}
        ]
        """;
    const string shikiSeriesVerified = """{"data":[{"id":7101,"myAnimeListId":9101,"year":2024,"type":"tv","isActive":1,"isHentai":0}]}""";
    const string shikiSeriesEmpty = """{"data":[]}""";
    const string shikiTranslationsVerified = """
        {"data":[
          {"seriesId":7101,"type":"voiceRu","typeLang":"ru","typeKind":"voice","isActive":1,"episodeId":101,
           "series":{"id":7101,"myAnimeListId":9101,"year":2024,"type":"tv","isActive":1,"isHentai":0},
           "episode":{"id":101,"seriesId":7101,"isActive":1,"episodeType":"tv","episodeInt":1}},
          {"seriesId":7101,"type":"voiceRu","typeLang":"ru","typeKind":"voice","isActive":1,"episodeId":102,
           "series":{"id":7101,"myAnimeListId":9101,"year":2024,"type":"tv","isActive":1,"isHentai":0},
           "episode":{"id":102,"seriesId":7101,"isActive":1,"episodeType":"tv","episodeInt":2}}
        ]}
        """;
    List<string> calls = new();
    int zonaSearchCalls = 0;
    int libertyVerifyCalls = 0;
    int shikiListCalls = 0;
    int shikiTranslationCalls = 0;
    CatalogHttp.NetworkOverride = async (url, _, ct) =>
    {
        calls.Add(url);
        if (url.StartsWith(ZonaCatalog.Base, StringComparison.Ordinal))
        {
            if (url.StartsWith(ZonaCatalog.Base + "/search/", StringComparison.Ordinal))
                Interlocked.Increment(ref zonaSearchCalls);
            await Task.Delay(250, ct).ConfigureAwait(false);
            throw new IOException("zona unavailable");
        }
        if (url == "https://releases.yourok.ru/releases/movies_id.json") return FeedFixture("movie", 0, 24);
        if (url == "https://releases.yourok.ru/releases/tv_id.json") return FeedFixture("tv", 10000, 24);
        if (url.StartsWith("https://api.anilibria.app/api/v1/anime/catalog/releases?", StringComparison.Ordinal))
            return libertyCatalog;
        if (url.StartsWith("https://api.anilibria.app/api/v1/anime/releases/list?ids=", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref libertyVerifyCalls);
            throw new IOException("liberty verification response missing");
        }
        if (url.StartsWith("https://shikimori.io/api/animes?order=popularity&kind=tv&", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref shikiListCalls);
            return shikiList;
        }
        if (url == "https://smotret-anime.org/api/series?myAnimeListId=9101&isHentai=0&limit=2")
            return shikiSeriesVerified;
        if (url == "https://smotret-anime.org/api/series?myAnimeListId=9102&isHentai=0&limit=2")
            return shikiSeriesEmpty;
        if (url == "https://smotret-anime.org/api/translations?type=voiceRu&seriesId=7101&limit=20")
        {
            Interlocked.Increment(ref shikiTranslationCalls);
            return shikiTranslationsVerified;
        }
        if (url == "https://shikimori.io/api/animes/9101")
            return """{"id":9101,"genres":[{"russian":"Драма","name":"Drama"}]}""";
        throw new IOException("unexpected URL " + url);
    };
    try
    {
        Stopwatch sw = Stopwatch.StartNew();
        CatalogPage home = await CatalogService.LoadPageAsync("home", "", 1, new CatalogFilter(), CancellationToken.None);
        sw.Stop();
        Assert(home.Items.Count == 1, "home fallback count: " + home.Items.Count + " in " + sw.ElapsedMilliseconds + "ms");
        Film film = home.Items[0];
        Assert(film.Id == "anime-9101" && film.Anime && film.Liberty == 0 && film.Shiki == 9101,
            "home fallback binding: " + film.Id);
        Assert(film.Title == "Проверенный резерв" &&
               film.Poster == "https://shikimori.io/system/animes/original/9101.jpg" && film.Backdrop == film.Poster,
            "home fallback metadata: " + film.Title + " / " + film.Poster);
        Assert(film.Genres.Contains("Драма") && (film.Countries?.Length ?? 0) == 0,
            "home fallback metadata or unknown country leaked");
        Assert(libertyVerifyCalls == 1, "AniLiberty verification was not attempted: " + libertyVerifyCalls);
        Assert(shikiListCalls == 1 && shikiTranslationCalls == 1,
            "Shikimori Russian voice check calls: list=" + shikiListCalls + ", voice=" + shikiTranslationCalls);
        Assert(zonaSearchCalls <= 12, "feed retried dead Zona host: " + zonaSearchCalls);
        Assert(sw.ElapsedMilliseconds < 1500, "cold home fallback took too long: " + sw.ElapsedMilliseconds + "ms");
        Assert(home.HasMore, "partial home page must stay retryable");
        Assert(!home.AllOk || !home.Cacheable, "fallback must not be treated as a fresh, complete page");

        sw.Restart();
        CatalogPage page2 = await CatalogService.LoadPageAsync("home", "", 2, new CatalogFilter(), CancellationToken.None);
        sw.Stop();
        Assert(page2.Items.Count == 1 && page2.Items[0].Id == "anime-9101",
            "home fallback page 2 count: " + page2.Items.Count);
        Assert(calls.Any(url => url.StartsWith("https://shikimori.io/api/animes?order=popularity&kind=tv&", StringComparison.Ordinal) &&
                                url.Contains("page=2", StringComparison.Ordinal)),
            "home fallback page 2 did not request provider page 2");
        Assert(sw.ElapsedMilliseconds < 1500, "home fallback page 2 took too long: " + sw.ElapsedMilliseconds + "ms");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("home uses AniLiberty without fallback and keeps empty filter empty", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-home-primary-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();

    const string libertyCatalog = """
        {"data":[{
          "id":90001,
          "type":{"value":"TV"},
          "year":2024,
          "name":{"main":"Проверяемый тайтл","english":"Verify Candidate","alternative":null},
          "shikimori":{"id":9001,"rating":8.1},
          "poster":{"preview":"/storage/releases/posters/90001/poster.jpg"},
          "description":"Описание",
          "episodes_total":2,
          "is_blocked_by_geo":false,
          "is_blocked_by_copyrights":false,
          "age_rating":{"is_adult":false},
          "genres":[{"name":"Драма"}]
        }],"meta":{"pagination":{"current_page":1,"total_pages":1}}}
        """;
    const string libertyRelease = """
        {"data":[{
          "id":90001,
          "genres":[{"name":"Драма"}],
          "members":[{"role":{"value":"voicing"}}],
          "episodes":[
            {"release_id":90001,"ordinal":1,"hls_1080":"https://cache.libria.fun/videos/media/ts/90001/1/1080/a.m3u8"},
            {"release_id":90001,"ordinal":2,"hls_1080":"https://cache.libria.fun/videos/media/ts/90001/2/1080/b.m3u8"}
          ]
        }]}
        """;
    int shikiCalls = 0;
    bool zonaListEmpty = false;
    CatalogHttp.NetworkOverride = (url, _, _) =>
    {
        if (url.StartsWith("https://shikimori.io", StringComparison.Ordinal) ||
            url.StartsWith("https://smotret-anime.org", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref shikiCalls);
            throw new IOException("fallback must not run");
        }
        if (url.StartsWith(ZonaCatalog.Base, StringComparison.Ordinal))
        {
            if (zonaListEmpty)
                return Task.FromResult("<div class=\"pagination\"></div>");
            throw new IOException("zona unavailable");
        }
        if (url == "https://releases.yourok.ru/releases/movies_id.json" ||
            url == "https://releases.yourok.ru/releases/tv_id.json")
            return Task.FromResult("""{"items":[]}""");
        if (url.StartsWith("https://api.anilibria.app/api/v1/anime/catalog/releases?", StringComparison.Ordinal))
            return Task.FromResult(libertyCatalog);
        if (url.StartsWith("https://api.anilibria.app/api/v1/anime/releases/list?ids=", StringComparison.Ordinal))
            return Task.FromResult(libertyRelease);
        throw new IOException("unexpected URL " + url);
    };
    try
    {
        CatalogPage home = await CatalogService.LoadPageAsync("home", "", 1, new CatalogFilter(), CancellationToken.None);
        Assert(home.Items.Count == 1 && home.Items[0].Id == "anime-9001" &&
               home.Items[0].Liberty == 90001 && home.Items[0].Shiki == 9001,
            "primary AniLiberty home item missing: " + home.Items.Count);
        Assert(shikiCalls == 0, "Shikimori fallback called on healthy AniLiberty: " + shikiCalls);

        CatalogHttp.ClearMemory();
        zonaListEmpty = true;
        CatalogPage filtered = await CatalogService.LoadPageAsync(
            "home", "", 1, new CatalogFilter { Rating = 10 }, CancellationToken.None);
        Assert(filtered.Items.Count == 0, "empty home filter returned items: " + filtered.Items.Count);
        Assert(!filtered.HasMore, "empty confirmed home filter must not claim more pages");
        Assert(shikiCalls == 0, "Shikimori fallback called for empty primary filter result: " + shikiCalls);
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

await Check("total home outage still throws instead of returning empty", async () =>
{
    string root = Path.Combine(Path.GetTempPath(), "vesper-home-outage-" + Guid.NewGuid().ToString("N"));
    string? previousCache = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root);
    CatalogHttp.ClearMemory();
    CatalogHttp.NetworkOverride = (_, _, _) => throw new IOException("offline simulation");
    try
    {
        bool failed = false;
        try { await CatalogService.LoadPageAsync("home", "", 1, new CatalogFilter(), CancellationToken.None); }
        catch (IOException) { failed = true; }
        Assert(failed, "total home network failure must throw");
    }
    finally
    {
        CatalogHttp.NetworkOverride = null;
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previousCache);
        try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (Exception) { }
    }
});

if (offline)
{
    CatalogHttp.NetworkOverride = (_, _, _) => throw new IOException("offline simulation");
    foreach (string section in new[] { "home", "movies", "series", "anime" })
    {
        Stopwatch sw = Stopwatch.StartNew();
        IReadOnlyList<Film> rows = await CatalogService.LoadAsync(section, "", CancellationToken.None);
        sw.Stop();
        Console.WriteLine($"OFFLINE {section}: {rows.Count} rows in {sw.ElapsedMilliseconds} ms");
        Assert(rows.Count > 0, "offline section is empty: " + section);
        Assert(rows.All(f => !string.IsNullOrEmpty(f.Poster)), "offline rows lost posters");
    }
    IReadOnlyList<Film> searchOffline = await CatalogService.LoadAsync("search", "MobLand", CancellationToken.None);
    Console.WriteLine($"OFFLINE search 'MobLand': {searchOffline.Count} rows");
    Assert(searchOffline.Count > 0 && searchOffline[0].Original == "MobLand", "offline search failed");
    CatalogHttp.NetworkOverride = null;
    return failures == 0 ? 0 : 1;
}

if (live)
{
    DateTime started = DateTime.UtcNow;
    HashSet<string> imageUrls = new(StringComparer.Ordinal);
    foreach (string section in new[] { "home", "movies", "series", "anime" })
    {
        Stopwatch sw = Stopwatch.StartNew();
        var page = await CatalogService.LoadPageAsync(section, "", 1, new CatalogFilter(), CancellationToken.None);
        IReadOnlyList<Film> rows = page.Items;
        sw.Stop();
        Console.WriteLine($"LIVE {section}: {rows.Count} rows in {sw.ElapsedMilliseconds} ms, allOk={page.AllOk}, cacheable={page.Cacheable}");
        bool VerifiedBackup(Film f) => !page.Cacheable && f.Anime && f.Liberty == 0 && f.Shiki > 0 &&
            f.Id == "anime-" + f.Shiki && f.Poster.StartsWith("https://shikimori.io/", StringComparison.Ordinal) &&
            f.Backdrop == f.Poster && f.Genres.Length > 0 &&
            (f.Series ? f.Season >= 1 && f.Episodes >= 2 : f.Season == 0 && f.Episodes == 1);
        Assert(rows.Count >= 12, "too few rows in " + section);
        Assert(rows.All(f => !string.IsNullOrEmpty(f.Poster) && AllowedArtwork(f.Poster)), "bad poster in " + section);
        Assert(rows.All(f => !string.IsNullOrEmpty(f.Backdrop) && AllowedArtwork(f.Backdrop)), "bad backdrop in " + section);
        Assert(rows.Select(f => f.Id).Distinct().Count() == rows.Count, "duplicate ids in " + section);
        Assert(rows.Select(f => (f.Series ? "s:" : "m:") + f.Year + ":" + CatalogText.Normalized(f.Title)).Distinct().Count() == rows.Count, "duplicate title keys in " + section);
        Assert(rows.All(f => f.Year is >= 1900 and <= 2100 && f.Title.Length > 0 && f.Rating is >= 0 and <= 10), "bad fields in " + section);
        Assert(rows.All(f => !(f.Id + f.Title + f.Original + f.Overview + f.Poster + f.Backdrop).Contains("m3u8", StringComparison.OrdinalIgnoreCase)), "playback url leaked in " + section);
        if (section == "anime")
        {
            Assert(rows.All(f => VerifiedBackup(f) || (f.Anime && f.Liberty > 0 && f.Episodes > 0 && f.Shiki >= 0)), "anime bindings incomplete");
            Assert(rows.Where(f => !VerifiedBackup(f)).All(f => f.Series
                ? f.Season >= 1 && f.Episodes >= 2 && (f.Shiki > 0 ? f.Id == "anime-" + f.Shiki : f.Id == "anime-lib-" + f.Liberty)
                : f.Season == 0 && f.Episodes == 1 && f.Id == "anime-lib-" + f.Liberty), "anime type/season/episodes/id shape");
            Assert(rows.All(f => (f.Countries?.Length ?? 0) == 0), "anime live rows invented a country");
        }
        else if (section is "movies" or "series")
        {
            Assert(rows.All(f => !f.Anime && f.Liberty == 0 && f.Shiki == 0), "non-anime ids leaked into " + section);
        }
        else
        {
            Assert(rows.All(f => f.Anime ? VerifiedBackup(f) || (f.Liberty > 0 && f.Poster.Length > 0) : !f.Anime && f.Liberty == 0 && f.Shiki == 0), "mixed home bindings");
        }
        if (section == "anime")
        {
            Assert(rows.All(f => f.Original.Length > 0), "missing anime original title");
        }
        else if (section is "home" or "movies")
        {
            Assert(rows.Count(f => f.Original.Length > 0) >= rows.Count / 2, "missing original titles in " + section);
        }
        if (section == "series")
        {
            Assert(rows.Where(f => f.Id.StartsWith("zona/", StringComparison.Ordinal)).All(f => f.Episodes > 0), "series episodes missing");
        }
        foreach (Film f in rows) { imageUrls.Add(f.Poster); imageUrls.Add(f.Backdrop); }
        foreach (Film f in rows.Take(5))
            Console.WriteLine($"  {f.Id} | {f.Title} | {f.Original} | {f.Year} | S={f.Series} A={f.Anime} ep={f.Episodes} s={f.Season} sh={f.Shiki} lib={f.Liberty} r={f.Rating:F1}");
        if (!page.AllOk || !page.Cacheable)
        {
            Console.WriteLine($"  partial or stale {section} page, no cache hit expected");
            continue;
        }
        Stopwatch sw2 = Stopwatch.StartNew();
        IReadOnlyList<Film> again = await CatalogService.LoadAsync(section, "", CancellationToken.None);
        sw2.Stop();
        Assert(again.Count == rows.Count && sw2.ElapsedMilliseconds < 1000, "page cache miss in " + section);
        Console.WriteLine($"  cached re-load: {again.Count} rows in {sw2.ElapsedMilliseconds} ms");
    }
    foreach (string query in new[] { "Тетрадь смерти", "Натиск", "MobLand", "1917", "Человек-паук 2026", "Атака титанов", "Fool Night", "Тайный дневник Верити 2026" })
    {
        Stopwatch sw = Stopwatch.StartNew();
        IReadOnlyList<Film> rows = await CatalogService.LoadAsync("search", query, CancellationToken.None);
        sw.Stop();
        Console.WriteLine($"LIVE search '{query}': {rows.Count} rows in {sw.ElapsedMilliseconds} ms");
        Assert(rows.Count > 0, "search returned nothing for " + query);
        Assert(rows.Select(f => f.Id).Distinct().Count() == rows.Count, "duplicate ids in search " + query);
        Assert(rows.All(f => AllowedArtwork(f.Poster) || f.Poster.Length == 0), "bad poster in search " + query);
        Assert(rows.All(f => AllowedArtwork(f.Backdrop) || f.Backdrop.Length == 0), "bad backdrop in search " + query);
        Assert(rows.Where(f => f.Anime).All(f => (f.Countries?.Length ?? 0) == 0), "anime search invented a country for " + query);
        foreach (Film f in rows.Take(5))
            Console.WriteLine($"  {f.Id} | {f.Title} | {f.Original} | {f.Year} | S={f.Series} A={f.Anime} ep={f.Episodes} s={f.Season} sh={f.Shiki} lib={f.Liberty} | P={(f.Poster.Length > 0)} B={(f.Backdrop.Length > 0)}");
        foreach (Film f in rows) { if (f.Poster.Length > 0) imageUrls.Add(f.Poster); if (f.Backdrop.Length > 0) imageUrls.Add(f.Backdrop); }
    }
    // Verify every unique artwork URL really resolves to an image.
    using HttpClient images = new() { Timeout = TimeSpan.FromSeconds(12) };
    images.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124 Safari/537.36");
    int badImages = 0, checkedImages = 0;
    using SemaphoreSlim gate = new(12, 12);
    await Task.WhenAll(imageUrls.Select(async url =>
    {
        await gate.WaitAsync();
        try
        {
            using HttpRequestMessage request = new(HttpMethod.Head, url);
            using HttpResponseMessage response = await images.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            string type = response.Content.Headers.ContentType?.MediaType ?? "";
            long? length = response.Content.Headers.ContentLength;
            bool okType = type.Length == 0 || type.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
            if (!response.IsSuccessStatusCode || !okType || (length.HasValue && length.Value <= 200))
            {
                Interlocked.Increment(ref badImages);
                Console.WriteLine($"  BAD IMAGE {(int)response.StatusCode} type='{type}' len={length} {url}");
            }
            Interlocked.Increment(ref checkedImages);
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref badImages);
            Console.WriteLine($"  BAD IMAGE ERROR {ex.Message} {url}");
        }
        finally { gate.Release(); }
    }));
    Console.WriteLine($"LIVE images checked: {checkedImages}, bad: {badImages}");
    Assert(badImages == 0, "some artwork URLs are broken");
    Console.WriteLine($"total live time {(DateTime.UtcNow - started).TotalSeconds:F1} s");
    return failures == 0 ? 0 : 1;
}

return failures == 0 ? 0 : 1;

sealed class ArtworkHandler(int headStatus, int getStatus, int size = 4096, int headLength = 0) : HttpMessageHandler
{
    public string? Range { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        bool get = request.Method == HttpMethod.Get;
        if (get) Range = request.Headers.Range?.ToString();
        int status = get ? getStatus : headStatus;
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)status);
        response.Content.Headers.ContentType = new("image/jpeg");
        response.Content.Headers.ContentLength = !get ? headLength : status == 206 ? 1 : size;
        if (status == 206) response.Content.Headers.ContentRange = new(0, 0, size);
        return Task.FromResult(response);
    }
}

sealed class ArtworkDownloads(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
{
    internal List<Uri> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request.RequestUri!);
        return Task.FromResult(respond(Requests.Count));
    }
}

sealed class StalledImageStream : MemoryStream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }
}
