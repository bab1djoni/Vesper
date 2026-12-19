using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Vesper;

/// <summary>
/// Anime catalog from AniLiberty (aniliberty.top). Every row is verified against the public
/// releases/list endpoint: active voicing member, consecutive episodes, trusted HLS and a wide frame.
/// Playback URLs are checked but never stored in Film.
/// </summary>
internal static class AniLibertyCatalog
{
    internal const string Site = "https://aniliberty.top";
    internal const string Api = Site + "/api/v1/";

    private const string ListInclude =
        "id,episodes.ordinal,episodes.release_id,episodes.hls_480,episodes.hls_720,episodes.hls_1080,episodes.preview,members.role,genres";

    private static readonly ConcurrentDictionary<string, string> GenreIds = new(StringComparer.Ordinal);

    internal static bool Allowed(JsonElement row) =>
        CatalogCore.Call("anime.allowed", w =>
        {
            w.WritePropertyName("body");
            row.WriteTo(w);
        }).GetProperty("allowed").GetBoolean();

    internal static bool VideoAllowed(string? url) =>
        CatalogCore.Call("anime.video", w => w.WriteString("url", url)).GetProperty("allowed").GetBoolean();

    private static Film ToFilm(JsonElement row) =>
        new Film(row.GetProperty("id").GetString()!, row.GetProperty("title").GetString()!,
            row.GetProperty("original").GetString()!, row.GetProperty("year").GetInt32(),
            row.GetProperty("series").GetBoolean(), true, row.GetProperty("poster").GetString()!,
            row.GetProperty("backdrop").GetString()!, row.GetProperty("overview").GetString()!,
            row.GetProperty("rating").GetDouble(), row.GetProperty("episodes").GetInt32(),
            row.GetProperty("season").GetInt32(), row.GetProperty("shiki").GetInt32(),
            row.GetProperty("liberty").GetInt32())
        {
            Genres = row.GetProperty("genres").EnumerateArray().Select(g => g.GetString()!).ToArray()
        };

    private static async Task<(List<Film> Films, bool Ok, bool HasMore)> FetchPageAsync(
        string url, int page, int limit, CancellationToken ct, bool? series = null,
        string? query = null, int year = 0, bool latest = false)
    {
        List<Film> films = new();
        bool hasMore = false;
        try
        {
            string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(raw);
            JsonElement root = document.RootElement;
            JsonElement candidates = await CatalogCore.CallAsync("anime.liberty", writer =>
            {
                writer.WritePropertyName("body");
                root.WriteTo(writer);
                writer.WriteNumber("page", page);
                writer.WriteNumber("limit", limit);
                writer.WriteBoolean("latest", latest);
                if (series.HasValue) writer.WriteBoolean("series", series.Value);
                writer.WriteString("query", query);
                writer.WriteNumber("year", year);
            }, ct).ConfigureAwait(false);

            hasMore = query == null && candidates.GetProperty("hasMore").GetBoolean();
            JsonElement rows = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("data");
            // Keep the source rows only for this batch. The core verifies every episode
            // against its release before returning the final cards.
            foreach (var indices in candidates.GetProperty("indices").EnumerateArray().Chunk(50))
            {
                JsonElement[] selected = indices.Select(i => rows[i.GetInt32()]).ToArray();
                string ids = string.Join(",", selected.Select(row =>
                    CatalogText.Int(row, "id").ToString(CultureInfo.InvariantCulture)));
                string path = Api + "anime/releases/list?ids=" + ids + "&include=" + ListInclude;
                string details = await CatalogHttp.GetAsync(path, CatalogFetchKind.Api, ct).ConfigureAwait(false);
                JsonElement verified = await CatalogCore.CallAsync("anime.verify", writer =>
                {
                    writer.WriteStartArray("candidates");
                    foreach (JsonElement row in selected) row.WriteTo(writer);
                    writer.WriteEndArray();
                    writer.WriteBoolean("latest", latest);
                    writer.WritePropertyName("body");
                    writer.WriteRawValue(details);
                }, ct).ConfigureAwait(false);
                foreach (JsonElement row in verified.GetProperty("items").EnumerateArray()) films.Add(ToFilm(row));
            }
            return (films, true, hasMore);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (films, false, hasMore);
        }
    }

    internal static async Task<(List<Film> Films, bool Ok)> CatalogAsync(bool movies, int limit, CancellationToken ct)
    {
        (List<Film> films, bool ok, _) = await CatalogPageAsync(movies, 1, limit, null, ct).ConfigureAwait(false);
        return (films, ok);
    }

    internal static async Task<(List<Film> Films, bool Ok, bool HasMore)> CatalogPageAsync(
        bool movies, int page, int limit, string? genreFilter, CancellationToken ct)
    {
        page = Math.Max(1, page);
        int safeLimit = Math.Clamp(limit, 1, 30);
        string url = Api + "anime/catalog/releases?limit=" + safeLimit.ToString(CultureInfo.InvariantCulture) +
                     "&page=" + page.ToString(CultureInfo.InvariantCulture) +
                     (movies
                         ? "&f%5Btypes%5D%5B0%5D=MOVIE"
                         : "&f%5Btypes%5D%5B0%5D=TV&f%5Btypes%5D%5B1%5D=ONA&f%5Btypes%5D%5B2%5D=OVA");
        if (!string.IsNullOrWhiteSpace(genreFilter))
            url += "&f%5Bgenres%5D%5B0%5D=" + Uri.EscapeDataString(genreFilter);
        return await FetchPageAsync(url, page, safeLimit, ct, series: !movies).ConfigureAwait(false);
    }

    /// <summary>Fresh AniLiberty episodes with a confirmed Russian voice track.</summary>
    internal static async Task<(List<Film> Films, bool Ok)> LatestAsync(int maxItems, CancellationToken ct)
    {
        (List<Film> films, bool ok, _) = await LatestPageAsync(maxItems, 1, ct).ConfigureAwait(false);
        return (films, ok);
    }

    internal static async Task<(List<Film> Films, bool Ok, bool HasMore)> LatestPageAsync(
        int maxItems, int page, CancellationToken ct)
    {
        page = Math.Max(1, page);
        string url = Api + "anime/releases/latest?limit=28&page=" + page.ToString(CultureInfo.InvariantCulture);
        var (films, verified, hasMore) = await FetchPageAsync(url, page, 120, ct, latest: true).ConfigureAwait(false);
        return (films.Take(Math.Max(0, maxItems)).ToList(), verified, hasMore);
    }

    internal static async Task<(List<Film> Films, bool Ok)> SearchAsync(string text, int year, CancellationToken ct)
    {
        (List<Film> films, bool ok, _) = await SearchPageAsync(text, year, 1, ct).ConfigureAwait(false);
        return (films, ok);
    }

    internal static async Task<(List<Film> Films, bool Ok, bool HasMore)> SearchPageAsync(
        string text, int year, int page, CancellationToken ct)
    {
        if (page > 1) return (new List<Film>(), true, false);
        string query = CatalogText.Clean(text);
        if (query.Length == 0) return (new List<Film>(), true, false);
        string url = Api + "app/search/releases?query=" + Uri.EscapeDataString(query);
        return await FetchPageAsync(url, 1, 50, ct, query: query, year: year).ConfigureAwait(false);
    }

    internal static async Task EnsureGenresAsync(CancellationToken ct)
    {
        if (GenreIds.Count > 0) return;
        try
        {
            string raw = await CatalogHttp.GetAsync(Api + "anime/genres", CatalogFetchKind.Api, ct).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(raw);
            JsonElement rows;
            if (document.RootElement.ValueKind == JsonValueKind.Array) rows = document.RootElement;
            else if (document.RootElement.ValueKind == JsonValueKind.Object &&
                     CatalogText.TryProp(document.RootElement, "data", out rows) &&
                     rows.ValueKind == JsonValueKind.Array)
            {
            }
            else return;
            int count = Math.Min(rows.GetArrayLength(), 200);
            for (int i = 0; i < count; i++)
            {
                JsonElement row = rows[i];
                if (row.ValueKind != JsonValueKind.Object) continue;
                int id = CatalogText.Int(row, "id");
                string name = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(row, "name")));
                if (id <= 0 || name.Length == 0) continue;
                GenreIds[CatalogText.Fold(name)] = id.ToString(CultureInfo.InvariantCulture);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    internal static async Task<string?> GenreFilterAsync(CatalogFilter? filter, CancellationToken ct)
    {
        if (filter?.Include == null) return null;
        string[] include = filter.Include.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(CatalogText.Clean)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (include.Length != 1) return null;
        await EnsureGenresAsync(ct).ConfigureAwait(false);
        return GenreIds.TryGetValue(CatalogText.Fold(include[0]), out string? id) ? id : null;
    }

    internal static void ClearMemory()
    {
        GenreIds.Clear();
    }
}
