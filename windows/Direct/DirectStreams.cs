using System.Net;
using System.Text.Json;

namespace Vesper;

internal sealed class DirectStreams(VideoSourceCatalog catalog,
    Func<VideoRequest, CancellationToken, Task<IReadOnlyList<VideoSource>>>? mobile = null)
{
    private static readonly long StreamTtlMs = PlaybackCore.Call(new { op = "provider.policy" })
        .GetProperty("ttl").GetInt64() * 1000;
    internal static readonly DirectStreams Default = new(new VideoSourceCatalog(
        DirectProvider.Rutube, DirectProvider.Ok, DirectProvider.Mosfilm, DirectProvider.Archive, DirectProvider.Commons),
        DirectProvider.FindMobileAsync);

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(VideoRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var jobs = catalog.Providers.Where(p => p.Supports(request)).Select(ResolveProviderAsync).ToList();
        int providerCount = jobs.Count;
        if (mobile != null) jobs.Add(ResolveMobileAsync());
        var results = await Task.WhenAll(jobs).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var rows = results.SelectMany(r => r.Rows).ToArray();
        if (rows.Length > 0)
        {
            // Keep signed URLs out of the decision ABI.
            var links = new Dictionary<string, int>(StringComparer.Ordinal);
            var order = PlaybackCore.Call(new
            {
                op = "provider.order", minutes = request.Series ? 0 : request.Minutes,
                rows = rows.Select(o =>
                {
                    if (!links.TryGetValue(o.Url, out int link)) links[o.Url] = link = links.Count;
                    return new { o.Source!.Provider, o.Source.Key, o.Height, link,
                        seconds = o.StreamSeconds > 0 ? o.StreamSeconds : o.Source.DurationSeconds };
                })
            });
            return CatalogCore.Select(order, rows);
        }
        if (results.Select(r => r.Error).OfType<Exception>().Any(IsLegal))
            throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage);
        var errors = results.Take(providerCount).Select(r => r.Error).OfType<Exception>().ToArray();
        if (errors.Length > 0)
            throw new CinemaPlayback.PageUnavailableException(errors.Any(e => e is OperationCanceledException)
                ? CinemaPlayback.PageTimeoutMessage : CinemaPlayback.PageConnectionMessage, errors[0]);
        return [];

        async Task<(StreamOption[] Rows, Exception? Error)> ResolveMobileAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DirectProvider.PolicyTimeout("mobile"));
            try
            {
                var result = await mobile!(request, timeout.Token).ConfigureAwait(false);
                var hints = result.Where(s => catalog.Providers.Any(p => p.Name == s.Provider)).ToArray();
                var batches = await Task.WhenAll(Plan(hints, true).Select(g => ResolveVoiceAsync(g, timeout.Token)))
                    .ConfigureAwait(false);
                return (batches.SelectMany(b => b.Rows).ToArray(),
                    batches.Select(b => b.Error).OfType<Exception>().FirstOrDefault(IsLegal));
            }
            catch (Exception ex) when (IsProviderFailure(ex) && !ct.IsCancellationRequested)
            {
                return ([], ex);
            }
        }

        async Task<(StreamOption[] Rows, Exception? Error)> ResolveProviderAsync(IVideoProvider provider)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(provider.Timeout);
            try
            {
                var sources = await catalog.GetVideoSourcesAsync(request, provider, timeout.Token).ConfigureAwait(false);
                var batches = await Task.WhenAll(Plan(sources, false).Select(g => ResolveVoiceAsync(g, timeout.Token)))
                    .ConfigureAwait(false);
                var options = batches.SelectMany(b => b.Rows).ToArray();
                if (options.Length == 0) catalog.Forget(request, provider, sources);
                var errors = batches.Select(b => b.Error).OfType<Exception>().ToArray();
                return (options, errors.FirstOrDefault(IsLegal) ?? errors.FirstOrDefault());
            }
            catch (Exception ex) when (IsProviderFailure(ex) && !ct.IsCancellationRequested)
            {
                return ([], ex);
            }
        }
    }

    private static IEnumerable<IEnumerable<VideoSource>> Plan(VideoSource[] sources, bool mobile)
    {
        if (sources.Length == 0) yield break;
        var request = sources[0].Request;
        var result = PlaybackCore.Call(new
        {
            op = "provider.plan", mobile, minutes = request.Series ? 0 : request.Minutes,
            rows = sources.Select(s => new { s.Provider, s.Key, s.Voice, seconds = s.DurationSeconds })
        });
        foreach (var group in result.GetProperty("groups").EnumerateArray())
            yield return group.EnumerateArray().Select(i => sources[i.GetInt32()]);
    }

    private async Task<(StreamOption[] Rows, Exception? Error)> ResolveVoiceAsync(
        IEnumerable<VideoSource> sources, CancellationToken ct)
    {
        Exception? error = null;
        foreach (var source in sources)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var rows = await ExtractAsync(source, ct).ConfigureAwait(false);
                if (rows.Length > 0) return (rows, null);
            }
            catch (Exception ex) when (IsProviderFailure(ex))
            {
                error = ex;
                if (IsLegal(ex) || ct.IsCancellationRequested) break;
            }
        }
        return ([], error);
    }

    private async Task<StreamOption[]> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        var rows = await catalog.ProviderFor(source).ExtractAsync(source, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        long now = Environment.TickCount64;
        return rows.Where(o => o.Height is > 0 and <= 4320 && !string.IsNullOrWhiteSpace(o.Url)
                && Uri.TryCreate(o.Url, UriKind.Absolute, out var u) && u.Scheme == "https"
                && u.IsDefaultPort && u.UserInfo.Length == 0 && u.Fragment.Length == 0)
            .Select(o => o with { Source = source, ResolvedAt = now }).ToArray();
    }

    // Refresh only the exact selected publication, voice and resolution. A failed
    // refresh must never silently pick another episode or another translation.
    internal async Task<StreamOption> RefreshAsync(StreamOption selected, CancellationToken ct,
        string userAgent = DownloadHttp.UserAgent)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (selected.AniDubMaster != null)
            {
                var ready = await AnimeService.PrepareAniDubAsync(selected, userAgent, ct).ConfigureAwait(false);
                if (ready != null) return ready;
            }
            else
            {
                if (selected.Source is not { } source ||
                    Environment.TickCount64 - selected.ResolvedAt < StreamTtlMs)
                    return selected;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(catalog.ProviderFor(source).Timeout);
                var fresh = await ExtractAsync(source, limit.Token).ConfigureAwait(false);
                var match = fresh.FirstOrDefault(o => o.Height == selected.Height
                    && string.Equals(o.Studio, selected.Studio, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
            }
        }
        catch (Exception ex) when (IsProviderFailure(ex) && !ct.IsCancellationRequested)
        {
            if (IsLegal(ex)) throw new CinemaPlayback.PageUnavailableException(CinemaPlayback.LegalUnavailableMessage, ex);
        }
        ct.ThrowIfCancellationRequested();
        throw new CinemaPlayback.PageUnavailableException(selected.AniDubMaster != null
            ? "AniDUB не отвечает. Повторите попытку или выберите другой источник."
            : "Выбранный вариант недоступен. Обновите список качества и озвучки.");
    }

    private static bool IsProviderFailure(Exception e) => e is OperationCanceledException or HttpRequestException
        or IOException or InvalidDataException or JsonException or InvalidOperationException;

    private static bool IsLegal(Exception e) => e is HttpRequestException { StatusCode: HttpStatusCode.UnavailableForLegalReasons }
        || e is SegmentedHttpException { Status: 451 } || e.Message == CinemaPlayback.LegalUnavailableMessage;
}
