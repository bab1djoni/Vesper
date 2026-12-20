using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper.Tests;

internal static class RustAnimeTests
{
    private const string Master = "/s11/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Variant = "https://cdn1.anivids.link/vod7" + Master + "/fhd.mp4/chunk.m3u8?temporary";
    private const string Vost = "https://video.animetop.info/720/2147383622.mp4";
    private static readonly Film Series = Check.AnimeSeries("Звезда", "Star", 2026, 2, 40748);

    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("Anime: map all Rust providers and cache by request", ContractAsync));
        tests.Add(("Anime: send zero season and episode for movies", MovieAsync));
        tests.Add(("Anime: guard invalid queries and reject untrusted replies", RejectInvalidAsync));
        tests.Add(("Anime: never cache empty, failed or canceled results", RetryAsync));
        tests.Add(("AniDUB: refresh the same master and height with playback user agent", RefreshAsync));
    }

    private static JsonObject Row(string provider, string voice, string url, int height = 720) => new()
    {
        ["provider"] = provider, ["voice"] = voice, ["url"] = url,
        ["height"] = height, ["master"] = provider == "anidub" ? Master : null
    };

    private static Task<JsonDocument> Reply(params JsonNode[] rows) =>
        Task.FromResult(JsonDocument.Parse(new JsonObject { ["streams"] = new JsonArray(rows) }.ToJsonString()));

    private static async Task ContractAsync()
    {
        var requests = new List<JsonObject>();
        var providers = new Dictionary<string, (string Studio, string Label, string Url)>
        {
            ["animego"] = ("JAM CLUB", "Плеер сайта · Авто", "https://test.ya-low1.site/ab/Abc12345678/master.m3u8"),
            ["animevost"] = ("AnimeVost", "720p", Vost),
            ["tsm"] = ("Студия МИР", "720p", "https://nero.studiomir.club/animes/vids/encoded/107/2/hls/720/070cb4c10efb65ceff705ba370d3d0be_720.m3u8"),
            ["sameband"] = ("Студийная Банда", "SameBand", "https://sameband.studio/v/anime/Star/Star%20-%2002_RUS_1/index.m3u8"),
            ["animedia"] = ("AniMedia", "AniMedia", "https://a1.aser.pro/content/stream/star/002_555/hls/720/index.m3u8"),
            ["anidub"] = ("AniDUB", "AniDUB", Variant)
        };
        var client = new RustAnimeProvider((request, ct) =>
        {
            requests.Add(request);
            string id = request["provider"]!.GetValue<string>();
            var (studio, _, url) = providers[id];
            return Reply(Row(id, studio, url), Row(id, studio, url));
        });

        foreach (var (id, expected) in providers)
        {
            var option = (await client.ResolveAsync(Series, 2, id, default)).Single();
            Check.Same(id, option.AnimeProvider!);
            Check.Same(expected.Label, option.Label);
            Check.Same(expected.Studio, option.Studio);
            Check.Same(expected.Url, option.Url);
            Check.Equal(id == "anidub" ? Master : null, option.AniDubMaster);
            Check.Count(1, await client.ResolveAsync(Series, 2, id, default));
        }
        Check.Equal(providers.Count, requests.Count);
        foreach (var request in requests)
        {
            Check.Same("provider", request["op"]!.GetValue<string>());
            Check.Same("resolve", request["mode"]!.GetValue<string>());
            Check.Same(DownloadHttp.UserAgent, request["userAgent"]!.GetValue<string>());
            var query = request["query"]!;
            Check.Same(Series.Id, query["filmId"]!.GetValue<string>());
            Check.Same(Series.Title, query["title"]!.GetValue<string>());
            Check.Same(Series.Original, query["original"]!.GetValue<string>());
            Check.Equal(Series.Year, query["year"]!.GetValue<int>());
            Check.Equal(Series.Season, query["season"]!.GetValue<int>());
            Check.Equal(Series.Shiki, query["shiki"]!.GetValue<int>());
            Check.Equal(2, query["episode"]!.GetValue<int>());
        }
        await client.ResolveAsync(Series, 3, "animevost", default);
        await client.ResolveAsync(Series with { Season = 1 }, 2, "animevost", default);
        client.Clear();
        await client.ResolveAsync(Series, 2, "animevost", default);
        Check.Equal(providers.Count + 3, requests.Count);
    }

    private static async Task MovieAsync()
    {
        var film = Check.AnimeMovie("Твоё имя", "Kimi no Na wa.", 2016, 32281) with { Season = 1 };
        var client = new RustAnimeProvider((request, _) =>
        {
            Check.Equal(0, request["query"]!["episode"]!.GetValue<int>());
            Check.Equal(0, request["query"]!["season"]!.GetValue<int>());
            return Reply(Row("animevost", "AnimeVost", Vost.Replace("720/", ""), 480),
                Row("animevost", "AnimeVost", Vost));
        });
        var rows = await client.ResolveAsync(film, 0, "animevost", default);
        Check.True(rows.Select(o => o.Height).SequenceEqual(new[] { 720, 480 }));
    }

    private static async Task RejectInvalidAsync()
    {
        var never = new RustAnimeProvider((_, _) => throw new Exception("Unexpected engine request"));
        foreach (Film invalid in new[] { Series with { Anime = false }, Series with { Title = "  " },
            Series with { Year = 0 }, Series with { Season = -1 }, Series with { Series = false } })
            Check.Empty(await never.ResolveAsync(invalid, 2, "animevost", default));
        foreach (string provider in new[] { "tsm", "sameband", "animedia" })
            Check.Empty(await never.ResolveAsync(Series with { Series = false }, 0, provider, default));
        Check.Empty(await never.ResolveAsync(Series, 2, "unknown", default));
        Check.Empty(await never.ResolveAsync(Series, 0, "animevost", default));

        foreach (string url in new[] { Vost.Replace("https:", "http:"), Vost.Replace(".info/", ".info:443/"),
            Vost.Replace("video.", "user@video."), Vost.Replace(".info/", ".info.invalid/"),
            Vost + "#fragment", Vost + "?query", Vost.Replace("/720/", "/../") })
        {
            var client = new RustAnimeProvider((_, _) => Reply(Row("animevost", "AnimeVost", url),
                Row("tsm", "Студия МИР", Vost), Row("animevost", "AnimeVost", Vost, 0), new JsonObject()));
            Check.Empty(await client.ResolveAsync(Series, 2, "animevost", default));
        }
    }

    private static async Task RetryAsync()
    {
        using var canceled = new CancellationTokenSource();
        int calls = 0;
        var client = new RustAnimeProvider((_, ct) =>
        {
            switch (++calls)
            {
                case 1: throw new IOException("offline");
                case 2: return Reply();
                case 3: canceled.Cancel(); break;
            }
            return Reply(Row("animevost", "AnimeVost", Vost));
        });
        await Check.ThrowsAsync<IOException>(() => client.ResolveAsync(Series, 2, "animevost", default));
        Check.Empty(await client.ResolveAsync(Series, 2, "animevost", default));
        await Check.ThrowsAsync<OperationCanceledException>(() => client.ResolveAsync(Series, 2, "animevost", canceled.Token));
        Check.Count(1, await client.ResolveAsync(Series, 2, "animevost", default));
        await Check.ThrowsAsync<OperationCanceledException>(() => client.ResolveAsync(Series, 2, "animevost", canceled.Token));
        Check.Equal(4, calls);
    }

    private static async Task RefreshAsync()
    {
        var selected = new StreamOption("AniDUB", Variant, 720, "AniDUB") { AniDubMaster = Master };
        int calls = 0;
        var client = new RustAnimeProvider((request, _) =>
        {
            Check.Same("anidub", request["provider"]!.GetValue<string>());
            Check.Same("refresh", request["mode"]!.GetValue<string>());
            Check.Same(Master, request["master"]!.GetValue<string>());
            Check.Same("Player/1", request["userAgent"]!.GetValue<string>());
            Check.Equal(720, request["height"]!.GetValue<int>());
            Check.False(request.ContainsKey("query"));
            var row = Row("anidub", "AniDUB", Variant.Replace("cdn1", "cdn2"));
            switch (++calls)
            {
                case 2: row["height"] = 480; break;
                case 3:
                    row["master"] = Master.Replace("s11", "s12");
                    row["url"] = Variant.Replace("s11", "s12");
                    break;
                case 4: row["url"] = Variant.Replace(".link/", ".link.invalid/"); break;
                case 5: return Reply();
            }
            return Reply(row);
        });
        var ready = await client.PrepareAniDubAsync(selected, "Player/1", default);
        Check.Same(Variant.Replace("cdn1", "cdn2"), ready!.Url);
        Check.Same(Master, ready.AniDubMaster!);
        for (int i = 0; i < 4; i++)
            Check.True(await client.PrepareAniDubAsync(selected, "Player/1", default) == null);
        Check.True(await client.PrepareAniDubAsync(selected with { AniDubMaster = "/../" }, "Player/1", default) == null);
        Check.Equal(5, calls);
        var offline = new RustAnimeProvider((_, _) => throw new IOException("offline"));
        Check.True(await offline.PrepareAniDubAsync(selected, "Player/1", default) == null);
        await Check.ThrowsAsync<OperationCanceledException>(() =>
            offline.PrepareAniDubAsync(selected, "Player/1", new CancellationToken(true)));
    }
}
