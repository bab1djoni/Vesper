using System.Net;
using System.Net.Http;
using Vesper;

internal sealed class SourceTests(string name) : IVideoProvider
{
    public string Name => name;
    public TimeSpan Timeout => TimeSpan.FromSeconds(2);
    public int Searches { get; private set; }
    public int Extractions { get; private set; }
    public Func<VideoRequest, VideoSource[]>? Search { get; init; }
    public Func<VideoSource, StreamOption[]>? Extract { get; set; }

    public Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct)
    {
        Searches++;
        return Task.FromResult<IReadOnlyList<VideoSource>>(Search?.Invoke(request)
            ?? [new VideoSource(request, Name, "123", "Дубляж", 3500)]);
    }

    public Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        Extractions++;
        return Task.FromResult<IReadOnlyList<StreamOption>>(Extract?.Invoke(source)
            ?? [new StreamOption(Name, $"https://example.org/{source.Key}.mp4?v={Extractions}", 720, source.Voice)]);
    }

    internal static async Task RunAsync(Film film, Film series, Action<bool, string> check)
    {
        var movie = VideoRequest.From(film, 0, 0);
        var duration = new SourceTests("Film")
        {
            Search = request => [new(request, "Film", "pack", "", 208 * 60), new(request, "Film", "single", "", 106 * 60)]
        };
        var preferred = await new DirectStreams(new VideoSourceCatalog(duration))
            .ResolveAsync(movie with { Minutes = 106 }, default);
        check(preferred.Single().Source?.Key == "single" && duration.Extractions == 1,
            "select the film before probing a longer compilation of the same voice");
        var first = VideoRequest.From(series, 1, 1);
        var second = VideoRequest.From(series, 1, 2);
        var a = new SourceTests("A");
        var bad = new SourceTests("B") { Search = _ => throw new HttpRequestException() };
        var hd = new StreamOption("C", "https://example.org/a.m3u8", 1080, "Original");
        var c = new SourceTests("C") { Extract = _ => [hd, hd] };
        var catalog = new VideoSourceCatalog(a, bad, c);
        var pipeline = new DirectStreams(catalog);
        await catalog.GetVideoSourcesAsync(first, a, default);
        check(a.Searches == 1 && a.Extractions == 0 && c.Searches == 0, "catalog stores only publication records");
        var rows = await pipeline.ResolveAsync(first, default);
        check(rows.Count == 2 && rows[0].Source?.Provider == "C" && rows[1].Source?.Provider == "A"
            && rows[0].Height == 1080 && rows[1].Height == 720 && bad.Searches == 1, "provider isolation, deduplication and order");
        var again = await pipeline.ResolveAsync(first, default);
        check(a.Searches == 1 && a.Extractions == 2 && rows[1].Url != again[1].Url, "cache keys, never signed URLs");
        await pipeline.ResolveAsync(second, default);
        await pipeline.ResolveAsync(movie, default);
        check(a.Searches == 3 && rows[1].Source?.Request == first, "movie and episode cache isolation");
        check(ReferenceEquals(await pipeline.RefreshAsync(rows[1], default), rows[1]), "fresh selection keeps identity");
        var expired = rows[1] with { ResolvedAt = Environment.TickCount64 - 600000 };
        int before = c.Extractions;
        var fresh = await pipeline.RefreshAsync(expired, default);
        check(fresh.Source == expired.Source && fresh.Studio == expired.Studio && fresh.Height == 720
            && fresh.Url != expired.Url && a.Searches == 3 && before == c.Extractions, "refresh only selected provider and source");
        a.Extract = _ => [fresh with { Height = 1080 }, fresh with { Studio = "Original" }];
        await RejectAsync(() => pipeline.RefreshAsync(expired, default), "refresh rejects a different voice or height");

        a.Extract = _ => throw new HttpRequestException(null, null, HttpStatusCode.UnavailableForLegalReasons);
        try
        {
            await pipeline.RefreshAsync(expired, default);
            throw new Exception("Missing legal error on refresh");
        }
        catch (CinemaPlayback.PageUnavailableException e) when (e.Message == CinemaPlayback.LegalUnavailableMessage)
        { check(true, "refresh preserves 451 for the player and downloader"); }

        var fallback = new SourceTests("F")
        {
            Search = q => [new(second, "F", "wrong-episode", "", 0), new(q, "A", "other-provider", "", 0),
                new(q, "F", "bad", "", 0), new(q, "F", "good", "", 0)],
            Extract = s => s.Key == "bad" ? throw new HttpRequestException() : [hd]
        };
        var recovered = await new DirectStreams(new VideoSourceCatalog(fallback)).ResolveAsync(first, default);
        check(recovered.Single().Source?.Key == "good" && fallback.Extractions == 2, "validate identity and try next publication");
        var empty = new SourceTests("Empty") { Search = _ => [] };
        var unavailable = new SourceTests("Offline") { Extract = _ => throw new System.IO.IOException() };
        var noMatch = await new DirectStreams(new VideoSourceCatalog(empty)).ResolveAsync(first, default);
        check(noMatch.Count == 0, "return an empty list when no publication matches");
        await RejectAsync(() => new DirectStreams(new VideoSourceCatalog(empty, bad)).ResolveAsync(first, default),
            "report a failed search when other providers have no matches");
        await RejectAsync(() => new DirectStreams(new VideoSourceCatalog(empty, unavailable)).ResolveAsync(first, default),
            "report a failed extraction when other providers have no matches");
        var legal = new SourceTests("L") { Search = _ => throw new HttpRequestException(null, null, HttpStatusCode.UnavailableForLegalReasons) };
        try
        {
            await new DirectStreams(new VideoSourceCatalog(legal, bad)).ResolveAsync(first, default);
            throw new Exception("Missing legal error");
        }
        catch (InvalidOperationException e) when (e.Message == CinemaPlayback.LegalUnavailableMessage)
        { check(true, "preserve 451 when no source succeeds"); }
        using var cancel = new CancellationTokenSource();
        a.Extract = _ => { cancel.Cancel(); return [hd]; };
        try
        {
            await pipeline.ResolveAsync(first, cancel.Token);
            throw new Exception("Cancellation swallowed");
        }
        catch (OperationCanceledException) { check(true, "cancellation prevents late results"); }

        async Task RejectAsync(Func<Task> action, string message)
        {
            try { await action(); }
            catch (CinemaPlayback.PageUnavailableException) { check(true, message); return; }
            throw new Exception(message);
        }
    }
}
