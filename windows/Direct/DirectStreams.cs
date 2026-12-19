using System.Net;
using System.Text.Json;

namespace Vesper;

internal sealed class DirectStreams(VideoSourceCatalog catalog,
    Func<VideoRequest, CancellationToken, Task<IReadOnlyList<VideoSource>>>? mobile = null)
{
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
        var rows = results.SelectMany(r => r.Rows).OrderBy(o => o.Source?.RuntimeRank ?? 0).ThenByDescending(o => o.Height)
            .DistinctBy(o => o.Url, StringComparer.Ordinal)
            // The studio and the general RUTUBE index can return the same publication with different signed URLs.
            .DistinctBy(o => o.Source is { Provider: "Мосфильм" or "RUTUBE" } s ? ("RUTUBE", s.Key, o.Height)
                : o.Source is { Provider: "ОК" } ok ? ("ОК", ok.Key, o.Height) : ("", o.Url, o.Height))
            .ToArray();
        if (rows.Length > 0) return rows;
        if (results.Select(r => r.Error).OfType<Exception>().Any(IsLegal))
            throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage);
        var errors = results.Take(providerCount).Select(r => r.Error).OfType<Exception>().ToArray();
        if (errors.Length == providerCount && errors.Length > 0)
            throw new CinemaPlayback.PageUnavailableException(errors.Any(e => e is OperationCanceledException)
                ? CinemaPlayback.PageTimeoutMessage : CinemaPlayback.PageConnectionMessage, errors[0]);
        return [];

        async Task<(StreamOption[] Rows, Exception? Error)> ResolveMobileAsync()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var result = await mobile!(request, timeout.Token).ConfigureAwait(false);
                // A mobile hint has no voice until the publication is opened.
                var hints = result.Where(s => catalog.Providers.Any(p => p.Name == s.Provider))
                    .DistinctBy(s => (s.Provider, s.Key)).Take(6);
                var batches = await Task.WhenAll(hints.Select(s => ResolveVoiceAsync([s], timeout.Token)))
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
                var voices = sources.OrderBy(s => s.RuntimeRank).GroupBy(s => CatalogText.Normalized(s.Voice)).Take(4);
                var batches = await Task.WhenAll(voices.Select(g => ResolveVoiceAsync(g.OrderBy(s => s.RuntimeRank).Take(3), timeout.Token)))
                    .ConfigureAwait(false);
                var options = batches.SelectMany(b => b.Rows).ToArray();
                if (options.Length == 0) catalog.Forget(request, provider, sources);
                return (options, batches.Select(b => b.Error).FirstOrDefault(e => e != null));
            }
            catch (Exception ex) when (IsProviderFailure(ex) && !ct.IsCancellationRequested)
            {
                return ([], ex);
            }
        }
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
                    Environment.TickCount64 - selected.ResolvedAt < TimeSpan.FromMinutes(5).TotalMilliseconds)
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
