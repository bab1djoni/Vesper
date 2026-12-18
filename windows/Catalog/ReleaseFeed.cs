using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal sealed record CatalogFeedItem(int Id, string Title, int Year, bool Series, double Rating, long FreshTicks)
{
    internal string FilmId => (Series ? "num-tv-" : "num-movie-") + Id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Public Russian release lists from releases.yourok.ru (Android ReleaseFeed).
/// Only metadata is read: torrent and magnet links never leave the parser.
/// </summary>
internal static class CatalogReleaseFeed
{
    private const string Base = "https://releases.yourok.ru/releases/";
    private static readonly TimeSpan ParsedTtl = TimeSpan.FromMinutes(30);
    private static readonly Regex TrailingYear = new(@"(?<!\d)((?:19|20)\d{2})\s*$", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, ParsedEntry> Parsed = new(StringComparer.Ordinal);

    private sealed record ParsedEntry(List<CatalogFeedItem> Items, long Expires);

    internal static string Url(bool series, int year)
    {
        string name = series ? "tv_id" : year is >= 1900 and <= 2099 ? "movies_id_" + year.ToString(CultureInfo.InvariantCulture) : "movies_id";
        return Base + name + ".json";
    }

    internal static string NamedUrl(string name) => Base + name + ".json";

    internal static List<CatalogFeedItem> Parse(string raw, bool? series)
    {
        using JsonDocument document = JsonDocument.Parse(raw);
        if (!CatalogText.TryProp(document.RootElement, "items", out JsonElement items) ||
            items.ValueKind != JsonValueKind.Array)
            throw new FormatException("В ленте релизов нет списка items");
        List<CatalogFeedItem> output = new();
        HashSet<int> seen = new();
        int count = Math.Min(items.GetArrayLength(), 3000);
        for (int i = 0; i < count; i++)
        {
            JsonElement row = items[i];
            if (row.ValueKind != JsonValueKind.Object) continue;
            string media = CatalogText.Str(row, "media_type");
            bool tv = media == "tv";
            if (!tv && media != "movie") continue;
            if (series.HasValue && tv != series.Value) continue;
            int id = CatalogText.Int(row, "id");
            if (id <= 0 || id > 999_999_999 || seen.Contains(id)) continue;
            if (!CatalogText.TryProp(row, "torrent", out JsonElement torrents) ||
                torrents.ValueKind != JsonValueKind.Array || torrents.GetArrayLength() == 0)
                continue;

            string name = string.Empty;
            string torrentDate = string.Empty;
            int torrentCount = Math.Min(torrents.GetArrayLength(), 40);
            for (int j = 0; j < torrentCount; j++)
            {
                JsonElement release = torrents[j];
                if (release.ValueKind != JsonValueKind.Object) continue;
                string candidate = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(release, "name")));
                if (candidate.Length == 0) continue;
                name = candidate;
                torrentDate = CatalogText.Str(release, "date");
                break;
            }
            if (name.Length == 0 || name.Length > 180 || name.Contains("://", StringComparison.Ordinal) ||
                name.Contains("magnet:", StringComparison.OrdinalIgnoreCase))
                continue;

            string releaseDate = CatalogText.Str(row, "release_date");
            Match yearMatch = TrailingYear.Match(releaseDate);
            if (!yearMatch.Success ||
                !int.TryParse(yearMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int year) ||
                year < 1900 || year > 2100)
                continue;

            double rating = CatalogText.ClampRating(CatalogText.Dbl(row, "vote_average"));
            long fresh = ParseDate(torrentDate);
            if (fresh == 0) fresh = ParseDate(releaseDate);
            output.Add(new CatalogFeedItem(id, name, year, tv, rating, fresh));
            seen.Add(id);
        }
        if (output.Count == 0 && items.GetArrayLength() > 0)
            throw new FormatException("Не удалось разобрать ленту релизов");
        return output.OrderByDescending(item => item.FreshTicks).ToList();
    }

    private static long ParseDate(string? value)
    {
        string text = CatalogText.Clean(value);
        if (text.Length == 0) return 0;
        string[] formats = { "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd" };
        if (DateTime.TryParseExact(text, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date))
            return date.Ticks;
        return 0;
    }

    internal static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetAsync(bool series, int year, CancellationToken ct)
    {
        return await GetUrlAsync(Url(series, year), series, ct).ConfigureAwait(false);
    }

    internal static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetNamedAsync(string name, bool? series, CancellationToken ct)
    {
        return await GetUrlAsync(NamedUrl(name), series, ct).ConfigureAwait(false);
    }

    private static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetUrlAsync(string url, bool? series, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        if (Parsed.TryGetValue(url, out ParsedEntry? hit) && hit.Expires > now) return (hit.Items, true);
        try
        {
            string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Feed, ct).ConfigureAwait(false);
            List<CatalogFeedItem> items = Parse(raw, series);
            Parsed[url] = new ParsedEntry(items, Environment.TickCount64 + (long)ParsedTtl.TotalMilliseconds);
            return (items, true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<CatalogFeedItem>(), false);
        }
    }

    internal static List<CatalogFeedItem> Filter(IEnumerable<CatalogFeedItem> items, IReadOnlyList<string> tokens, int year)
    {
        List<CatalogFeedItem> result = new();
        foreach (CatalogFeedItem item in items)
        {
            if (year > 0 && item.Year != year) continue;
            if (!CatalogText.ContainsAll(CatalogText.Normalized(item.Title), tokens)) continue;
            result.Add(item);
        }
        return result;
    }

    internal static Film ToFilm(CatalogFeedItem item, ZonaDetail? art)
    {
        if (art == null)
            return new Film(item.FilmId, item.Title, string.Empty, item.Year, item.Series, false,
                string.Empty, string.Empty, string.Empty, item.Rating, 0, 1, 0, 0);
        double rating = art.Rating > 0 ? art.Rating : item.Rating;
        string title = string.IsNullOrWhiteSpace(art.Title) ? item.Title : art.Title;
        return new Film(item.FilmId, title, art.Original, item.Year, item.Series, false,
            art.Poster, art.Backdrop, art.Overview, rating, item.Series ? art.Episodes : 0, 1, 0, 0)
        {
            Minutes = art.Minutes,
            Genres = art.Genres,
            Countries = art.Countries
        };
    }

    internal static void ClearMemory()
    {
        Parsed.Clear();
    }
}
