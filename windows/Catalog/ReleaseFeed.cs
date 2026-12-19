using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vesper;

internal sealed record CatalogFeedItem(int Id, string Title, int Year, bool Series, double Rating, long FreshTicks)
{
    internal string FilmId => (Series ? "num-tv-" : "num-movie-") + Id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Fetch and cache public release lists. The Rust engine returns only catalog metadata.
/// </summary>
internal static class CatalogReleaseFeed
{
    private const string Base = "https://releases.yourok.ru/releases/";
    private static readonly TimeSpan ParsedTtl = TimeSpan.FromMinutes(30);
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly ConcurrentDictionary<(string Url, bool? Series), ParsedEntry> Parsed = new();

    private sealed record ParsedEntry(List<CatalogFeedItem> Items, long Expires);

    internal static string Url(bool series, int year)
    {
        string name = series ? "tv_id" : year is >= 1900 and <= 2099 ? "movies_id_" + year.ToString(CultureInfo.InvariantCulture) : "movies_id";
        return Base + name + ".json";
    }

    internal static string NamedUrl(string name) => Base + name + ".json";

    internal static async Task<List<CatalogFeedItem>> ParseAsync(string raw, bool? series, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(raw) > MaxBytes) throw new InvalidDataException();
        char mode = series switch { true => 'T', false => 'M', null => 'A' };
        var json = await CatalogCore.ExchangeAsync((byte)mode, Encoding.UTF8.GetBytes(raw), MaxBytes, ct)
            .ConfigureAwait(false);
        return ReadItems(json, series);
    }

    private static List<CatalogFeedItem> ReadItems(ReadOnlyMemory<byte> json, bool? series)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement rows = document.RootElement;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 3000)
            throw new InvalidDataException();
        List<CatalogFeedItem> items = new(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var item = new CatalogFeedItem(row.GetProperty("id").GetInt32(), row.GetProperty("title").GetString() ?? "",
                row.GetProperty("year").GetInt32(), row.GetProperty("series").GetBoolean(),
                row.GetProperty("rating").GetDouble(), row.GetProperty("freshTicks").GetInt64());
            if (item.Id is <= 0 or > 999_999_999 || item.Title.Length is 0 or > 180 ||
                item.Year is < 1900 or > 2099 || item.Rating is < 0 or > 10 ||
                (series.HasValue && item.Series != series.Value))
                throw new InvalidDataException();
            items.Add(item);
        }
        return items;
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
        ct.ThrowIfCancellationRequested();
        var key = (url, series);
        long now = Environment.TickCount64;
        if (Parsed.TryGetValue(key, out ParsedEntry? hit) && hit.Expires > now) return (hit.Items, true);
        try
        {
            string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Feed, ct).ConfigureAwait(false);
            List<CatalogFeedItem> items = await ParseAsync(raw, series, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Parsed[key] = new ParsedEntry(items, Environment.TickCount64 + (long)ParsedTtl.TotalMilliseconds);
            return (items, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<CatalogFeedItem>(), false);
        }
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
