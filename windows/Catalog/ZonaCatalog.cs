using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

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

    private static readonly Regex ItemRx = new(
        @"<li\b[^>]*class=""[^""]*\bresults-item-wrap\b[^""]*""[^>]*>[\s\S]*?</li>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AnchorRx = new(
        @"<a\b[^>]*class=""[^""]*\bresults-item\b[^""]*""[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex TitleRx = new(
        @"<div\b[^>]*class=""[^""]*\bresults-item-title\b[^""]*""[^>]*>([\s\S]*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RatingRx = new(
        @"results-item-rating[^>]*>[\s\S]{0,100}?<span>\s*([0-9]+(?:[.,][0-9]+)?)\s*</span>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex YearRx = new(
        @"results-item-year[^>]*>\s*((?:19|20)\d{2})\s*<",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PathRx = new(
        @"\A/(?:movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AgeRx = new(@"\s+\d{1,2}\+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TrailingYearRx = new(@"\s*\((?:19|20)\d{2}\)\s*$", RegexOptions.Compiled);
    private static readonly Regex DescriptionRx = new(
        @"<div\b[^>]*class=""[^""]*\bentity-desc-description\b[^""]*""[^>]*>([\s\S]*?)</div>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EpisodeTagRx = new(
        @"<[a-z]+\b[^>]*\bentity-episode-link\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex EpisodeNumberRx = new(
        @"\bdata-episode=""(\d{1,4})""",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SelectRx = new(
        @"<select\b[^>]*\bname=""(genre|country)""[^>]*>([\s\S]*?)</select>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex OptionRx = new(
        @"<option\b([^>]*)>([\s\S]*?)</option>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FilterSlugRx = new(
        @"\A(?:genre|country)-[a-z0-9][a-z0-9_-]{0,80}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex GenreAnchorRx = new(
        @"<a\b[^>]*href=""[^""]*/filter/genre-[^""]*""[^>]*>([\s\S]*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CountryAnchorRx = new(
        @"<a\b[^>]*href=""[^""]*/filter/country-[^""]*""[^>]*>([\s\S]*?)</a>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GenreMetaRx = new(
        @"<span\b[^>]*\bitemprop=""genre""[^>]*>([\s\S]*?)</span>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex GenreDdRx = new(
        @"<dd\b[^>]*\bitemprop=""genre""[^>]*>([\s\S]*?)</dd>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex CountryDdRx = new(
        @"<dd\b[^>]*\bclass=""[^""]*\bjs-countries\b[^""]*""[^>]*>([\s\S]*?)</dd>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex NextLinkRx = new(
        @"<(?:link|a)\b[^>]*\brel=""next""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PageLinkRx = new(
        @"[?&](?:amp;)?page=(\d{1,4})",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PaginationHintRx = new(
        @"\bpagination\b|\bpager\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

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

    internal static void CaptureFilters(string html)
    {
        if (string.IsNullOrEmpty(html)) return;
        foreach (Match select in SelectRx.Matches(html))
        {
            string type = select.Groups[1].Value.ToLowerInvariant();
            ConcurrentDictionary<string, string> target = type == "genre" ? GenreSlugs : CountrySlugs;
            foreach (Match option in OptionRx.Matches(select.Groups[2].Value))
            {
                string attrs = option.Groups[1].Value;
                string value = CatalogText.Attr(attrs, "value");
                if (!FilterSlugRx.IsMatch(value)) continue;
                if (!value.StartsWith(type + "-", StringComparison.Ordinal)) continue;
                string label = CatalogText.Attr(attrs, "label");
                if (label.Length == 0) label = CatalogText.PlainText(option.Groups[2].Value, 80);
                label = CapFirst(CatalogText.Clean(CatalogText.HtmlDecode(label)));
                if (label.Length == 0 || label.Length > 60) continue;
                target[CatalogText.Fold(label)] = value;
            }
        }
    }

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
                CaptureFilters(html);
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

    private static string[] LabelsFromAnchors(string html, Regex anchors, int max)
    {
        List<string> labels = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in anchors.Matches(html))
        {
            string text = CatalogText.Clean(CatalogText.PlainText(match.Groups[1].Value, 80));
            text = text.Trim().TrimEnd(',', ';', '.', ' ').Trim();
            text = CapFirst(text);
            if (text.Length == 0 || text.Length > 60) continue;
            if (!seen.Add(text)) continue;
            labels.Add(text);
            if (labels.Count >= max) break;
        }
        return labels.Count == 0 ? Array.Empty<string>() : labels.ToArray();
    }

    private static string[] LabelsFromPlain(string html, Regex blockRx, int max)
    {
        Match block = blockRx.Match(html);
        if (!block.Success) return Array.Empty<string>();
        string text = CatalogText.PlainText(block.Groups[1].Value, 400);
        List<string> labels = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string piece in text.Split(new[] { ',', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string label = CapFirst(CatalogText.Clean(piece));
            if (label.Length == 0 || label.Length > 60) continue;
            if (!seen.Add(label)) continue;
            labels.Add(label);
            if (labels.Count >= max) break;
        }
        return labels.Count == 0 ? Array.Empty<string>() : labels.ToArray();
    }

    internal static List<ZonaCard> ParseList(string html)
    {
        CaptureFilters(html);
        List<ZonaCard> cards = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (Match item in ItemRx.Matches(html))
        {
            string block = item.Value;
            Match anchor = AnchorRx.Match(block);
            if (!anchor.Success) continue;
            string tag = anchor.Value;
            string path = CatalogText.Attr(tag, "href");
            if (!PathRx.IsMatch(path) || seen.Contains(path)) continue;
            bool series = path.StartsWith("/tvseries/", StringComparison.Ordinal);

            Match titleMatch = TitleRx.Match(block);
            string title = titleMatch.Success
                ? CatalogText.Clean(CatalogText.HtmlDecode(titleMatch.Groups[1].Value))
                : string.Empty;
            if (title.Length == 0)
                title = CatalogText.Clean(TrailingYearRx.Replace(CatalogText.Attr(tag, "title"), string.Empty));
            if (title.Length == 0 || title.Length > 200 || title.Contains("://", StringComparison.Ordinal)) continue;

            int year = 0;
            Match yearMatch = YearRx.Match(block);
            if (yearMatch.Success) int.TryParse(yearMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out year);
            if (year == 0)
            {
                Match fallbackYear = Regex.Match(CatalogText.Attr(tag, "title"), @"\(((?:19|20)\d{2})\)\s*$");
                if (fallbackYear.Success) int.TryParse(fallbackYear.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out year);
            }
            if (year < 1900 || year > 2100) continue;

            double rating = 0;
            Match ratingMatch = RatingRx.Match(block);
            if (ratingMatch.Success &&
                double.TryParse(ratingMatch.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                rating = CatalogText.ClampRating(parsed);

            string poster = string.Empty;
            Match meta = Regex.Match(block, @"<meta\b[^>]*\bitemprop=""image""[^>]*>", RegexOptions.IgnoreCase);
            if (meta.Success) poster = CatalogText.Attr(meta.Value, "content");
            if (!CatalogText.IsZonaPoster(poster)) continue;

            cards.Add(new ZonaCard(path, title, year, series, poster, rating));
            seen.Add(path);
        }
        return cards;
    }

    private static bool HasNextPage(string html, List<ZonaCard> cards, int page)
    {
        if (cards.Count == 0) return false;
        if (NextLinkRx.IsMatch(html)) return true;
        foreach (Match match in PageLinkRx.Matches(html))
        {
            if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int linked) &&
                linked > page)
                return true;
        }
        if (PaginationHintRx.IsMatch(html)) return false;
        return true;
    }

    internal static async Task<(List<ZonaCard> Cards, bool Ok)> GetListAsync(bool series, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await GetListPageAsync(series, 1, string.Empty, ct).ConfigureAwait(false);
        return (cards, ok);
    }

    internal static async Task<(List<ZonaCard> Cards, bool Ok, bool HasMore)> GetListPageAsync(
        bool series, int page, string? filterPath, CancellationToken ct)
    {
        page = Math.Max(1, page);
        try
        {
            string html = await CatalogHttp
                .GetAsync(SectionUrl(series, page, filterPath), CatalogFetchKind.Listing, ct)
                .ConfigureAwait(false);
            List<ZonaCard> cards = ParseList(html);
            return (cards, true, HasNextPage(html, cards, page));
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

    internal static async Task<(List<ZonaCard> Cards, bool Ok)> SearchAsync(string text, int year, CancellationToken ct)
    {
        (List<ZonaCard> cards, bool ok, _) = await SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        return (cards, ok);
    }

    internal static async Task<(List<ZonaCard> Cards, bool Ok, bool HasMore)> SearchPageAsync(
        string text, int year, int page, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return (new List<ZonaCard>(), false, false);
        page = Math.Max(1, page);
        string url = SearchUrl(text) + (page > 1 ? "?page=" + page.ToString(CultureInfo.InvariantCulture) : string.Empty);
        try
        {
            string html = await CatalogHttp.GetAsync(url, CatalogFetchKind.Listing, ct).ConfigureAwait(false);
            List<ZonaCard> cards = ParseList(html);
            if (year > 0) cards = cards.Where(card => card.Year == year).ToList();
            return (cards, true, HasNextPage(html, cards, page));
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

    internal static ZonaDetail ParseDetail(string html, ZonaCard card)
    {
        string title = string.Empty;
        Match titleMatch = Regex.Match(html,
            @"<span\b[^>]*class=""[^""]*\bjs-title\b[^""]*""[^>]*>([\s\S]*?)</span>",
            RegexOptions.IgnoreCase);
        if (titleMatch.Success) title = CatalogText.PlainText(titleMatch.Groups[1].Value, 220);
        if (title.Length == 0)
        {
            Match h1 = Regex.Match(html, @"<h1\b[^>]*>([\s\S]*?)</h1>", RegexOptions.IgnoreCase);
            if (h1.Success) title = CatalogText.PlainText(h1.Groups[1].Value, 220);
        }
        title = AgeRx.Replace(title, string.Empty).Trim();
        if (title.Length == 0 || title.Length > 200 || title.Contains("://", StringComparison.Ordinal)) title = card.Title;

        string original = string.Empty;
        Match altMeta = Regex.Match(html, @"<meta\b[^>]*\bitemprop=""alternativeHeadline""[^>]*>", RegexOptions.IgnoreCase);
        if (altMeta.Success) original = CatalogText.Attr(altMeta.Value, "content");
        if (original.Length == 0)
        {
            Match altDd = Regex.Match(html, @"itemprop=""alternateName""[^>]*>([\s\S]*?)</dd>", RegexOptions.IgnoreCase);
            if (altDd.Success) original = CatalogText.HtmlDecode(altDd.Groups[1].Value);
        }
        original = CatalogText.Clean(original);
        if (original.Length == 0 || original.Length > 180 || original.Contains("://", StringComparison.Ordinal) ||
            string.Equals(CatalogText.Normalized(original), CatalogText.Normalized(title), StringComparison.Ordinal))
            original = string.Empty;

        string poster = string.Empty;
        Match posterMeta = Regex.Match(html, @"<meta\b[^>]*\bitemprop=""image""[^>]*>", RegexOptions.IgnoreCase);
        if (posterMeta.Success) poster = CatalogText.Attr(posterMeta.Value, "content");
        if (!CatalogText.IsZonaPoster(poster)) poster = card.Poster;

        string backdrop = string.Empty;
        Match video = Regex.Match(html, @"<video\b[^>]*>", RegexOptions.IgnoreCase);
        if (video.Success)
        {
            string candidate = CatalogText.Attr(video.Value, "poster");
            backdrop = CatalogText.UpgradeZonaBackdrop(candidate);
        }

        List<string> blocks = new();
        foreach (Match block in DescriptionRx.Matches(html))
        {
            string text = CatalogText.PlainText(block.Groups[1].Value, 3000);
            if (text.Length == 0) continue;
            if (blocks.Count > 0)
            {
                string previous = blocks[^1];
                if (text == previous) continue;
                if (text.StartsWith(previous + " ", StringComparison.Ordinal))
                {
                    blocks[^1] = text;
                    continue;
                }
                if (previous.StartsWith(text + " ", StringComparison.Ordinal)) continue;
            }
            blocks.Add(text);
        }
        string overview = CatalogText.Truncate(string.Join("\n\n", blocks), 3000);

        double rating = card.Rating;
        Match ratingMeta = Regex.Match(html, @"<meta\b[^>]*\bitemprop=""ratingValue""[^>]*>", RegexOptions.IgnoreCase);
        if (ratingMeta.Success &&
            double.TryParse(CatalogText.Attr(ratingMeta.Value, "content").Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            rating = CatalogText.ClampRating(parsed);

        int episodes = 0;
        if (card.Series)
        {
            HashSet<int> numbers = new();
            foreach (Match tag in EpisodeTagRx.Matches(html))
            {
                Match number = EpisodeNumberRx.Match(tag.Value);
                if (number.Success &&
                    int.TryParse(number.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) &&
                    n >= 1 && n <= 9999)
                    numbers.Add(n);
            }
            episodes = Math.Min(9999, numbers.Count);
        }

        string[] genres = LabelsFromAnchors(html, GenreAnchorRx, 12);
        if (genres.Length == 0) genres = LabelsFromAnchors(html, GenreMetaRx, 12);
        if (genres.Length == 0) genres = LabelsFromPlain(html, GenreDdRx, 12);
        string[] countries = LabelsFromAnchors(html, CountryAnchorRx, 8);
        if (countries.Length == 0) countries = LabelsFromPlain(html, CountryDdRx, 8);

        var meta = Regex.Match(html, @"<meta\b[^>]*\bitemprop=[""']duration[""'][^>]*>", RegexOptions.IgnoreCase);
        var runtime = CatalogText.Attr(meta.Value, "content").Trim();
        var span = Regex.Match(runtime, @"^PT(?:(\d{1,2})H)?(?:(\d{1,3})M)?(?:\d+S)?$", RegexOptions.IgnoreCase);
        int.TryParse(span.Groups[1].Value, out var hours);
        int.TryParse(span.Success ? span.Groups[2].Value : runtime, out var minutes);
        minutes += hours * 60;
        return new ZonaDetail(title, original, poster, backdrop, overview, rating, episodes)
        {
            Minutes = minutes is > 0 and <= 1440 ? minutes : 0,
            Genres = genres,
            Countries = countries
        };
    }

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
            ZonaDetail detail = ParseDetail(html, card);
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

        (List<ZonaCard> cards, bool ok, _) = await SearchPageAsync(title, year, 1, ct).ConfigureAwait(false);
        if (!ok) return (null, false);
        ZonaCard? match = null;
        foreach (ZonaCard card in cards)
        {
            if (card.Series != series || card.Year != year) continue;
            if (!string.Equals(CatalogText.Normalized(card.Title), norm, StringComparison.Ordinal)) continue;
            match = card;
            break;
        }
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
