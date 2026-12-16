using System.Text.Json;

namespace Vesper.Tests;

internal static class AniLibertyTests
{
    private const string SeriesRelease = """
    {"id":8789,"type":{"value":"TV"},"year":2020,"name":{"main":"Магическая битва","english":"Jujutsu Kaisen"},
     "shikimori":{"id":40748},"mal":{"id":40748},"age_rating":{"is_adult":false},
     "is_blocked_by_geo":false,"is_blocked_by_copyrights":false,
     "episodes":[
       {"ordinal":1,"release_id":8789,
        "hls_480":"https://cache.libria.fun/videos/media/ts/8789/1/480/c.m3u8?countryIso=DE&isAuthorized=0",
        "hls_720":"https://cache.libria.fun/videos/media/ts/8789/1/720/b.m3u8?countryIso=DE&isAuthorized=0",
        "hls_1080":"https://cache.libria.fun/videos/media/ts/8789/1/1080/a.m3u8?countryIso=DE&isAuthorized=0"},
       {"ordinal":2,"release_id":8789,
        "hls_720":"https://cache.libria.fun/videos/media/ts/8789/2/720/d.m3u8"},
       {"ordinal":3,"release_id":8789,"hls_1080":"http://cache.libria.fun/videos/media/ts/8789/3/1080/e.m3u8"}
     ]}
    """;

    private const string MovieRelease = """
    {"id":5158,"type":{"value":"MOVIE"},"year":2017,"name":{"main":"Тетрадь смерти","english":"Death Note"},
     "shikimori":{"id":1535},"age_rating":{"is_adult":false},
     "is_blocked_by_geo":false,"is_blocked_by_copyrights":false,
     "episodes":[{"ordinal":1,"release_id":5158,
       "hls_1080":"https://cache.libria.fun/videos/media/ts/5158/1/1080/a.m3u8?countryIso=DE",
       "hls_720":"https://cache.libria.fun/videos/media/ts/5158/1/720/b.m3u8"}]}
    """;

    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("AniLiberty: checks blocked, age, year and type filters", ChecksAttributesAsync));
        tests.Add(("AniLiberty: resolves only the exact episode with quality priority", ResolvesEpisodeAsync));
        tests.Add(("AniLiberty: allowlist accepts HTTPS HLS with query and rejects unsafe URLs", AllowlistAsync));
        tests.Add(("AniLiberty: searches, matches catalog ids, caches and clears", FlowAsync));
        tests.Add(("AniLiberty: handles ambiguity, malformed bodies and failures", NegativeFlowAsync));
    }

    private static Task ChecksAttributesAsync()
    {
        Film film = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748);
        JsonElement row = Check.Json(SeriesRelease);
        Check.True(AniLibertyProvider.Allowed(row));
        Check.True(AniLibertyProvider.Same(film, row));
        Check.False(AniLibertyProvider.Same(Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2019, shiki: 40748), row));
        Check.False(AniLibertyProvider.Same(Check.AnimeMovie("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748), row));
        Check.False(AniLibertyProvider.Same(Check.AnimeSeries("Другое", "Jujutsu Kaisen", 2020, shiki: 0), row));
        Check.False(AniLibertyProvider.Same(Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, liberty: 8789), Check.Json(SeriesRelease.Replace("\"id\":8789", "\"id\":9999"))));
        Check.True(AniLibertyProvider.Same(Check.AnimeSeries("Что угодно", "Что угодно", 2020, liberty: 8789), row));
        Check.True(AniLibertyProvider.Same(Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748), row));
        JsonElement malFallback = Check.Json("""
        {"id":10,"type":{"value":"TV"},"year":2020,"name":{"main":"Магическая битва!"},
         "shikimori":{"id":0},"mal":{"id":40748},"is_blocked_by_geo":false,"is_blocked_by_copyrights":false}
        """);
        Check.True(AniLibertyProvider.Same(film, malFallback));
        Check.False(AniLibertyProvider.Same(Check.AnimeSeries("Магическая битва 2", "Jujutsu Kaisen", 2020, shiki: 40748), malFallback));

        foreach (string mutation in new[]
        {
            SeriesRelease.Replace("\"is_blocked_by_geo\":false", "\"is_blocked_by_geo\":true"),
            SeriesRelease.Replace("\"is_blocked_by_copyrights\":false", "\"is_blocked_by_copyrights\":true"),
            SeriesRelease.Replace("\"age_rating\":{\"is_adult\":false}", "\"age_rating\":{\"is_adult\":true}"),
            SeriesRelease.Replace("\"is_blocked_by_geo\":false,", ""),
            SeriesRelease.Replace("\"is_blocked_by_copyrights\":false,", "")
        })
        {
            JsonElement bad = Check.Json(mutation);
            Check.False(AniLibertyProvider.Allowed(bad), mutation);
            Check.False(AniLibertyProvider.Same(film, bad), mutation);
        }
        Check.True(AniLibertyProvider.Allowed(Check.Json("""
        {"id":1,"type":{"value":"TV"},"year":2020,"shikimori":{"id":1},
         "is_blocked_by_geo":false,"is_blocked_by_copyrights":false}
        """)));
        return Task.CompletedTask;
    }

    private static Task ResolvesEpisodeAsync()
    {
        Film film = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748);
        JsonElement data = Check.Json(SeriesRelease);
        IReadOnlyList<StreamOption> ep1 = AniLibertyProvider.EpisodeOptions(film, 1, data);
        Check.Count(3, ep1);
        Check.Same("1080p", ep1[0].Label);
        Check.Equal(1080, ep1[0].Height);
        Check.Same("https://cache.libria.fun/videos/media/ts/8789/1/1080/a.m3u8?countryIso=DE&isAuthorized=0", ep1[0].Url);
        Check.Same("AniLiberty", ep1[0].Studio);
        Check.Equal(720, ep1[1].Height);
        Check.Equal(480, ep1[2].Height);
        Check.Count(1, AniLibertyProvider.EpisodeOptions(film, 2, data));
        Check.Empty(AniLibertyProvider.EpisodeOptions(film, 3, data), "unsafe http quality must be skipped");
        Check.Empty(AniLibertyProvider.EpisodeOptions(film, 4, data));
        Check.Count(3, AniLibertyProvider.EpisodeOptions(film, 0, data), "provider validates episode before this helper");

        Film movie = Check.AnimeMovie("Тетрадь смерти", "Death Note", 2017, shiki: 1535);
        JsonElement movieData = Check.Json(MovieRelease);
        IReadOnlyList<StreamOption> movieOptions = AniLibertyProvider.EpisodeOptions(movie, 0, movieData);
        Check.Count(2, movieOptions);
        Check.Same("1080p", movieOptions[0].Label);
        Check.Empty(AniLibertyProvider.EpisodeOptions(Check.AnimeSeries("Тетрадь смерти", "Death Note", 2017, shiki: 1535), 1, movieData));

        string duplicate = SeriesRelease.Replace("\"ordinal\":2", "\"ordinal\":1");
        Check.Empty(AniLibertyProvider.EpisodeOptions(film, 1, Check.Json(duplicate)), "duplicate ordinal must be rejected");
        string wrongRelease = SeriesRelease.Replace("\"ordinal\":2,\"release_id\":8789", "\"ordinal\":2,\"release_id\":1");
        Check.Empty(AniLibertyProvider.EpisodeOptions(film, 2, Check.Json(wrongRelease)));
        return Task.CompletedTask;
    }

    private static Task AllowlistAsync()
    {
        string hashUrl = "https://cache.libria.fun/videos/media/ts/8789/1/1080/93729431f273cc2c1b7891965a3deda6.m3u8?countryIso=DE&isAuthorized=0";
        Check.True(AniLibertyProvider.VideoAllowed(hashUrl));
        Check.True(AniLibertyProvider.VideoAllowed("https://aniliberty.top/a/b.m3u8"));
        Check.True(AniLibertyProvider.VideoAllowed("https://anilibria.top/a/b.m3u8"));
        Check.True(AniLibertyProvider.VideoAllowed("https://x.y.libria.fun/a/b.m3u8?token=1"));
        foreach (string? bad in new[]
        {
            null, "", "http://cache.libria.fun/a.m3u8", "https://outside.invalid/a.m3u8",
            "https://libria.fun.evil.invalid/a.m3u8", "https://evil-libria.fun/a.m3u8",
            "https://user@cache.libria.fun/a.m3u8", "https://cache.libria.fun:443/a.m3u8",
            "https://cache.libria.fun:8443/a.m3u8", "https://cache.libria.fun/a.m3u8#frag",
            "https://cache.libria.fun/a/../b.m3u8", "https://cache.libria.fun/a/%2e%2e/b.m3u8",
            "https://cache.libria.fun/a/b.mp4", "https://cache.libria.fun/a/b.m3u8 ",
            " https://cache.libria.fun/a.m3u8", "HTTPS://cache.libria.fun/a.m3u8",
            "https://cache.libria.fun\\@evil.invalid/a.m3u8", "https://cache.libria.fun/a.m3u8\n",
            "https://cache.libria.fun/a/b.M3U8", "https://cache.libria.fun/" + new string('a', 4100) + ".m3u8"
        })
        {
            Check.False(AniLibertyProvider.VideoAllowed(bad), bad ?? "null");
        }
        return Task.CompletedTask;
    }

    private static async Task FlowAsync()
    {
        Film film = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748);
        string search = "[{\"id\":8789,\"type\":{\"value\":\"TV\"},\"year\":2020,\"name\":{\"main\":\"Магическая битва\"},\"shikimori\":{\"id\":40748},\"is_blocked_by_geo\":false,\"is_blocked_by_copyrights\":false,\"age_rating\":{\"is_adult\":false}}," +
                        "{\"id\":9470,\"type\":{\"value\":\"TV\"},\"year\":2023,\"name\":{\"main\":\"Магическая битва 2\"},\"shikimori\":{\"id\":51009},\"is_blocked_by_geo\":false,\"is_blocked_by_copyrights\":false}]";
        List<string> calls = new();
        AniLibertyProvider provider = new((path, ct) =>
        {
            calls.Add(path);
            if (path.StartsWith("app/search/releases?query=", StringComparison.Ordinal)) return Task.FromResult(search);
            if (path == "anime/releases/8789") return Task.FromResult(SeriesRelease);
            throw new IOException("unexpected " + path);
        });
        IReadOnlyList<StreamOption> found = await provider.ResolveAsync(film, 1, CancellationToken.None);
        Check.Count(3, found);
        Check.Equal(2, calls.Count);
        Check.True(calls[0].StartsWith("app/search/releases?query=", StringComparison.Ordinal), calls[0]);
        Check.False(calls[0].Contains('+'), calls[0]);
        Check.True(calls[0].Contains("%20", StringComparison.Ordinal), calls[0]);
        Check.Same("anime/releases/8789", calls[1]);

        Check.Count(3, await provider.ResolveAsync(film, 1, CancellationToken.None));
        Check.Equal(2, calls.Count, "cache must avoid repeated network calls");
        provider.Clear();
        Check.Count(3, await provider.ResolveAsync(film, 1, CancellationToken.None));
        Check.Equal(4, calls.Count);

        calls.Clear();
        AniLibertyProvider own = new((path, ct) =>
        {
            calls.Add(path);
            if (path == "anime/releases/8789") return Task.FromResult(SeriesRelease);
            throw new IOException("unexpected " + path);
        });
        Film byId = Check.AnimeSeries("Что угодно", "Anything", 2020, liberty: 8789);
        Check.Count(3, await own.ResolveAsync(byId, 1, CancellationToken.None));
        Check.Equal(1, calls.Count);
        Check.Same("anime/releases/8789", calls[0]);

        Film movie = Check.AnimeMovie("Тетрадь смерти", "Death Note", 2017, shiki: 1535);
        AniLibertyProvider movieProvider = new((path, ct) =>
        {
            if (path.StartsWith("app/search/releases?query=", StringComparison.Ordinal))
                return Task.FromResult("[{\"id\":5158,\"type\":{\"value\":\"MOVIE\"},\"year\":2017,\"name\":{\"main\":\"Тетрадь смерти\"},\"shikimori\":{\"id\":1535},\"is_blocked_by_geo\":false,\"is_blocked_by_copyrights\":false}]");
            if (path == "anime/releases/5158") return Task.FromResult(MovieRelease);
            throw new IOException("unexpected " + path);
        });
        IReadOnlyList<StreamOption> movieFound = await movieProvider.ResolveAsync(movie, 0, CancellationToken.None);
        Check.Count(2, movieFound);

        Film withLiberty = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748, liberty: 8789);
        List<string> libertyCalls = new();
        AniLibertyProvider conflict = new((path, ct) =>
        {
            libertyCalls.Add(path);
            return Task.FromResult(SeriesRelease);
        });
        Check.Count(3, await conflict.ResolveAsync(withLiberty, 1, CancellationToken.None));
        Check.Equal(1, libertyCalls.Count);
        Check.False(libertyCalls[0].StartsWith("app/search", StringComparison.Ordinal));
    }

    private static async Task NegativeFlowAsync()
    {
        Film film = Check.AnimeSeries("Магическая битва", "Jujutsu Kaisen", 2020, shiki: 40748);
        string row = "{\"id\":8789,\"type\":{\"value\":\"TV\"},\"year\":2020,\"name\":{\"main\":\"Магическая битва\"},\"shikimori\":{\"id\":40748},\"is_blocked_by_geo\":false,\"is_blocked_by_copyrights\":false}";
        AniLibertyProvider ambiguous = new((path, ct) =>
            Task.FromResult(path.StartsWith("app/search", StringComparison.Ordinal) ? "[" + row + "," + row + "]" : SeriesRelease));
        Check.Count(3, await ambiguous.ResolveAsync(film, 1, CancellationToken.None), "repeated same id is not ambiguous");

        string other = row.Replace("\"id\":8789", "\"id\":8790");
        AniLibertyProvider two = new((path, ct) =>
            Task.FromResult(path.StartsWith("app/search", StringComparison.Ordinal) ? "[" + row + "," + other + "]" : SeriesRelease));
        Check.Empty(await two.ResolveAsync(film, 1, CancellationToken.None));

        AniLibertyProvider emptySearch = new((path, ct) => Task.FromResult("[]"));
        Check.Empty(await emptySearch.ResolveAsync(film, 1, CancellationToken.None));
        AniLibertyProvider malformed = new((path, ct) => Task.FromResult("not json"));
        Check.Empty(await malformed.ResolveAsync(film, 1, CancellationToken.None));
        AniLibertyProvider badObject = new((path, ct) => Task.FromResult("{}"));
        Check.Empty(await badObject.ResolveAsync(film, 1, CancellationToken.None));
        AniLibertyProvider wrongReleaseId = new((path, ct) =>
            Task.FromResult(path.StartsWith("app/search", StringComparison.Ordinal) ? "[" + row + "]" : SeriesRelease.Replace("\"id\":8789", "\"id\":9999")));
        Check.Empty(await wrongReleaseId.ResolveAsync(film, 1, CancellationToken.None));
        AniLibertyProvider malformedRelease = new((path, ct) =>
            Task.FromResult(path.StartsWith("app/search", StringComparison.Ordinal) ? "[" + row + "]" : "{"));
        Check.Empty(await malformedRelease.ResolveAsync(film, 1, CancellationToken.None));

        int calls = 0;
        AniLibertyProvider local = new((path, ct) =>
        {
            calls++;
            return Task.FromResult("[]");
        });
        Check.Empty(await local.ResolveAsync(new Film("film-1", "Магическая битва", "", 2020, true, false, "", "", "", 0), 1, CancellationToken.None));
        Check.Empty(await local.ResolveAsync(film, 0, CancellationToken.None));
        Check.Empty(await local.ResolveAsync(film, 100000, CancellationToken.None));
        Check.Empty(await local.ResolveAsync(Check.AnimeMovie("Магическая битва", "", 2020, shiki: 40748), 1, CancellationToken.None));
        Check.Empty(await local.ResolveAsync(Check.AnimeSeries("", "", 2020, shiki: 40748), 1, CancellationToken.None));
        Check.Empty(await local.ResolveAsync(Check.AnimeSeries(new string('a', 181), "", 2020, shiki: 40748), 1, CancellationToken.None));
        Check.Equal(0, calls, "invalid inputs must not reach the network");

        AniLibertyProvider offline = new((path, ct) => throw new IOException("offline"));
        await Check.ThrowsAsync<IOException>(() => offline.ResolveAsync(film, 1, CancellationToken.None));
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Check.ThrowsAsync<OperationCanceledException>(() => offline.ResolveAsync(film, 1, canceled.Token));
    }
}
