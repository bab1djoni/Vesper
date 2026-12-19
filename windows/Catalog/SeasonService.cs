using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>
/// Real season and episode lists from public zona.plus series pages.
/// Zona ids bind directly; release-feed series bind only through a unique exact title/year match.
/// </summary>
internal static class SeasonService
{
    private const int MaxSeasons = 999;
    private const int CacheLimit = 256;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private static readonly Regex FilmPathRx = new(
        @"\A/tvseries/[a-z0-9][a-z0-9-]{0,110}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);

    private sealed record CacheEntry(IReadOnlyList<int> Values, long Expires);

    internal static Task<IReadOnlyList<int>> SeasonsAsync(Film film, CancellationToken ct) =>
        LoadGuideAsync(film, null, ct);

    internal static Task<IReadOnlyList<int>> EpisodesAsync(Film film, int season, CancellationToken ct) =>
        LoadGuideAsync(film, season, ct);

    private static async Task<IReadOnlyList<int>> LoadGuideAsync(Film film, int? season, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (season is < 1 or > MaxSeasons) return Array.Empty<int>();
        try
        {
            string path = await ResolvePathAsync(film, ct).ConfigureAwait(false);
            if (path.Length == 0) return Array.Empty<int>();
            string kind = season.HasValue ? "episodes" : "seasons";
            string suffix = season.HasValue ? "/season-" + season.Value.ToString(CultureInfo.InvariantCulture) : "";
            string key = kind + ":" + path + suffix;
            if (TryCache(key, out IReadOnlyList<int> cached)) return cached;

            string html = await CatalogHttp.GetAsync(
                ZonaCatalog.Base + path + suffix, CatalogFetchKind.Detail, ct).ConfigureAwait(false);
            JsonElement result = await CatalogCore.CallAsync("zona." + kind, w =>
            {
                w.WriteString("html", html);
                w.WriteString("path", path);
                if (season.HasValue) w.WriteNumber("season", season.Value);
            }, ct).ConfigureAwait(false);
            int[] numbers = result.GetProperty(kind).EnumerateArray()
                .Select(row => season.HasValue ? row.GetProperty("number").GetInt32() : row.GetInt32()).ToArray();
            IReadOnlyList<int> values = Array.AsReadOnly(numbers);
            Remember(key, values);
            return values;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<int>();
        }
    }

    private static async Task<string> ResolvePathAsync(Film film, CancellationToken ct)
    {
        if (film is null || !film.Series || film.Anime || string.IsNullOrEmpty(film.Id)) return string.Empty;
        if (film.Id.StartsWith("zona/", StringComparison.Ordinal))
        {
            string path = "/" + film.Id.Substring("zona/".Length);
            return FilmPathRx.IsMatch(path) ? path : string.Empty;
        }
        if (!film.Id.StartsWith("num-tv-", StringComparison.Ordinal)) return string.Empty;
        if (string.IsNullOrWhiteSpace(film.Title) || film.Year < 1900 || film.Year > 2100) return string.Empty;
        string normalized = CatalogText.Normalized(film.Title);
        if (normalized.Length == 0) return string.Empty;

        (ZonaCard? card, bool ok) = await ZonaCatalog
            .ExactMatchAsync(film.Title, film.Year, series: true, unique: true, ct)
            .ConfigureAwait(false);
        return ok && card != null && FilmPathRx.IsMatch(card.Path) ? card.Path : string.Empty;
    }

    private static bool TryCache(string key, out IReadOnlyList<int> values)
    {
        values = Array.Empty<int>();
        if (!Cache.TryGetValue(key, out CacheEntry? hit)) return false;
        if (hit.Expires <= Environment.TickCount64)
        {
            Cache.TryRemove(key, out _);
            return false;
        }
        values = hit.Values;
        return true;
    }

    private static void Remember(string key, IReadOnlyList<int> values)
    {
        long now = Environment.TickCount64;
        if (Cache.Count >= CacheLimit)
        {
            foreach (KeyValuePair<string, CacheEntry> pair in Cache)
                if (pair.Value.Expires <= now) Cache.TryRemove(pair.Key, out _);
            if (Cache.Count >= CacheLimit) Cache.Clear();
        }
        Cache[key] = new CacheEntry(values, now + (long)CacheTtl.TotalMilliseconds);
    }
}
