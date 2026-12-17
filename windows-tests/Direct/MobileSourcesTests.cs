using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Vesper;

internal sealed class MobileSourcesTests : HttpMessageHandler
{
    private const string Poster = "https://img1.zonapic.com/images/film_240/42/42664.jpg";
    private const string RtId = "0123456789abcdef0123456789abcdef";
    private static readonly VideoRequest Request = VideoRequest.From(
        new Film("zona/movies/test", "Кино", "", 1973, false, false, Poster, "", "", 0), 0, 0);
    private string episode = "";
    private bool zeroOnly, unavailable, ambiguous;
    private int metadataCalls, sourceCalls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        if (uri.GetLeftPart(UriPartial.Authority) != "https://apirn1.mzona.net" || request.Method != HttpMethod.Get
            || !uri.Query.StartsWith("?params=") || request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
            throw new Exception("Unexpected API request");
        var sourceHeaders = request.Headers.Where(h => h.Key.StartsWith("X-Zona-", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (uri.AbsolutePath == "/getVideoSources")
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (sourceHeaders.Length != 2 || request.Headers.GetValues("X-Zona-App-Version").Single() != "1080"
                || !long.TryParse(request.Headers.GetValues("X-Zona-Ts").Single(), out var timestamp)
                || timestamp < now - 5 || timestamp > now)
                throw new Exception("Incorrect source API version or timestamp");
        }
        else if (sourceHeaders.Length != 0)
            throw new Exception("Source headers sent with a metadata request");
        using var args = JsonDocument.Parse(Uri.UnescapeDataString(uri.Query[8..]));
        var p = args.RootElement;
        string json;
        if (uri.AbsolutePath is "/getMovieOrSerialById" or "/search")
        {
            metadataCalls++;
            if (uri.AbsolutePath == "/search" ? p.GetProperty("query").GetString() != "Кино"
                : p.GetProperty("id").GetString() != "42664" || p.GetProperty("occupancy").GetString() != "Full")
                throw new Exception("Incorrect movie lookup");
            var item = new {
                id = 42664, _type = episode == "" ? "Movie" : "Serial", name = new { ru = "Кино" }, year = 1973,
                movieSourceTypes = new[] { "1", "3", "3" }, episodes = new[] { "S02E03" } };
            json = JsonSerializer.Serialize(new { data = ambiguous ? new[] { item, item with { id = 777 } } : new[] { item } });
        }
        else
        {
            sourceCalls++;
            if (uri.AbsolutePath != "/getVideoSources" || p.GetProperty("kinopoiskId").GetInt32() != 42664
                || p.GetProperty("episodeKey").GetString() != episode || p.GetProperty("trailer").GetBoolean()
                || !p.GetProperty("movieSourceTypes").EnumerateArray().Select(e => e.GetString()).SequenceEqual(["1", "3"]))
                throw new Exception("Incorrect source lookup");
            if (unavailable) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            object Row(string key, int id = 42664, string? ep = null, int type = 1) =>
                new { kinopoisk_id = id, episode_key = ep ?? episode, video_source_type_id = type,
                    video_content_type_id = 1, download_link_key = key };
            object[] data = zeroOnly ? [Row("0")] :
            [
                Row("0"), Row("https://ok.ru/video/42"), Row("https://ok.ru/video/42/"),
                Row("https://rutube.ru/video/" + RtId + "/", type: 3),
                Row("https://ok.ru/video/43", id: 1), Row("https://ok.ru/video/44", ep: "S01E01"),
                Row("https://ok.ru/video/45", type: 7), Row("https://ok.ru/video/46?token=hidden"),
                Row("https://ok.ru.evil.example/video/47"), Row("https://127.0.0.1/a.mp4"),
                Row("http://ok.ru/video/48"), Row("javascript:bad()")
            ];
            json = JsonSerializer.Serialize(new { data });
        }
        return Task.FromResult(new HttpResponseMessage { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var handler = new MobileSourcesTests();
        using var http = new HttpClient(handler);
        var api = new MobileVideoSources(http);
        handler.ambiguous = true;
        await api.FindAsync(Request with { Poster = Poster.Replace("zonapic.com", "example.org") }, default);
        check(handler.metadataCalls == 1 && handler.sourceCalls == 0, "ambiguous title search never guesses an ID");
        handler.ambiguous = false;
        await api.FindAsync(Request with { Year = 1974 }, default);
        await api.FindAsync(Request with { Title = "Другой фильм" }, default);
        await api.FindAsync(Request with { Season = 2, Episode = 3 }, default);
        check(handler.sourceCalls == 0, "reject mismatched film, year or kind before requesting sources");
        var result = await api.FindAsync(Request, default);
        check(result.Publications is [{ Provider: "ОК", Key: "42" }, { Provider: "RUTUBE", Key: RtId }],
            "only recognized publication IDs for the exact movie survive");
        handler.episode = "S02E03";
        var serial = Request with { Season = 2, Episode = 3, Poster = "" };
        await api.FindAsync(serial with { Episode = 4 }, default);
        check(handler.sourceCalls == 1, "do not query missing episode");
        var episode = await api.FindAsync(serial, default);
        check(episode.Publications.Length == 2 && episode.Publications.All(s => s.Request == serial),
            "exact episode key and types from metadata");
        var ok = new SourceTests("ОК") { Search = _ => [] };
        var local = new SourceTests("Local");
        var pipeline = new DirectStreams(new VideoSourceCatalog(ok, local), api);
        var rows = await pipeline.ResolveAsync(serial, default);
        check(rows.Count == 2 && rows.Any(r => r.Source is { Key: "42", Provider: "ОК" }),
            "mobile source routed through registered extractor alongside search");
        handler.zeroOnly = true;
        check((await pipeline.ResolveAsync(serial, default)).Single().Source?.Provider == "Local" && ok.Extractions == 1,
            "zero key never becomes a stream");
        handler.unavailable = true;
        check((await pipeline.ResolveAsync(serial, default)).Single().Source?.Provider == "Local",
            "source API failure preserves independent providers");
        try { await api.FindAsync(serial, new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { check(true, "mobile request cancellation"); }
    }

    internal static async Task LiveAsync(Action<bool, string> check)
    {
        var api = new MobileVideoSources();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var (id, title, year, isSeries) in new[] {
            (42664, "Иван Васильевич меняет профессию", 1973, false),
            (258687, "Интерстеллар", 2014, false),
            (178707, "Сверхъестественное", 2005, true) })
        {
            var film = new Film("qa", title, "", year, isSeries, false,
                id == 42664 ? Poster : "", "", "", 0);
            var result = await api.FindAsync(VideoRequest.From(film, 1, 1), timeout.Token);
            Console.WriteLine($"{title} types={result.TypeCount} records={result.RecordCount} zeroKeys={result.ZeroKeys} recognized={result.Publications.Length}");
            check(result.TypeCount > 0 && result.RecordCount > 0, "received catalog records, playback not implied");
        }
    }
}
