using System.IO;
using System.Text.Json;
using Vesper;

internal static class MobileSourcesTests
{
    private const string Poster = "https://img1.zonapic.com/images/film_240/42/42664.jpg";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        var serial = new VideoRequest("qa", "Кино", "", 1973, 2, 3) { Poster = Poster };
        check((string?)DirectProvider.Request("mobile", serial)["query"]?["poster"] == Poster,
            "mobile request carries the poster for exact lookup");
        using var reply = JsonDocument.Parse("""
            {"sources":[{"provider":"ok","key":"42"},{"provider":"rutube","key":"0123456789abcdef0123456789abcdef"},
                        {"provider":"other","key":"47"},{"provider":"ok","key":"https://example.org/file.mp4"}]}
            """);
        var publications = DirectProvider.ReadSources(null, serial, reply.RootElement);
        check(publications is [{ Provider: "ОК", Key: "42" }, { Provider: "RUTUBE" }]
            && publications.All(s => s.Request == serial), "mobile hints retain the episode and external provider");
        var ok = new SourceTests("ОК") { Search = _ => [] };
        var local = new SourceTests("Local");
        var catalog = new VideoSourceCatalog(ok, local);
        var pipeline = new DirectStreams(catalog, (_, _) =>
            Task.FromResult<IReadOnlyList<VideoSource>>(publications));
        var rows = await pipeline.ResolveAsync(serial, default);
        check(rows.Count == 2 && rows.Any(r => r.Source is { Key: "42", Provider: "ОК" }),
            "mobile source routed through registered extractor alongside search");
        var voices = new DirectStreams(catalog, (_, _) =>
            Task.FromResult<IReadOnlyList<VideoSource>>([publications[0], publications[0] with { Key = "43" }]));
        check((await voices.ResolveAsync(serial, default)).Count(r => r.Source?.Provider == "ОК") == 2,
            "keep separate mobile publications whose voice is only known at extraction");
        var offline = new DirectStreams(catalog, (_, _) => throw new IOException());
        check((await offline.ResolveAsync(serial, default)).Single().Source?.Provider == "Local",
            "source API failure preserves independent providers");
        try { await DirectProvider.FindMobileAsync(serial, new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
        catch (OperationCanceledException) { check(true, "mobile request cancellation"); }
    }

    internal static async Task LiveAsync(Action<bool, string> check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        foreach (var (id, title, year, isSeries) in new[] {
            (42664, "Иван Васильевич меняет профессию", 1973, false),
            (258687, "Интерстеллар", 2014, false),
            (178707, "Сверхъестественное", 2005, true) })
        {
            var film = new Film("qa", title, "", year, isSeries, false,
                id == 42664 ? Poster : "", "", "", 0);
            var query = VideoRequest.From(film, 1, 1);
            var rows = await DirectProvider.FindMobileAsync(query, timeout.Token);
            Console.WriteLine($"{title} recognized={rows.Count}");
            check(rows.All(s => s.Request == query && s.Provider is "ОК" or "RUTUBE"),
                "mobile reply only contains recognized publication IDs, playback not implied");
        }
    }
}
