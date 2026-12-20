using System.IO;
using System.Text.Json;
using Vesper;
using static Vesper.CatalogText;

internal static class MobileSourcesTests
{
    internal static VideoSource[] ReadSources(DirectProvider? provider, VideoRequest query, JsonElement reply)
    {
        if (!TryProp(reply, "sources", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64)
            throw new InvalidDataException();
        var result = new List<VideoSource>();
        foreach (var row in rows.EnumerateArray())
        {
            string owner = Str(row, "provider"), key = Str(row, "key");
            // Mobile search only contributes publication IDs for the registered OK and RUTUBE extractors.
            var target = owner switch { "ok" => DirectProvider.Ok, "rutube" => DirectProvider.Rutube, _ => null };
            if (target == null || (provider != null && target != provider) || key.Length is 0 or > 128 || key.Contains("://")) continue;
            result.Add(new(query, target.Name, key, Str(row, "voice"), Int(row, "seconds"), Str(row, "channel")));
        }
        return result.ToArray();
    }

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
        var publications = ReadSources(null, serial, reply.RootElement);
        check(publications is [{ Provider: "ОК", Key: "42" }, { Provider: "RUTUBE" }]
            && publications.All(s => s.Request == serial), "mobile hints retain the episode and external provider");
        try { await DirectStreams.Default.ResolveAsync(serial, new CancellationToken(true)); throw new Exception("Cancellation ignored"); }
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
            using var reply = await ProviderEngine.CallAsync(DirectProvider.Request("mobile", query), timeout.Token, 10);
            var rows = ReadSources(null, query, reply.RootElement);
            Console.WriteLine($"{title} recognized={rows.Length}");
            check(rows.All(s => s.Request == query && s.Provider is "ОК" or "RUTUBE"),
                "mobile reply only contains recognized publication IDs, playback not implied");
        }
    }
}
