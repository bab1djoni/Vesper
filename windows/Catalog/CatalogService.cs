using System.Text.Json;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;

namespace Vesper;

internal sealed record CatalogPage(IReadOnlyList<Film> Items, bool HasMore);

/// <summary>
/// Russian-language catalog for Vesper: fresh releases (ReleaseFeed) with CinemaWeb artwork,
/// anime from AniLiberty with verified Russian voiceover, and Shikimori/Anime365 checks.
/// Public entry point: <see cref="LoadAsync"/>; paged entry point: <see cref="LoadPageAsync"/>.
/// </summary>
public static class CatalogService
{
    private static readonly TimeSpan SectionTtl = CatalogHttp.Duration("page");
    private static readonly TimeSpan SearchTtl = CatalogHttp.Duration("search");
    private static readonly TimeSpan StaleResultAge = CatalogHttp.Duration("stalePage");

    private static readonly string[] KnownSections =
    {
        "home", "movies", "series", "anime", "anime-movies", "anime-series", "search"
    };
    private static readonly ConcurrentDictionary<string, MemoryResult> Memory = new(StringComparer.Ordinal);

    private sealed record MemoryResult(CatalogPage Page, long Expires, long Saved);

    private sealed record PageCore(List<Film> Items, bool HasMore, bool AllOk, bool Cacheable = true);

    /// <summary>
    /// Loads a catalog section. Sections: home, movies, series, anime, anime-movies, anime-series, search.
    /// Never throws on network failures: returns cached (including stale offline) or partial data.
    /// Propagates <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.
    /// </summary>
    public static async Task<IReadOnlyList<Film>> LoadAsync(string section, string query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string name = NormalizeSection(section);
        if (Array.IndexOf(KnownSections, name) < 0) return Array.Empty<Film>();
        string rawQuery = NormalizeQuery(query);
        try
        {
            CatalogPage page = await LoadPageAsync(name, rawQuery, 1, new CatalogFilter(), ct).ConfigureAwait(false);
            return page.Items;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            string scope = ScopeKey(CatalogText.Fold(rawQuery), 1, new CatalogFilter());
            if (CatalogCache.TryLoad(name, scope, StaleResultAge, out IReadOnlyList<Film> old, out _) && old.Count > 0)
                return old;
            return Array.Empty<Film>();
        }
    }

    /// <summary>
    /// Loads one provider page (page starts at 1). Returns only real provider pages, never a slice
    /// of the first page. A source failure is never reported as the end of the catalog: partial
    /// pages keep HasMore=true and a total failure throws IOException unless a stale cache exists.
    /// </summary>
    internal static async Task<CatalogPage> LoadPageAsync(
        string section, string query, int page, CatalogFilter filter, CancellationToken ct,
        IProgress<IReadOnlyList<Film>>? preview = null)
    {
        ct.ThrowIfCancellationRequested();
        string name = NormalizeSection(section);
        if (Array.IndexOf(KnownSections, name) < 0)
            return new CatalogPage(Array.Empty<Film>(), false);
        string rawQuery = NormalizeQuery(query);
        if (name == "search" && rawQuery.Length == 0)
            return new CatalogPage(Array.Empty<Film>(), false);
        filter = (filter ?? new CatalogFilter()) with { Sort = 0, Fresh = false };
        page = Math.Max(1, page);
        string queryKey = CatalogText.Fold(rawQuery);
        string scope = ScopeKey(queryKey, page, filter);
        string memoryKey = name + "|" + scope;
        TimeSpan ttl = name == "search" ? SearchTtl : SectionTtl;

        long now = Environment.TickCount64;
        MemoryResult? stale = null;
        if (Memory.TryGetValue(memoryKey, out MemoryResult? hit))
        {
            if (!CatalogHttp.Refresh && hit.Expires > now) return hit.Page;
            stale = hit;
            Memory.TryRemove(memoryKey, out _);
        }
        if (!CatalogHttp.Refresh && CatalogCache.TryLoad(name, scope, ttl, out IReadOnlyList<Film> fresh, out bool freshHasMore, out long saved))
        {
            CatalogPage cached = new(fresh, freshHasMore);
            RememberMemory(memoryKey, cached, ttl, saved);
            return cached;
        }

        PageCore? core = null;
        try
        {
            core = await LoadCorePageAsync(name, rawQuery, page, filter, ct, preview).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            core = null;
        }
        ct.ThrowIfCancellationRequested();

        if (core != null && core.AllOk)
        {
            IReadOnlyList<Film> items = core.Items.AsReadOnly();
            CatalogPage result = new(items, core.HasMore);
            if (core.Cacheable)
            {
                RememberMemory(memoryKey, result, ttl, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (items.Count > 0) CatalogCache.Save(name, scope, core.Items, core.HasMore);
            }
            return result;
        }
        if (core != null && core.Items.Count > 0)
        {
            // Partial result from a live source: retryable and never mistaken for the end.
            return new CatalogPage(core.Items.AsReadOnly(), true);
        }

        if (stale != null && stale.Page.Items.Count > 0 && IsFresh(stale.Saved, StaleResultAge))
            return stale.Page;
        if (CatalogCache.TryLoad(name, scope, StaleResultAge, out IReadOnlyList<Film> old, out bool oldHasMore) &&
            old.Count > 0)
            return new CatalogPage(old, oldHasMore);
        throw new IOException("Каталог недоступен");
    }

    internal static void ClearMemory()
    {
        Memory.Clear();
    }

    private static string NormalizeSection(string? section)
    {
        return (section ?? string.Empty).Trim().ToLowerInvariant();
    }

    private static string NormalizeQuery(string? query)
    {
        string raw = CatalogText.Clean(query);
        if (raw.Length > 120) raw = raw.Substring(0, 120).Trim();
        return raw;
    }

    private static string ScopeKey(string queryKey, int page, CatalogFilter filter)
    {
        StringBuilder builder = new();
        builder.Append("q=").Append(Uri.EscapeDataString(queryKey));
        builder.Append("|p=").Append(page.ToString(CultureInfo.InvariantCulture));
        builder.Append("|f=");
        builder.Append("s").Append(filter.Start.ToString(CultureInfo.InvariantCulture));
        builder.Append(",e").Append(filter.End.ToString(CultureInfo.InvariantCulture));
        builder.Append(",r").Append(filter.Rating.ToString(CultureInfo.InvariantCulture));
        builder.Append(",o").Append(filter.Sort.ToString(CultureInfo.InvariantCulture));
        builder.Append(",w").Append(filter.Fresh ? "1" : "0");
        builder.Append(",i").Append(ArrayKey(filter.Include));
        builder.Append(",x").Append(ArrayKey(filter.Exclude));
        builder.Append(",y").Append(ArrayKey(filter.Yes));
        builder.Append(",n").Append(ArrayKey(filter.No));
        return builder.ToString();
    }

    private static string ArrayKey(string[]? values)
    {
        if (values == null || values.Length == 0) return string.Empty;
        string[] canonical = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(CatalogText.Clean)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
        if (canonical.Length == 0) return string.Empty;
        return string.Join(",", canonical.Select(Uri.EscapeDataString));
    }

    private static bool IsFresh(long savedMs, TimeSpan maxAge)
    {
        long age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - savedMs;
        return age >= -60_000 && age <= (long)maxAge.TotalMilliseconds;
    }

    private static void RememberMemory(string key, CatalogPage page, TimeSpan ttl, long saved)
    {
        long now = Environment.TickCount64;
        if (Memory.Count > 128)
        {
            foreach (KeyValuePair<string, MemoryResult> pair in Memory)
                if (pair.Value.Expires <= now) Memory.TryRemove(pair.Key, out _);
            if (Memory.Count > 128) Memory.Clear();
        }
        long age = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - saved);
        Memory[key] = new MemoryResult(page, now + (long)ttl.TotalMilliseconds - age, saved);
    }

    private static async Task<PageCore> LoadCorePageAsync(
        string section, string query, int page, CatalogFilter filter, CancellationToken caller, IProgress<IReadOnlyList<Film>>? preview)
    {
        using var session = CatalogCore.BeginPage();
        var result = await DesktopEngine.RunAsync(new
        {
            op = "catalog", transport = "client", section, query, page, filter, latest = DateTime.Now.Year + 2
        }, caller, preview).ConfigureAwait(false);
        return new PageCore(result.GetProperty("items").Deserialize<List<Film>>(DesktopEngine.Options)!,
            result.GetProperty("hasMore").GetBoolean(), result.GetProperty("allOk").GetBoolean(),
            !CatalogCore.UsedStale && result.GetProperty("cacheable").GetBoolean());
    }
}
