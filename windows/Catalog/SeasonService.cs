using System.Collections.Concurrent;
using System.Text.Json;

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
            if (film == null || !film.Series || film.Anime) return Array.Empty<int>();
            string kind = season.HasValue ? "episodes" : "seasons";
            string key = JsonSerializer.Serialize(new { film.Id, film.Title, film.Year, season });
            if (TryCache(key, out IReadOnlyList<int> cached)) return cached;
            using var session = CatalogCore.BeginPage();
            JsonElement result = await DesktopEngine.RunAsync(new { op = "guide", transport = "client", film, season }, ct)
                .ConfigureAwait(false);
            int[] numbers = result.GetProperty(kind).EnumerateArray()
                .Select(row => season.HasValue ? row.GetProperty("number").GetInt32() : row.GetInt32()).ToArray();
            IReadOnlyList<int> values = Array.AsReadOnly(numbers);
            if (!CatalogCore.UsedStale) Remember(key, values);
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
