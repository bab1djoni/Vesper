using System.Text.Json;
using static Vesper.VideoMetadata;

namespace Vesper;

internal sealed class RutubeStreams : IVideoProvider
{
    private const int MaxPlaylistBytes = 1024 * 1024;
    public string Name => "RUTUBE";
    public TimeSpan Timeout => TimeSpan.FromSeconds(18);

    internal static bool Matches(RutubeMatch item, VideoRequest film)
    {
        int season = film.Season, episode = film.Episode;
        string title = CatalogText.Normalized(item.Title);
        if (title.Length == 0 || (title != CatalogText.Normalized(film.Title)
            && title != CatalogText.Normalized(film.Original))) return false;
        if (!film.Series) return item.Season == 0 && item.Year == film.Year && film.Year > 0;
        return season > 0 && episode > 0 && item.Season == season && item.Episode == episode
            && (item.Year == 0 || film.Year == 0 || item.Year >= film.Year && item.Year < film.Year + season + 2);
    }

    public async Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct)
    {
        string query = request.Series ? $"{request.Title} {request.Season} сезон {request.Episode} серия" : request.Title;
        var matches = await RutubeCatalog.SearchAsync(query, ct).ConfigureAwait(false);
        return matches.Where(m => Matches(m, request))
            .OrderByDescending(m => m.Official).ThenByDescending(m => "rutube-" + m.Id == request.FilmId)
            .Select(m => new VideoSource(request, Name, m.Id, m.Voice, m.Seconds, m.Channel)).ToArray();
    }

    public async Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        if (source.Key.Length != 32 || !source.Key.All(char.IsAsciiHexDigit)) return [];
        using var transport = new SegmentedTransport();
        var response = await transport.GetTextAsync(new Uri($"https://rutube.ru/api/play/options/{source.Key}/"),
            MaxPlaylistBytes, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(response.Text);
        if (!TryGetMaster(doc.RootElement, source.Key, out var url)) return [];
        // A mobile catalog link has no search result to validate. Check the actual player metadata.
        if (source.DurationSeconds == 0)
        {
            var root = doc.RootElement;
            int seconds = CatalogText.Int(root, "duration") / 1000;
            var match = RutubeCatalog.MatchTitle(source.Key, CatalogText.Clean(Text(root, "title")), seconds,
                source.Request.Series ? "Сериал" : "Фильм", Flag(root, "is_official"));
            if (match == null || !Matches(match, source.Request)) return [];
            source = source with { DurationSeconds = seconds, Voice = match.Voice };
        }
        var playlist = await transport.GetTextAsync(url, MaxPlaylistBytes, ct).ConfigureAwait(false);
        if (!Trusted(playlist.FinalUri)) return [];
        var master = SegmentedHlsParser.Parse(playlist.Text, playlist.FinalUri).Master;
        if (master is null) return [];
        var variants = master.CompatibleMuxed().Where(v => Trusted(v.Url) && v.Height is > 0 and <= 4320)
            .GroupBy(v => v.Height).Take(8);
        var rows = await Task.WhenAll(variants.Select(v => CheckVariantAsync(source, v, transport, ct))).ConfigureAwait(false);
        return rows.OfType<StreamOption>().ToArray();
    }

    internal static bool TryGetMaster(JsonElement root, string videoId, out Uri url)
    {
        url = null!;
        if (Text(root, "video_id") != videoId || !Flag(root, "has_video") || !Flag(root, "is_licensed")
            || Flag(root, "is_hidden") || Flag(root, "is_adult") || Flag(root, "is_paid")
            || !root.TryGetProperty("acl_access", out var access) || !Flag(access, "allowed")
            || root.TryGetProperty("drm_token", out var drm) && drm.ValueKind != JsonValueKind.Null && drm.ToString().Length != 0
            || root.TryGetProperty("limits", out var limits) && limits.ValueKind == JsonValueKind.Array && limits.GetArrayLength() > 0
            || !root.TryGetProperty("video_balancer", out var balancer)
            || !Uri.TryCreate(Text(balancer, "m3u8"), UriKind.Absolute, out var master) || !Trusted(master)) return false;
        url = master;
        return true;
    }

    private static async Task<StreamOption?> CheckVariantAsync(VideoSource item, IEnumerable<SegmentedHlsVariant> variants,
        SegmentedTransport transport, CancellationToken ct)
    {
        foreach (var variant in variants.Take(2))
        {
            try
            {
                var response = await transport.GetTextAsync(variant.Url, MaxPlaylistBytes, ct).ConfigureAwait(false);
                if (!Trusted(response.FinalUri)) continue;
                var media = SegmentedHlsParser.Parse(response.Text, response.FinalUri).Media;
                if (media == null || Math.Abs(media.Duration - item.DurationSeconds) > Math.Max(30, item.DurationSeconds * 0.03)
                    || media.Segments.Any(s => !Trusted(s.Url)) || media.MapUri != null && !Trusted(media.MapUri)) continue;
                string label = item.Channel.Length > 0 ? "RUTUBE · " + item.Channel : "RUTUBE";
                return new StreamOption(label, response.FinalUri.AbsoluteUri, variant.Height, item.Voice);
            }
            catch (Exception ex) when (CanSkip(ex)) { }
        }
        return null;
    }

    private static bool CanSkip(Exception ex) => ex is HttpRequestException or JsonException or InvalidDataException
        || ex is IOException and not SegmentedHttpException { Status: 451 };

    private static bool Trusted(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0
        && uri.Fragment.Length == 0 && (uri.IdnHost is "rutube.ru" or "rtbcdn.ru"
            || uri.IdnHost.EndsWith(".rutube.ru", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".rtbcdn.ru", StringComparison.OrdinalIgnoreCase));
}
