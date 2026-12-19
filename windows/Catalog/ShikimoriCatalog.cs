using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Vesper;

internal sealed record ShikiCandidate(
    int Id,
    string Kind,
    string Title,
    string Original,
    int Year,
    bool Series,
    int Episodes,
    string Poster,
    string Overview,
    double Rating,
    int Season = 1);

/// <summary>
/// Shikimori metadata with Russian voiceover confirmation through the public Anime365 (smotret-anime)
/// API, ported from Android's RussianReleases. Used to broaden anime search and as a fallback list.
/// </summary>
internal static class ShikimoriCatalog
{
    internal const string Shiki = "https://shikimori.io";
    internal const string Anime365 = "https://smotret-anime.org";

    private static readonly ConcurrentDictionary<int, GenreEntry> GenreCache = new();
    private static readonly ConcurrentDictionary<string, string> GenreIds = new(StringComparer.Ordinal);

    private sealed record GenreEntry(string[] Genres, long Expires);

    private static bool Enough(bool series, int episodes) => series ? episodes >= 2 : episodes == 1;

    private static async Task<(List<ShikiCandidate> Rows, bool Ok, bool HasMore)> FetchPageAsync(
        string url, string? text, int year, int pageLimit, CancellationToken ct)
    {
        try
        {
            string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
            JsonElement result = await CatalogCore.CallAsync("anime.shiki", writer =>
            {
                writer.WritePropertyName("body");
                writer.WriteRawValue(raw);
                writer.WriteString("query", text);
                writer.WriteNumber("year", year);
                writer.WriteNumber("limit", pageLimit);
            }, ct).ConfigureAwait(false);
            List<ShikiCandidate> rows = new();
            foreach (JsonElement row in result.GetProperty("items").EnumerateArray())
            {
                rows.Add(new ShikiCandidate(row.GetProperty("shiki").GetInt32(), row.GetProperty("kind").GetString()!,
                    row.GetProperty("title").GetString()!, row.GetProperty("original").GetString()!,
                    row.GetProperty("year").GetInt32(), row.GetProperty("series").GetBoolean(),
                    row.GetProperty("episodes").GetInt32(), row.GetProperty("poster").GetString()!,
                    row.GetProperty("overview").GetString()!, row.GetProperty("rating").GetDouble(),
                    row.GetProperty("season").GetInt32()));
            }
            return (rows, true, result.GetProperty("hasMore").GetBoolean());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<ShikiCandidate>(), false, false);
        }
    }

    private static async Task<(List<ShikiCandidate> Rows, bool Ok)> FetchAsync(
        string url, string? text, int year, CancellationToken ct)
    {
        (List<ShikiCandidate> rows, bool ok, _) = await FetchPageAsync(url, text, year, 0, ct).ConfigureAwait(false);
        return (rows, ok);
    }

    internal static Task<(List<ShikiCandidate> Rows, bool Ok)> SearchAsync(string text, int year, CancellationToken ct)
    {
        string query = CatalogText.Clean(text);
        if (query.Length == 0) return Task.FromResult((new List<ShikiCandidate>(), true));
        string url = Shiki + "/api/animes?search=" + Uri.EscapeDataString(query) +
                     (year > 0 ? "&season=" + year.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                     "&limit=12&censored=true";
        return FetchAsync(url, query, year, ct);
    }

    internal static Task<(List<ShikiCandidate> Rows, bool Ok, bool HasMore)> SearchPageAsync(
        string text, int year, int page, string? genreId, CancellationToken ct)
    {
        string query = CatalogText.Clean(text);
        if (query.Length == 0) return Task.FromResult((new List<ShikiCandidate>(), true, false));
        page = Math.Max(1, page);
        string url = Shiki + "/api/animes?search=" + Uri.EscapeDataString(query) +
                     "&limit=28&page=" + page.ToString(CultureInfo.InvariantCulture) +
                     (year > 0 ? "&season=" + year.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                     (string.IsNullOrWhiteSpace(genreId) ? string.Empty : "&genre=" + Uri.EscapeDataString(genreId)) +
                     "&censored=true";
        return FetchPageAsync(url, query, year, 28, ct);
    }

    internal static Task<(List<ShikiCandidate> Rows, bool Ok)> PopularAsync(bool tv, int limit, int year, CancellationToken ct)
    {
        int safeLimit = Math.Clamp(limit, 1, 28);
        string url = Shiki + "/api/animes?order=popularity&kind=" + (tv ? "tv" : "movie") +
                     (year > 0 ? "&season=" + year.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                     "&page=1&limit=" + safeLimit.ToString(CultureInfo.InvariantCulture) + "&censored=true";
        return FetchAsync(url, null, year, ct);
    }

    internal static Task<(List<ShikiCandidate> Rows, bool Ok, bool HasMore)> PopularPageAsync(
        bool tv, int limit, int year, int page, string? genreId, CancellationToken ct)
    {
        page = Math.Max(1, page);
        int safeLimit = Math.Clamp(limit, 1, 28);
        string url = Shiki + "/api/animes?order=popularity&kind=" + (tv ? "tv" : "movie") +
                     (year > 0 ? "&season=" + year.ToString(CultureInfo.InvariantCulture) : string.Empty) +
                     (string.IsNullOrWhiteSpace(genreId) ? string.Empty : "&genre=" + Uri.EscapeDataString(genreId)) +
                     "&page=" + page.ToString(CultureInfo.InvariantCulture) +
                     "&limit=" + safeLimit.ToString(CultureInfo.InvariantCulture) + "&censored=true";
        return FetchPageAsync(url, null, year, safeLimit, ct);
    }

    private static async Task<(JsonDocument? Document, bool Ok)> TryGetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
            return (JsonDocument.Parse(raw), true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private static bool TryData(JsonDocument document, out JsonElement rows)
    {
        rows = default;
        if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
        return CatalogText.TryProp(document.RootElement, "data", out rows) && rows.ValueKind == JsonValueKind.Array;
    }

    private static Task<JsonElement> CreditsAsync(ShikiCandidate candidate, JsonElement rows, int? seriesId, CancellationToken ct)
    {
        return CatalogCore.CallAsync(seriesId.HasValue ? "anime.voices" : "anime.series", w =>
        {
            w.WriteNumber("shiki", candidate.Id);
            w.WriteNumber("year", candidate.Year);
            w.WriteString("kind", candidate.Kind);
            w.WriteBoolean("series", candidate.Series);
            w.WriteNumber("episodes", candidate.Episodes);
            if (seriesId.HasValue) w.WriteNumber("seriesId", seriesId.Value);
            w.WritePropertyName("body");
            rows.WriteTo(w);
        }, ct);
    }

    internal static async Task<bool> ConfirmRussianAsync(ShikiCandidate candidate, CancellationToken ct)
    {
        (bool confirmed, _) = await CheckRussianAsync(candidate, ct).ConfigureAwait(false);
        return confirmed;
    }

    private static async Task<(bool Confirmed, bool Ok)> CheckRussianAsync(ShikiCandidate candidate, CancellationToken ct)
    {
        if (!Enough(candidate.Series, candidate.Episodes) || candidate.Id <= 0) return (false, true);
        int seriesId = 0;
        var seriesResult = await TryGetJsonAsync(
            Anime365 + "/api/series?myAnimeListId=" + candidate.Id.ToString(CultureInfo.InvariantCulture) +
            "&isHentai=0&limit=2", ct).ConfigureAwait(false);
        if (!seriesResult.Ok || seriesResult.Document == null) return (false, false);
        using (JsonDocument seriesDoc = seriesResult.Document)
        {
            if (!TryData(seriesDoc, out JsonElement rows)) return (false, false);
            var result = await CreditsAsync(candidate, rows, null, ct).ConfigureAwait(false);
            seriesId = result.GetProperty("seriesId").GetInt32();
        }
        if (seriesId <= 0) return (false, true);

        string translationsUrl = Anime365 + "/api/translations?type=voiceRu&seriesId=" +
                                 seriesId.ToString(CultureInfo.InvariantCulture) +
                                 "&limit=" + (candidate.Series ? "20" : "5");
        var translationResult = await TryGetJsonAsync(translationsUrl, ct).ConfigureAwait(false);
        if (!translationResult.Ok || translationResult.Document == null) return (false, false);
        using (JsonDocument translationDoc = translationResult.Document)
        {
            if (!TryData(translationDoc, out JsonElement translations)) return (false, false);
            var result = await CreditsAsync(candidate, translations, seriesId, ct).ConfigureAwait(false);
            return (result.GetProperty("confirmed").GetBoolean(), true);
        }
    }

    private static async Task<string[]> FetchGenresAsync(int id, CancellationToken ct)
    {
        if (id <= 0) return Array.Empty<string>();
        long now = Environment.TickCount64;
        if (GenreCache.TryGetValue(id, out GenreEntry? hit) && hit.Expires > now) return hit.Genres;
        var result = await TryGetJsonAsync(Shiki + "/api/animes/" + id.ToString(CultureInfo.InvariantCulture), ct)
            .ConfigureAwait(false);
        if (!result.Ok || result.Document == null) return Array.Empty<string>();
        using (JsonDocument document = result.Document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) return Array.Empty<string>();
            if (!CatalogText.TryProp(document.RootElement, "genres", out JsonElement genres) ||
                genres.ValueKind != JsonValueKind.Array)
                return Array.Empty<string>();
            List<string> list = new();
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            int count = Math.Min(genres.GetArrayLength(), 40);
            for (int i = 0; i < count; i++)
            {
                JsonElement genre = genres[i];
                if (genre.ValueKind != JsonValueKind.Object) continue;
                string name = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(genre, "russian")));
                if (name.Length == 0) name = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(genre, "name")));
                if (name.Length == 0 || name.Length > 60 || name.Contains("://", StringComparison.Ordinal)) continue;
                if (name.Length > 0) name = char.ToUpperInvariant(name[0]) + name.Substring(1);
                if (!seen.Add(name)) continue;
                list.Add(name);
                if (list.Count >= 12) break;
            }
            string[] array = list.Count == 0 ? Array.Empty<string>() : list.ToArray();
            RememberGenres(id, array, TimeSpan.FromHours(6));
            return array;
        }
    }

    private static void RememberGenres(int id, string[] genres, TimeSpan ttl)
    {
        if (GenreCache.Count > 600)
        {
            long now = Environment.TickCount64;
            foreach (KeyValuePair<int, GenreEntry> pair in GenreCache)
                if (pair.Value.Expires <= now) GenreCache.TryRemove(pair.Key, out _);
            if (GenreCache.Count > 600) GenreCache.Clear();
        }
        GenreCache[id] = new GenreEntry(genres, Environment.TickCount64 + (long)ttl.TotalMilliseconds);
    }

    private static Film ToFilm(ShikiCandidate candidate, string[] genres)
    {
        string[] labels = genres != null && genres.Length > 0 ? genres : new[] { "Аниме" };
        return new Film(
            "anime-" + candidate.Id.ToString(CultureInfo.InvariantCulture),
            candidate.Title,
            candidate.Original,
            candidate.Year,
            candidate.Series,
            true,
            candidate.Poster,
            string.Empty,
            candidate.Overview,
            candidate.Rating,
            candidate.Episodes,
            candidate.Season,
            candidate.Id,
            0)
        {
            Genres = labels
        };
    }

    internal static async Task<List<Film>> VerifyFilmsAsync(
        IReadOnlyList<ShikiCandidate> candidates, int maxVerify, CancellationToken ct)
    {
        (List<Film> films, _) = await VerifyFilmsStatusAsync(candidates, maxVerify, ct).ConfigureAwait(false);
        return films;
    }

    private static async Task<(List<Film> Films, bool Ok)> VerifyFilmsStatusAsync(
        IReadOnlyList<ShikiCandidate> candidates, int maxVerify, CancellationToken ct)
    {
        if (candidates.Count == 0 || maxVerify <= 0) return (new List<Film>(), true);
        List<ShikiCandidate> selected = maxVerify >= candidates.Count
            ? candidates.ToList()
            : candidates.Take(maxVerify).ToList();
        using SemaphoreSlim gate = new(8, 8);
        Film?[] results = new Film?[selected.Count];
        int errors = 0;
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        List<Task> tasks = new(selected.Count);
        for (int i = 0; i < selected.Count; i++)
        {
            int index = i;
            tasks.Add(Check(index));
        }
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
        List<Film> films = results.Where(film => film != null).Select(film => film!).ToList();
        return (films, errors == 0 && !deadline.IsCancellationRequested);

        async Task Check(int index)
        {
            bool acquired = false;
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            timeout.CancelAfter(3500);
            try
            {
                await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
                acquired = true;
                (bool confirmed, bool checkOk) = await CheckRussianAsync(selected[index], timeout.Token).ConfigureAwait(false);
                if (!checkOk)
                {
                    Interlocked.Increment(ref errors);
                    return;
                }
                if (!confirmed) return;
                string[] genres = await FetchGenresAsync(selected[index].Id, timeout.Token).ConfigureAwait(false);
                results[index] = ToFilm(selected[index], genres);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                Interlocked.Increment(ref errors);
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }
    }

    internal static async Task<(List<Film> Films, bool Ok)> SearchVerifiedAsync(
        string text, int year, int maxVerify, CancellationToken ct)
    {
        (List<ShikiCandidate> rows, bool ok) = await SearchAsync(text, year, ct).ConfigureAwait(false);
        if (!ok) return (new List<Film>(), false);
        if (rows.Count == 0) return (new List<Film>(), true);
        List<Film> films = await VerifyFilmsAsync(rows, maxVerify, ct).ConfigureAwait(false);
        return (films, true);
    }

    internal static async Task<(List<Film> Films, bool Ok, bool HasMore)> SearchVerifiedPageAsync(
        string text, int year, int page, int maxVerify, string? genreId, CancellationToken ct)
    {
        (List<ShikiCandidate> rows, bool ok, bool hasMore) =
            await SearchPageAsync(text, year, page, genreId, ct).ConfigureAwait(false);
        if (!ok) return (new List<Film>(), false, false);
        if (rows.Count == 0) return (new List<Film>(), true, hasMore);
        (List<Film> films, bool verifyOk) = await VerifyFilmsStatusAsync(rows, maxVerify, ct).ConfigureAwait(false);
        return (films, verifyOk, hasMore);
    }

    internal static async Task<(List<Film> Films, bool Ok)> PopularVerifiedAsync(
        bool tv, int limit, int maxVerify, CancellationToken ct)
    {
        (List<ShikiCandidate> rows, bool ok) = await PopularAsync(tv, limit, 0, ct).ConfigureAwait(false);
        if (!ok) return (new List<Film>(), false);
        if (rows.Count == 0) return (new List<Film>(), true);
        List<Film> films = await VerifyFilmsAsync(rows, maxVerify, ct).ConfigureAwait(false);
        return (films, true);
    }

    internal static async Task<(List<Film> Films, bool Ok, bool HasMore)> PopularVerifiedPageAsync(
        bool tv, int limit, int year, int page, string? genreId, CancellationToken ct)
    {
        (List<ShikiCandidate> rows, bool ok, bool hasMore) =
            await PopularPageAsync(tv, limit, year, page, genreId, ct).ConfigureAwait(false);
        if (!ok) return (new List<Film>(), false, false);
        if (rows.Count == 0) return (new List<Film>(), true, hasMore);
        (List<Film> films, bool verifyOk) = await VerifyFilmsStatusAsync(rows, int.MaxValue, ct).ConfigureAwait(false);
        return (films, verifyOk, hasMore);
    }

    internal static async Task EnsureGenresAsync(CancellationToken ct)
    {
        if (GenreIds.Count > 0) return;
        var result = await TryGetJsonAsync(Shiki + "/api/genres?kind=anime", ct).ConfigureAwait(false);
        if (!result.Ok || result.Document == null) return;
        using (JsonDocument document = result.Document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array) return;
            int count = Math.Min(document.RootElement.GetArrayLength(), 200);
            for (int i = 0; i < count; i++)
            {
                JsonElement row = document.RootElement[i];
                if (row.ValueKind != JsonValueKind.Object) continue;
                string id = CatalogText.Str(row, "id");
                if (id.Length == 0) id = CatalogText.Int(row, "id").ToString(CultureInfo.InvariantCulture);
                if (id.Length == 0 || id == "0") continue;
                string russian = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(row, "russian")));
                string name = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(row, "name")));
                foreach (string label in new[] { russian, name })
                {
                    if (label.Length == 0) continue;
                    string key = CatalogText.Fold(label);
                    if (!GenreIds.ContainsKey(key)) GenreIds[key] = id;
                }
            }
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
        GenreCache.Clear();
        GenreIds.Clear();
    }
}
