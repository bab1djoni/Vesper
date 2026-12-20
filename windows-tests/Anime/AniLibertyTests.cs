using System.Text.Json;

namespace Vesper.Tests;

internal static class AniLibertyTests
{
    private const string Streams = """
    {"streams":[
      {"height":1080,"url":"https://cache.libria.fun/a.m3u8?countryIso=DE&isAuthorized=0"},
      {"height":720,"url":"https://aniliberty.top/b.m3u8"},
      {"height":480,"url":"https://anilibria.top/c.m3u8"}
    ]}
    """;

    internal static void Register(List<(string, Func<Task>)> tests)
    {
        tests.Add(("AniLiberty: sends anime identifiers and maps engine qualities", ContractAsync));
        tests.Add(("AniLiberty: invalid input never starts the engine", GuardsAsync));
        tests.Add(("AniLiberty: caches by request and clears", CacheAsync));
        tests.Add(("AniLiberty: owner cancellation keeps the waiting caller connected", ContinueAfterCancellationAsync));
        tests.Add(("AniLiberty: coalesces requests and discards results cleared in flight", ConcurrentAsync));
        tests.Add(("AniLiberty: filters malformed and unsafe replies", InvalidRepliesAsync));
        tests.Add(("AniLiberty: propagates failures and cancellation without caching", FailuresAsync));
        tests.Add(("AniLiberty: allowlist accepts HTTPS HLS with query and rejects unsafe URLs", AllowlistAsync));
    }

    private static async Task ContractAsync()
    {
        List<JsonElement> queries = new();
        AniLibertyProvider provider = new((request, ct) =>
        {
            Check.False(request.Contains('\n'));
            JsonElement command = Check.Json(request);
            Check.Same("aniliberty", command.GetProperty("op").GetString()!);
            queries.Add(command.GetProperty("query"));
            return Task.FromResult(Streams);
        });

        Film series = Check.AnimeSeries("Сериал \"Битва\"", "", 2023, season: 2, shiki: 52991);
        var found = await provider.ResolveAsync(series, 2, default);
        Check.Count(3, found);
        Check.Same("1080p", found[0].Label);
        Check.True(found[0].Url == "https://cache.libria.fun/a.m3u8?countryIso=DE&isAuthorized=0");
        Check.Same("AniLiberty", found[0].Studio);
        Check.True(found.Select(s => s.Height).SequenceEqual(new[] { 1080, 720, 480 }));
        Check.Same(series.Title, queries[0].GetProperty("title").GetString()!);
        Check.True(queries[0].GetProperty("anime").GetBoolean());
        Check.Equal(2023, queries[0].GetProperty("year").GetInt32());
        Check.Equal(2, queries[0].GetProperty("season").GetInt32());
        Check.Equal(2, queries[0].GetProperty("episode").GetInt32());
        Check.Equal(52991, queries[0].GetProperty("shiki").GetInt32());
        Check.Equal(0, queries[0].GetProperty("liberty").GetInt32());

        Film film = Check.AnimeMovie("Фильм", "", 2017, liberty: 5158) with { Season = 1 };
        Check.Count(3, await provider.ResolveAsync(film, 0, default));
        Check.Equal(0, queries[1].GetProperty("season").GetInt32());
        Check.Equal(0, queries[1].GetProperty("episode").GetInt32());
        Check.Equal(0, queries[1].GetProperty("shiki").GetInt32());
        Check.Equal(5158, queries[1].GetProperty("liberty").GetInt32());

        await provider.ResolveAsync(series with { Season = 0 }, 99999, default);
        Check.Equal(1, queries[2].GetProperty("season").GetInt32());
        Check.Equal(99999, queries[2].GetProperty("episode").GetInt32());
    }

    private static async Task GuardsAsync()
    {
        AniLibertyProvider provider = new((_, _) => throw new Exception("Unexpected engine request"));
        Film series = Check.AnimeSeries("Сериал", "", 2020, shiki: 40748);
        Check.Empty(await provider.ResolveAsync(null!, 1, default));
        Check.Empty(await provider.ResolveAsync(series with { Anime = false }, 1, default));
        Check.Empty(await provider.ResolveAsync(series, 0, default));
        Check.Empty(await provider.ResolveAsync(series, 100000, default));
        Check.Empty(await provider.ResolveAsync(series with { Series = false }, 1, default));
        Check.Empty(await provider.ResolveAsync(series with { Shiki = 0 }, 1, default));
        Check.Empty(await provider.ResolveAsync(series with { Title = " \n " }, 1, default));
        Check.Empty(await provider.ResolveAsync(series with { Title = new string('a', 181) }, 1, default));
    }

    private static async Task ContinueAfterCancellationAsync()
    {
        int calls = 0;
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        AniLibertyProvider provider = new((_, ct) =>
            ++calls == 1 ? response.Task.WaitAsync(ct) : Task.FromResult(Streams));
        Film film = Check.AnimeSeries("Магическая битва", "", 2020, shiki: 40748);
        using var cancel = new CancellationTokenSource();
        var first = provider.ResolveAsync(film, 1, cancel.Token);
        var second = provider.ResolveAsync(film, 1, default);
        Check.Equal(1, calls);
        cancel.Cancel();
        await Check.ThrowsAsync<OperationCanceledException>(() => first);
        response.SetResult(Streams);
        Check.Count(3, await second.WaitAsync(TimeSpan.FromSeconds(2)));
        Check.Equal(1, calls);
    }

    private static async Task ConcurrentAsync()
    {
        int calls = 0;
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        AniLibertyProvider provider = new((_, _) => ++calls == 1 ? response.Task : Task.FromResult("{\"streams\":[]}"));
        Film film = Check.AnimeSeries("Магическая битва", "", 2020, shiki: 40748);
        var first = provider.ResolveAsync(film, 1, default);
        var second = provider.ResolveAsync(film, 1, default);
        Check.Equal(1, calls);
        using var cancel = new CancellationTokenSource();
        var waiting = provider.ResolveAsync(film, 1, cancel.Token);
        cancel.Cancel();
        await Check.ThrowsAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        provider.Clear();
        response.SetResult(Streams);
        Check.Count(3, await first);
        Check.Count(3, await second);
        Check.Count(0, await provider.ResolveAsync(film, 1, default));
        Check.Equal(2, calls);
    }

    private static async Task CacheAsync()
    {
        int calls = 0;
        AniLibertyProvider provider = new((_, _) =>
        {
            calls++;
            return Task.FromResult(Streams);
        });
        Film film = Check.AnimeSeries("Магическая битва", "", 2020, shiki: 40748);
        Check.Count(3, await provider.ResolveAsync(film, 1, default));
        Check.Count(3, await provider.ResolveAsync(film, 1, default));
        Check.Equal(1, calls);
        await provider.ResolveAsync(film, 2, default);
        await provider.ResolveAsync(film with { Season = 2 }, 2, default);
        await provider.ResolveAsync(film with { Liberty = 8789 }, 2, default);
        Check.Equal(4, calls);
        provider.Clear();
        Check.Count(3, await provider.ResolveAsync(film, 1, default));
        Check.Equal(5, calls);
    }

    private static async Task InvalidRepliesAsync()
    {
        Film film = Check.AnimeSeries("Магическая битва", "", 2020, shiki: 40748);
        string reply = "";
        AniLibertyProvider provider = new((_, _) => Task.FromResult(reply));
        foreach (string invalid in new[]
        {
            "not json", "[]", "{}", """{"streams":null}""", """{"streams":[]}""",
            """{"streams":[null,{},{"height":720,"url":true}]}""",
            """{"streams":[{"height":"720","url":"https://libria.fun/b.m3u8"}]}""",
            """{"streams":[{"height":720.1,"url":"https://libria.fun/b.m3u8"}]}""",
            """{"streams":[{"height":2160,"url":"https://libria.fun/b.m3u8"}]}""",
            """{"streams":[{"height":1080,"url":"https://outside.invalid/a.m3u8"}]}"""
        })
        {
            reply = invalid;
            Check.Empty(await provider.ResolveAsync(film, 1, default));
        }

        reply = """
        {"streams":[
          {"height":480,"url":"https://libria.fun/a.m3u8"},
          {"height":1080,"url":"http://libria.fun/c.m3u8"},
          {"height":720,"url":"https://libria.fun/b.m3u8"},
          {"height":720,"url":"https://libria.fun/b.m3u8"}
        ]}
        """;
        var safe = await provider.ResolveAsync(film, 1, default);
        Check.True(safe.Select(s => s.Height).SequenceEqual(new[] { 720, 480 }));
    }

    private static async Task FailuresAsync()
    {
        Film film = Check.AnimeSeries("Магическая битва", "", 2020, shiki: 40748);
        using var canceled = new CancellationTokenSource();
        int calls = 0;
        AniLibertyProvider provider = new((_, ct) =>
        {
            calls++;
            if (calls == 1) return Task.FromResult("""{"error":"network"}""");
            if (calls == 2) throw new IOException("offline");
            if (calls == 3)
            {
                canceled.Cancel();
                Check.True(ct.IsCancellationRequested);
            }
            return Task.FromResult(Streams);
        });

        await Check.ThrowsAsync<IOException>(() => provider.ResolveAsync(film, 1, default));
        await Check.ThrowsAsync<IOException>(() => provider.ResolveAsync(film, 1, default));
        await Check.ThrowsAsync<OperationCanceledException>(() => provider.ResolveAsync(film, 1, canceled.Token));
        Check.Count(3, await provider.ResolveAsync(film, 1, default));
        await Check.ThrowsAsync<OperationCanceledException>(() => provider.ResolveAsync(film, 1, canceled.Token));
        Check.Equal(4, calls);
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
}
