using System.Net;
using System.Net.Http;
using System.Text.Json;
using Vesper;

internal static class SourceTests
{
    internal static async Task RunAsync(Film film, Film series, Action<bool, string> check)
    {
        const string url = "https://vd12.okcdn.ru/?id=123&expires=1999999999&sig=fixture";
        string Reply(int height = 720, string voice = "Дубляж", string key = "123") =>
            JsonSerializer.Serialize(new { streams = new[] {
                new { provider = "ok", key, url, voice, height, seconds = 3500,
                    publication = new { provider = "ok", key = "123", voice = "", seconds = 0, channel = "" } }
            } });
        string body = Reply();
        int calls = 0;
        var pipeline = new DirectStreams((command, _) =>
        {
            calls++;
            if ((string?)command["mode"] == "resolve")
                check((string?)command["provider"] == "desktop" && command["source"] == null, "one Rust lookup");
            else
                check((string?)command["source"]?["key"] == "123" && (string?)command["provider"] == "ok",
                    "refresh requests only the original publication");
            return Task.FromResult(JsonDocument.Parse(body));
        });
        var request = VideoRequest.From(series, 1, 2);
        var selected = (await pipeline.ResolveAsync(request, default)).Single();
        check(calls == 1 && selected.Source?.Request == request && selected.Source.DurationSeconds == 0 &&
            selected.StreamSeconds == 3500, "episode and original mobile publication survive decoding");
        check(ReferenceEquals(await pipeline.RefreshAsync(selected, default), selected) && calls == 1,
            "fresh selection keeps identity");
        var expired = selected with { ResolvedAt = Environment.TickCount64 - 600_000 };
        var fresh = await pipeline.RefreshAsync(expired, default);
        check(fresh.Source == expired.Source && fresh.Studio == expired.Studio && fresh.Height == 720,
            "refresh preserves publication, voice and resolution");
        foreach (var invalid in new[] { Reply(1080), Reply(720, "Original"), Reply(key:"456") })
        {
            body = invalid;
            await Reject(() => pipeline.RefreshAsync(expired, default), "reject another publication, voice or resolution");
        }
        body = Reply(key:"456");
        check((await pipeline.ResolveAsync(VideoRequest.From(film,0,0), default)).Count == 0, "reject mismatched source");
        body = "{\"streams\":[]}";
        check((await pipeline.ResolveAsync(request, default)).Count == 0, "return empty when no matches");
        var failed = new DirectStreams((_, _) => throw new System.IO.IOException());
        await Reject(() => failed.ResolveAsync(request, default), "propagate a provider outage");
        var legal = new DirectStreams((_, _) => throw new HttpRequestException(null, null, HttpStatusCode.UnavailableForLegalReasons));
        try
        {
            await legal.ResolveAsync(request, default);
            throw new Exception("Missing legal error");
        }
        catch (InvalidOperationException e) when (e.Message == CinemaPlayback.LegalUnavailableMessage)
        { check(true, "preserve 451 when no source succeeds"); }
        await Reject(() => legal.RefreshAsync(expired, default), "preserve 451 on refresh", CinemaPlayback.LegalUnavailableMessage);
        using var cancel = new CancellationTokenSource();
        var late = new DirectStreams((_, _) => { cancel.Cancel(); return Task.FromResult(JsonDocument.Parse(Reply())); });
        try
        {
            await late.ResolveAsync(request, cancel.Token);
            throw new Exception("Cancellation swallowed");
        }
        catch (OperationCanceledException) { check(true, "cancellation prevents late results"); }

        async Task Reject(Func<Task> action, string message, string? expected = null)
        {
            try { await action(); }
            catch (CinemaPlayback.PageUnavailableException e) when (expected == null || e.Message == expected)
            { check(true, message); return; }
            throw new Exception(message);
        }
    }
}
