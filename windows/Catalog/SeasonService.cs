using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>
/// Real season and episode lists from public zona.plus series pages.
/// Zona ids bind directly; release-feed series bind only through a unique exact title/year match.
/// </summary>
internal static class SeasonService
{
    private const int MaxSeasons = 999;
    private const int MaxEpisodes = 99999;
    private const int CacheLimit = 256;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);
    private static readonly Uri BaseUri = new(ZonaCatalog.Base + "/");

    private static readonly Regex FilmPathRx = new(
        @"\A/tvseries/[a-z0-9][a-z0-9-]{0,110}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex AnchorRx = new(
        @"<a\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TagRx = new(
        @"<[a-z][a-z0-9]*\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LinkRx = new(
        @"<link\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ClassRx = AttrRx("class");
    private static readonly Regex HrefRx = AttrRx("href");
    private static readonly Regex DataEpisodeRx = AttrRx("data-episode");
    private static readonly Regex ItempropRx = AttrRx("itemprop");
    private static readonly Regex SeasonDigitsRx = new(
        @"\A[1-9][0-9]{0,2}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex EpisodeDigitsRx = new(
        @"\A[1-9][0-9]{0,4}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.Ordinal);

    private sealed record CacheEntry(IReadOnlyList<int> Values, long Expires);

    internal static async Task<IReadOnlyList<int>> SeasonsAsync(Film film, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            string path = await ResolvePathAsync(film, ct).ConfigureAwait(false);
            if (path.Length == 0) return Array.Empty<int>();
            string key = "seasons:" + path;
            if (TryCache(key, out IReadOnlyList<int> cached)) return cached;

            string html;
            try
            {
                html = await CatalogHttp.GetAsync(ZonaCatalog.Base + path, CatalogFetchKind.Detail, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Array.Empty<int>();
            }
            ct.ThrowIfCancellationRequested();

            IReadOnlyList<int> values = ParseSeasons(html, path);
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

    internal static async Task<IReadOnlyList<int>> EpisodesAsync(Film film, int season, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (season < 1 || season > MaxSeasons) return Array.Empty<int>();
        try
        {
            string path = await ResolvePathAsync(film, ct).ConfigureAwait(false);
            if (path.Length == 0) return Array.Empty<int>();
            string key = "episodes:" + path + ":" + season.ToString(CultureInfo.InvariantCulture);
            if (TryCache(key, out IReadOnlyList<int> cached)) return cached;

            string url = ZonaCatalog.Base + path + "/season-" + season.ToString(CultureInfo.InvariantCulture);
            string html;
            try
            {
                html = await CatalogHttp.GetAsync(url, CatalogFetchKind.Detail, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return Array.Empty<int>();
            }
            ct.ThrowIfCancellationRequested();
            if (!PageMatchesSeason(html, path, season)) return Array.Empty<int>();

            IReadOnlyList<int> values = ParseEpisodes(html);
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

        (List<ZonaCard> cards, bool ok) = await ZonaCatalog
            .SearchAsync(film.Title, film.Year, ct)
            .ConfigureAwait(false);
        if (!ok) return string.Empty;
        string found = string.Empty;
        foreach (ZonaCard card in cards)
        {
            if (!card.Series || card.Year != film.Year) continue;
            if (!string.Equals(CatalogText.Normalized(card.Title), normalized, StringComparison.Ordinal)) continue;
            if (!FilmPathRx.IsMatch(card.Path)) continue;
            if (found.Length > 0 && !string.Equals(found, card.Path, StringComparison.Ordinal)) return string.Empty;
            found = card.Path;
        }
        return found;
    }

    private static IReadOnlyList<int> ParseSeasons(string html, string filmPath)
    {
        SortedSet<int> numbers = new();
        foreach (Match anchor in AnchorRx.Matches(html))
        {
            string tag = anchor.Value;
            if (!HasClass(tag, "entity-season")) continue;
            if (TrySeasonFromHref(ReadAttr(tag, HrefRx), filmPath, out int number)) numbers.Add(number);
        }
        return ToReadOnly(numbers);
    }

    private static IReadOnlyList<int> ParseEpisodes(string html)
    {
        SortedSet<int> numbers = new();
        foreach (Match match in TagRx.Matches(html))
        {
            string tag = match.Value;
            if (!HasClass(tag, "entity-episode-link")) continue;
            string digits = ReadAttr(tag, DataEpisodeRx);
            if (!EpisodeDigitsRx.IsMatch(digits)) continue;
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int number)) continue;
            if (number >= 1 && number <= MaxEpisodes) numbers.Add(number);
        }
        return ToReadOnly(numbers);
    }

    private static bool PageMatchesSeason(string html, string filmPath, int season)
    {
        bool hasLinks = false;
        bool hasSelected = false;
        bool selectedMatches = false;
        bool seasonListed = false;
        foreach (Match anchor in AnchorRx.Matches(html))
        {
            string tag = anchor.Value;
            if (!HasClass(tag, "entity-season")) continue;
            hasLinks = true;
            bool valid = TrySeasonFromHref(ReadAttr(tag, HrefRx), filmPath, out int number);
            if (valid && number == season)
            {
                seasonListed = true;
                if (HasClass(tag, "is-selected")) selectedMatches = true;
            }
            if (HasClass(tag, "is-selected")) hasSelected = true;
        }
        if (hasLinks && !seasonListed) return false;
        if (hasSelected && !selectedMatches) return false;

        foreach (Match match in LinkRx.Matches(html))
        {
            string tag = match.Value;
            if (!string.Equals(ReadAttr(tag, ItempropRx), "url", StringComparison.OrdinalIgnoreCase)) continue;
            string href = ReadAttr(tag, HrefRx);
            if (href.Length == 0) return false;
            if (!TrySeasonFromHref(href, filmPath, out int linkedSeason) || linkedSeason != season) return false;
            break;
        }
        return true;
    }

    private static bool TrySeasonFromHref(string href, string filmPath, out int season)
    {
        season = 0;
        if (string.IsNullOrWhiteSpace(href) || href.Length > 300) return false;
        href = href.Trim();
        if (!Uri.TryCreate(BaseUri, href, out Uri? uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        if (!string.Equals(uri.Host, BaseUri.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        string prefix = filmPath + "/season-";
        string path = uri.AbsolutePath;
        if (!path.StartsWith(prefix, StringComparison.Ordinal)) return false;
        string digits = path.Substring(prefix.Length);
        if (!SeasonDigitsRx.IsMatch(digits)) return false;
        if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int value)) return false;
        if (value < 1 || value > MaxSeasons) return false;
        season = value;
        return true;
    }

    private static bool HasClass(string tag, string name)
    {
        string classes = ReadAttr(tag, ClassRx);
        if (classes.Length == 0) return false;
        string[] tokens = classes.Split(
            new[] { ' ', '\t', '\r', '\n', '\f' },
            StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
            if (string.Equals(token, name, StringComparison.Ordinal)) return true;
        return false;
    }

    private static string ReadAttr(string tag, Regex attr)
    {
        Match match = attr.Match(tag);
        if (!match.Success) return string.Empty;
        string value = match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Groups[2].Success
                ? match.Groups[2].Value
                : match.Groups[3].Value;
        return CatalogText.HtmlDecode(value);
    }

    private static Regex AttrRx(string name)
    {
        return new Regex(
            @"(?<![\w-])" + Regex.Escape(name) + @"\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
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

    private static IReadOnlyList<int> ToReadOnly(SortedSet<int> numbers)
    {
        if (numbers.Count == 0) return Array.Empty<int>();
        int[] array = new int[numbers.Count];
        numbers.CopyTo(array);
        return Array.AsReadOnly(array);
    }
}
