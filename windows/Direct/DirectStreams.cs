using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vesper;

internal sealed class DirectStreams(Func<JsonObject, CancellationToken, Func<JsonElement, Task>?, Task<JsonDocument>> exchange)
{
    private static readonly long StreamTtlMs = PlaybackCore.Call(new { op = "provider.policy" })
        .GetProperty("ttl").GetInt64() * 1000;
    internal static readonly DirectStreams Default = new((request, ct, preview) =>
        ProviderEngine.CallAsync(request, ct, PlaybackCore.ProviderExchangeSeconds, preview));

    internal DirectStreams(Func<JsonObject, CancellationToken, Task<JsonDocument>> exchange)
        : this((request, ct, _) => exchange(request, ct)) { }

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(VideoRequest request, CancellationToken ct,
        Func<IReadOnlyList<StreamOption>, Task>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var command = DirectProvider.ResolveRequest(request);
            if (preview != null) command["progressive"] = true;
            using var reply = await exchange(command, ct, preview == null ? null : snapshot =>
            {
                ct.ThrowIfCancellationRequested();
                return preview(DirectProvider.ReadResolved(request, snapshot));
            }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return DirectProvider.ReadResolved(request, reply.RootElement);
        }
        catch (Exception ex) when (IsProviderFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            if (IsLegal(ex)) throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage, ex);
            throw new CinemaPlayback.PageUnavailableException(ex is OperationCanceledException || ex.InnerException is TimeoutException
                ? CinemaPlayback.PageTimeoutMessage : CinemaPlayback.PageConnectionMessage, ex);
        }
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
                var owner = DirectProvider.All.Single(p => p.Name == source.Provider);
                limit.CancelAfter(owner.Timeout);
                using var reply = await exchange(owner.RefreshRequest(source), limit.Token, null).ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
                var fresh = owner.ReadStreams(source, reply.RootElement);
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
