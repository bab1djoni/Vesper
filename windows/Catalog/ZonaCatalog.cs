using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Vesper;

internal sealed record ZonaCard(string Path, string Title, int Year, bool Series, string Poster, double Rating);

internal sealed record ZonaDetail(
    string Title,
    string Original,
    string Poster,
    string Backdrop,
    string Overview,
    double Rating,
    int Episodes)
{
    public int Minutes { get; init; }
    public string[] Genres { get; init; } = Array.Empty<string>();
    public string[] Countries { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Russian catalog and artwork from CinemaWeb (zona.plus): posters, wide 16:9 frames,
/// descriptions, original titles, genres and countries. Only public HTML pages are read.
/// </summary>
internal static class ZonaCatalog
{
    internal const string Base = "https://w140.zona.plus";

    private static readonly ConcurrentDictionary<string, ArtEntry> ArtCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> GenreSlugs = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> CountrySlugs = new(StringComparer.Ordinal);

    private sealed record ArtEntry(ZonaDetail? Value, long Expires);

    internal static string SectionUrl(bool series) => Base + (series ? "/tvseries" : "/movies");

    internal static string SectionUrl(bool series, int page, string? filterPath)
    {
        string url = SectionUrl(series) + (filterPath ?? string.Empty);
        return page > 1 ? url + "?page=" + page.ToString(CultureInfo.InvariantCulture) : url;
    }

    internal static string SearchUrl(string text)
    {
        return Base + "/search/" + Uri.EscapeDataString(CatalogText.Clean(text));
    }

    private static void RememberFilters(JsonElement page)
    {
        foreach (JsonProperty genre in page.GetProperty("genres").EnumerateObject())
            GenreSlugs[CatalogText.Fold(genre.Name)] = genre.Value.GetString()!;
        foreach (JsonProperty country in page.GetProperty("countries").EnumerateObject())
            CountrySlugs[CatalogText.Fold(country.Name)] = country.Value.GetString()!;
    }

    internal static void CaptureFilters(string html) =>
        RememberFilters(CatalogCore.Call("zona.list", w => w.WriteString("html", html)));

    internal static async Task EnsureFiltersAsync(bool series, CancellationToken ct)
    {
        if (GenreSlugs.Count > 0 && CountrySlugs.Count > 0) return;
        string[] urls = series
            ? new[] { SectionUrl(false), SectionUrl(true) }
            : new[] { SectionUrl(false) };
        foreach (string url in urls)
        {
            try
            {
                string html = await CatalogHttp.GetAsync(url, CatalogFetchKind.Listing, ct).ConfigureAwait(false);
                JsonElement listing = await CatalogCore.CallAsync(
                    "zona.list", w => w.WriteString("html", html), ct).ConfigureAwait(false);
                RememberFilters(listing);
                if (GenreSlugs.Count > 0 || CountrySlugs.Count > 0) return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }
    }

    internal static string FilterPath(CatalogFilter? filter)
    {
        if (filter == null) return string.Empty;
        List<string> rules = new(4);
        string[] include = DistinctNormalized(filter.Include, false);
        if (include.Length == 1 && TrySlug(GenreSlugs, include[0], false, out string genre)) rules.Add(genre);
        if (filter.Start > 0 && filter.Start == filter.End && filter.Start is >= 1900 and <= 2100)
            rules.Add("year-" + filter.Start.ToString(CultureInfo.InvariantCulture));
        string[] countries = DistinctNormalized(filter.Yes, true);
        if (countries.Length == 1 && TrySlug(CountrySlugs, countries[0], true, out string country)) rules.Add(country);
        if (filter.Rating > 0)
            rules.Add("rating-" + Math.Clamp(filter.Rating, 1, 9).ToString(CultureInfo.InvariantCulture));
        return rules.Count == 0 ? string.Empty : "/filter/" + string.Join("/", rules);
    }

    private static string[] DistinctNormalized(string[]? values, bool country)
    {
        if (values == null || values.Length == 0) return Array.Empty<string>();
        List<string> result = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string value in values)
        {
            string normalized = CatalogFilterNames.Normalize(value, country);
            if (normalized.Length == 0 || !seen.Add(normalized)) continue;
            result.Add(normalized);
        }
        return result.Count == 0 ? Array.Empty<string>() : result.ToArray();
    }

    private static bool TrySlug(ConcurrentDictionary<string, string> map, string name, bool country, out string slug)
    {
        slug = string.Empty;
        if (string.IsNullOrWhiteSpace(name) || map.IsEmpty) return false;
        string clean = CatalogText.Clean(name);
        string normalized = CatalogFilterNames.Normalize(name, country);
        string label = CatalogFilterNames.Label(name, country);
        foreach (string candidate in new[] { clean, normalized, label, CapFirst(clean) })
        {
            if (candidate.Length == 0) continue;
            if (map.TryGetValue(CatalogText.Fold(candidate), out string? found))
            {
                slug = found;
                return true;
            }
        }
        return false;
    }

    private static string CapFirst(string value)
    {
        if (value.Length == 0) return value;
        return char.ToUpperInvariant(value[0]) + value.Substring(1);
    }

    private static List<ZonaCard> ReadList(JsonElement page)
    {
        RememberFilters(page);
        return page.GetProperty("cards").EnumerateArray().Select(row => new ZonaCard(
            row.GetProperty("path").GetString()!, row.GetProperty("title").GetString()!,
            row.GetProperty("year").GetInt32(), row.GetProperty("series").GetBoolean(),
            row.GetProperty("poster").GetString()!, row.GetProperty("rating").GetDouble())).ToList();
    }

    internal static List<ZonaCard> ParseList(string html) =>
        ReadList(CatalogCore.Call("zona.list", w => w.WriteString("html", html)));

    private static async Task<(List<ZonaCard> Cards, bool Ok, bool HasMore)> LoadPageAsync(
        string url, int page, int year, CancellationToken ct,
        (string Title, bool Series, bool Unique)? exact = null)
    {
        try
        {
            string html = await CatalogHttp.GetAsync(url, CatalogFetchKind.Listing, ct).ConfigureAwait(false);
            JsonElement result = await CatalogCore.CallAsync("zona.list", w =>
            {
                w.WriteString("html", html);
                w.WriteNumber("page", page);
                w.WriteNumber("year", year);
                if (exact is { } match)
                {
                    w.WriteString("exactTitle", match.Title);
                    w.WriteBoolean("series", match.Series);
                    w.WriteBoolean("unique", match.Unique);
                }
            }, ct).ConfigureAwait(false);
            return (ReadList(result), true, result.GetProperty("hasMore").GetBoolean());
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<ZonaCard>(), false, false);
        }
    }

    internal static async Task<(List<ZonaCard> Cards, bool Ok)> GetListAsync(bool series, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await GetListPageAsync(series, 1, string.Empty, ct).ConfigureAwait(false);
        return (cards, ok);
    }

    internal static Task<(List<ZonaCard> Cards, bool Ok, bool HasMore)> GetListPageAsync(
        bool series, int page, string? filterPath, CancellationToken ct)
    {
        page = Math.Max(1, page);
        return LoadPageAsync(SectionUrl(series, page, filterPath), page, 0, ct);
    }

    internal static async Task<(List<ZonaCard> Cards, bool Ok)> SearchAsync(string text, int year, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        return (cards, ok);
    }

    internal static async Task<(ZonaCard? Card, bool Ok)> ExactMatchAsync(
        string title, int year, bool series, bool unique, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await LoadPageAsync(
            SearchUrl(title), 1, year, ct, (title, series, unique)).ConfigureAwait(false);
        return (cards.FirstOrDefault(), ok);
    }

    internal static async Task<(List<ZonaCard> Cards, bool Ok, bool HasMore)> SearchPageAsync(
        string text, int year, int page, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return (new List<ZonaCard>(), false, false);
        page = Math.Max(1, page);
        string url = SearchUrl(text) + (page > 1 ? "?page=" + page.ToString(CultureInfo.InvariantCulture) : string.Empty);
        return await LoadPageAsync(url, page, year, ct).ConfigureAwait(false);
    }

    private static void WriteDetail(Utf8JsonWriter w, string html, ZonaCard card)
    {
        w.WriteString("html", html);
        w.WriteString("path", card.Path);
        w.WriteString("title", card.Title);
        w.WriteString("poster", card.Poster);
        w.WriteBoolean("series", card.Series);
        w.WriteNumber("rating", card.Rating);
    }

    private static ZonaDetail ReadDetail(JsonElement row)
    {
        string Text(string name) => row.GetProperty(name).GetString()!;
        string[] Labels(string name) => row.GetProperty(name).EnumerateArray().Select(item => item.GetString()!).ToArray();
        return new ZonaDetail(Text("title"), Text("original"), Text("poster"), Text("backdrop"), Text("overview"),
            row.GetProperty("rating").GetDouble(), row.GetProperty("episodes").GetInt32())
        {
            Minutes = row.GetProperty("minutes").GetInt32(),
            Genres = Labels("genres"),
            Countries = Labels("countries")
        };
    }

    internal static ZonaDetail ParseDetail(string html, ZonaCard card) =>
        ReadDetail(CatalogCore.Call("zona.detail", w => WriteDetail(w, html, card)));

    private static Film ToFilm(ZonaCard card, ZonaDetail detail)
    {
        return new Film(
            "zona" + card.Path,
            detail.Title,
            detail.Original,
            card.Year,
            card.Series,
            false,
            detail.Poster,
            detail.Backdrop,
            detail.Overview,
            detail.Rating,
            card.Series ? detail.Episodes : 0,
            1,
            0,
            0)
        {
            Minutes = detail.Minutes,
            Genres = detail.Genres,
            Countries = detail.Countries
        };
    }

    private static async Task<(ZonaDetail Detail, bool Ok)> TryDetailAsync(ZonaCard card, CancellationToken ct)
    {
        try
        {
            string html = await CatalogHttp.GetAsync(Base + card.Path, CatalogFetchKind.Detail, ct).ConfigureAwait(false);
            JsonElement row = await CatalogCore.CallAsync(
                "zona.detail", w => WriteDetail(w, html, card), ct).ConfigureAwait(false);
            ZonaDetail detail = ReadDetail(row);
            if (detail.Backdrop.Length > 0 && !await CatalogHttp.ImageOkAsync(detail.Backdrop, ct).ConfigureAwait(false))
                detail = detail with { Backdrop = string.Empty };
            return (detail, true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (new ZonaDetail(card.Title, string.Empty, card.Poster, string.Empty, string.Empty, card.Rating, 0), false);
        }
    }

    internal static async Task<(Film Film, bool Ok)> TryGetFilmAsync(ZonaCard card, CancellationToken ct)
    {
        (ZonaDetail detail, bool ok) = await TryDetailAsync(card, ct).ConfigureAwait(false);
        return (ToFilm(card, detail), ok);
    }

    internal static async Task<Film> GetFilmAsync(ZonaCard card, CancellationToken ct)
    {
        (ZonaDetail detail, _) = await TryDetailAsync(card, ct).ConfigureAwait(false);
        return ToFilm(card, detail);
    }

    /// <summary>Fetches detail pages in parallel, preserving input order. Failed details fall back to listing data.</summary>
    internal static async Task<List<Film>> DetailsAsync(IReadOnlyList<ZonaCard> cards, CancellationToken ct)
    {
        if (cards.Count == 0) return new List<Film>();
        Film?[] results = new Film?[cards.Count];
        using SemaphoreSlim gate = new(8, 8);
        List<Task> tasks = new(cards.Count);
        for (int i = 0; i < cards.Count; i++)
        {
            int index = i;
            tasks.Add(Work(index));
        }
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Return whatever finished; the caller decides whether cancellation must be propagated.
        }
        catch (Exception)
        {
        }
        return results.Where(film => film != null).Select(film => film!).ToList();

        async Task Work(int index)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                results[index] = await GetFilmAsync(cards[index], ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>
    /// Exact title+year+type match against zona search, then full detail.
    /// Returns null for misses (negative-cached briefly) and for transient failures (not cached).
    /// </summary>
    internal static async Task<ZonaDetail?> ResolveArtworkAsync(string title, int year, bool series, CancellationToken ct)
    {
        (ZonaDetail? detail, _) = await ResolveArtworkAttemptAsync(title, year, series, ct).ConfigureAwait(false);
        return detail;
    }

    internal static async Task<(ZonaDetail? Detail, bool Ok)> ResolveArtworkAttemptAsync(
        string title, int year, bool series, CancellationToken ct)
    {
        string norm = CatalogText.Normalized(title);
        if (norm.Length == 0 || year < 1900 || year > 2100) return (null, true);
        string key = (series ? "tv|" : "movie|") + year.ToString(CultureInfo.InvariantCulture) + "|" + norm;
        long now = Environment.TickCount64;
        if (ArtCache.TryGetValue(key, out ArtEntry? hit) && hit.Expires > now) return (hit.Value, true);

        (ZonaCard? match, bool ok) = await ExactMatchAsync(title, year, series, false, ct).ConfigureAwait(false);
        if (!ok) return (null, false);
        if (match == null)
        {
            RememberArt(key, null, TimeSpan.FromMinutes(30));
            return (null, true);
        }
        (ZonaDetail detail, bool detailOk) = await TryDetailAsync(match, ct).ConfigureAwait(false);
        if (!detailOk) return (null, false);
        if (string.IsNullOrEmpty(detail.Poster) && string.IsNullOrEmpty(detail.Backdrop))
        {
            RememberArt(key, null, TimeSpan.FromMinutes(30));
            return (null, true);
        }
        RememberArt(key, detail, TimeSpan.FromHours(6));
        return (detail, true);
    }

    private static void RememberArt(string key, ZonaDetail? value, TimeSpan ttl)
    {
        if (ArtCache.Count > 600)
        {
            long now = Environment.TickCount64;
            foreach (KeyValuePair<string, ArtEntry> pair in ArtCache)
                if (pair.Value.Expires <= now) ArtCache.TryRemove(pair.Key, out _);
            if (ArtCache.Count > 600) ArtCache.Clear();
        }
        ArtCache[key] = new ArtEntry(value, Environment.TickCount64 + (long)ttl.TotalMilliseconds);
    }

    internal static void ClearMemory()
    {
        ArtCache.Clear();
        GenreSlugs.Clear();
        CountrySlugs.Clear();
    }
}
