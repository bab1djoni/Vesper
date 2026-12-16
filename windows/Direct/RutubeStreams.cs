using System.Text.Json;
using static Vesper.RutubeCatalog;

namespace Vesper;

internal static class RutubeStreams
{
    private const int MaxPlaylistBytes = 1024 * 1024;
    internal static string Query(Film film, int season, int episode) => film.Series
        ? $"{film.Title} {season} сезон {episode} серия"
        : film.Title;

    internal static bool Matches(RutubeMatch item, Film film, int season, int episode)
    {
        string title = CatalogText.Normalized(item.Title);
        if (title.Length == 0 || (title != CatalogText.Normalized(film.Title)
            && title != CatalogText.Normalized(film.Original))) return false;
        if (!film.Series) return item.Season == 0 && item.Year == film.Year && film.Year > 0;
        return season > 0 && episode > 0 && item.Season == season && item.Episode == episode
            && (item.Year == 0 || film.Year == 0 || item.Year >= film.Year && item.Year < film.Year + season + 2);
    }

    internal static async Task<IReadOnlyList<StreamOption>> ResolveAsync(Film film, int season, int episode, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(18));
        try
        {
            var matches = await SearchAsync(Query(film, season, episode), limit.Token).ConfigureAwait(false);
            var choices = matches.Where(m => Matches(m, film, season, episode))
                .OrderByDescending(m => m.Official).ThenByDescending(m => "rutube-" + m.Id == film.Id)
                .DistinctBy(m => m.Id).ToList();
            if (choices.Count == 0) return Array.Empty<StreamOption>();
            using var transport = new SegmentedTransport();
            var results = await Task.WhenAll(choices.GroupBy(m => CatalogText.Normalized(m.Voice)).Take(4)
                .Select(group => ResolveVoiceAsync(group.Take(3), transport, limit.Token))).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return results.SelectMany(rows => rows).OrderByDescending(o => o.Height).ToArray();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException ex) { throw new CinemaPlayback.PageUnavailableException(CinemaPlayback.PageTimeoutMessage, ex); }
        catch (IOException ex) when (ex.Message.EndsWith("HTTP 451", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(CinemaPlayback.LegalUnavailableMessage, ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException or InvalidDataException)
        {
            throw new CinemaPlayback.PageUnavailableException(CinemaPlayback.PageConnectionMessage, ex);
        }
    }

    private static async Task<List<StreamOption>> ResolveVoiceAsync(IEnumerable<RutubeMatch> choices,
        SegmentedTransport transport, CancellationToken ct)
    {
        foreach (var item in choices)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var response = await transport.GetTextAsync(new Uri($"https://rutube.ru/api/play/options/{item.Id}/"),
                    MaxPlaylistBytes, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(response.Text);
                if (!TryGetMaster(doc.RootElement, item, out var url)) continue;
                var playlist = await transport.GetTextAsync(url, MaxPlaylistBytes, ct).ConfigureAwait(false);
                if (!Trusted(playlist.FinalUri)) continue;
                var master = SegmentedHlsParser.Parse(playlist.Text, playlist.FinalUri).Master;
                if (master is null) continue;
                var variants = master.CompatibleMuxed().Where(v => Trusted(v.Url) && v.Height is > 0 and <= 4320)
                    .GroupBy(v => v.Height).Take(8);
                var rows = await Task.WhenAll(variants.Select(v => CheckVariantAsync(item, v, transport, ct))).ConfigureAwait(false);
                if (rows.Any(o => o != null)) return rows.OfType<StreamOption>().ToList();
            }
            catch (Exception ex) when (CanSkip(ex)) { }
        }
        return new List<StreamOption>();
    }

    internal static bool TryGetMaster(JsonElement root, RutubeMatch item, out Uri url)
    {
        url = null!;
        if (Text(root, "video_id") != item.Id || !Flag(root, "has_video") || !Flag(root, "is_licensed")
            || Flag(root, "is_hidden") || Flag(root, "is_adult") || Flag(root, "is_paid")
            || !root.TryGetProperty("acl_access", out var access) || !Flag(access, "allowed")
            || root.TryGetProperty("drm_token", out var drm) && drm.ValueKind != JsonValueKind.Null && drm.ToString().Length != 0
            || root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array && limits.GetArrayLength() > 0
            || !root.TryGetProperty("video_balancer", out var balancer)
            || !Uri.TryCreate(Text(balancer, "m3u8"), UriKind.Absolute, out var master) || !Trusted(master)) return false;
        url = master;
        return true;
    }

    private static async Task<StreamOption?> CheckVariantAsync(RutubeMatch item, IEnumerable<SegmentedHlsVariant> variants,
        SegmentedTransport transport, CancellationToken ct)
    {
        foreach (var variant in variants.Take(2))
        {
            try
            {
                var response = await transport.GetTextAsync(variant.Url, MaxPlaylistBytes, ct).ConfigureAwait(false);
                if (!Trusted(response.FinalUri)) continue;
                var media = SegmentedHlsParser.Parse(response.Text, response.FinalUri).Media;
                if (media == null || Math.Abs(media.Duration - item.Seconds) > Math.Max(30, item.Seconds * 0.03)
                    || media.Segments.Any(s => !Trusted(s.Url)) || media.MapUri != null && !Trusted(media.MapUri)) continue;
                string label = item.Channel.Length > 0 ? "RUTUBE · " + item.Channel : "RUTUBE";
                return new StreamOption(label, response.FinalUri.AbsoluteUri, variant.Height, item.Voice);
            }
            catch (Exception ex) when (CanSkip(ex)) { }
        }
        return null;
    }

    private static bool CanSkip(Exception ex) => ex is HttpRequestException or JsonException or InvalidDataException
        || ex is IOException && !ex.Message.EndsWith("HTTP 451", StringComparison.Ordinal);

    private static bool Trusted(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0 && (uri.IdnHost is "rutube.ru" or "rtbcdn.ru"
            || uri.IdnHost.EndsWith(".rutube.ru", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".rtbcdn.ru", StringComparison.OrdinalIgnoreCase));
}
