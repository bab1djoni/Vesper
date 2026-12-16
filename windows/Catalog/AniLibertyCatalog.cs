using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal sealed record LibRelease(
    int Id,
    string Title,
    string Original,
    string Alternative,
    int Year,
    bool Series,
    string Kind,
    int Shiki,
    string Poster,
    string Backdrop,
    string Overview,
    double Rating,
    int EpisodesTotal,
    int LatestOrdinal)
{
    public string[] Genres { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Anime catalog from AniLiberty (aniliberty.top). Every row is verified against the public
/// releases/list endpoint: active voicing member, consecutive episodes, trusted HLS and a wide frame.
/// Playback URLs are checked but never stored in Film.
/// </summary>
internal static class AniLibertyCatalog
{
    internal const string Site = "https://aniliberty.top";
    internal const string Api = Site + "/api/v1/";

    private static readonly Regex VideoHost = new(
        @"\A(?:[a-zA-Z0-9-]+\.)*(?:libria\.fun|aniliberty\.top|anilibria\.top)\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AgeSuffix = new(@"\s+\d{1,2}\+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string ListInclude =
        "id,episodes.ordinal,episodes.release_id,episodes.hls_480,episodes.hls_720,episodes.hls_1080,episodes.preview,members.role,genres";

    private static readonly ConcurrentDictionary<string, string> GenreIds = new(StringComparer.Ordinal);

    internal static bool Allowed(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return false;
        if (!CatalogText.TryProp(row, "is_blocked_by_geo", out _) ||
            !CatalogText.TryProp(row, "is_blocked_by_copyrights", out _))
            return false;
        if (CatalogText.Bool(row, "is_blocked_by_geo", true) ||
            CatalogText.Bool(row, "is_blocked_by_copyrights", true))
            return false;
        JsonElement? age = CatalogText.Object(row, "age_rating");
        if (age.HasValue && CatalogText.Bool(age.Value, "is_adult", false)) return false;
        return true;
    }

    internal static bool VideoAllowed(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > 4096) return false;
        if (!url.StartsWith("https://", StringComparison.Ordinal)) return false;
        if (url.Contains("..", StringComparison.Ordinal) || url.Contains('\\')) return false;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Port != 443 || !string.IsNullOrEmpty(uri.Fragment)) return false;
            if (!VideoHost.IsMatch(uri.Host)) return false;
            string path = uri.AbsolutePath;
            return path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                   !path.Contains("..", StringComparison.Ordinal);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool HasAnyVideo(JsonElement episode)
    {
        return VideoAllowed(CatalogText.Str(episode, "hls_1080")) ||
               VideoAllowed(CatalogText.Str(episode, "hls_720")) ||
               VideoAllowed(CatalogText.Str(episode, "hls_480"));
    }

    private static string PreviewUrl(int releaseId, JsonElement episode)
    {
        JsonElement? preview = CatalogText.Object(episode, "preview");
        if (!preview.HasValue) return string.Empty;
        string path = CatalogText.Str(preview.Value, "preview");
        if (path.Length == 0) path = CatalogText.Str(preview.Value, "src");
        return CatalogText.IsLibertyPreviewPath(releaseId, path) ? Site + path : string.Empty;
    }

    private static string[] ParseGenres(JsonElement row)
    {
        if (!CatalogText.TryProp(row, "genres", out JsonElement genres) || genres.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        List<string> list = new();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        int count = Math.Min(genres.GetArrayLength(), 40);
        for (int i = 0; i < count; i++)
        {
            JsonElement genre = genres[i];
            if (genre.ValueKind != JsonValueKind.Object) continue;
            string name = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(genre, "name")));
            if (name.Length == 0 || name.Length > 60 || name.Contains("://", StringComparison.Ordinal)) continue;
            if (!seen.Add(name)) continue;
            list.Add(name);
            if (list.Count >= 12) break;
        }
        return list.Count == 0 ? Array.Empty<string>() : list.ToArray();
    }

    private static LibRelease? ParseRelease(JsonElement row)
    {
        if (!Allowed(row)) return null;
        int id = CatalogText.Int(row, "id");
        if (id <= 0 || id > 99_999_999) return null;
        string kind = CatalogText.Str(CatalogText.Object(row, "type"), "value");
        if (kind is not ("TV" or "ONA" or "OVA" or "MOVIE")) return null;
        int year = CatalogText.Int(row, "year");
        if (year < 1900 || year > 2100) return null;

        JsonElement? name = CatalogText.Object(row, "name");
        string title = CatalogText.Clean(CatalogText.HtmlDecode(CatalogText.Str(name, "main")));
        title = AgeSuffix.Replace(title, string.Empty).Trim();
        if (title.Length == 0 || title.Length > 180 || title.Contains("://", StringComparison.Ordinal)) return null;
        string original = CatalogText.Clean(CatalogText.Str(name, "english"));
        if (original.Length == 0 || original.Length > 180 || original.Contains("://", StringComparison.Ordinal)) original = string.Empty;
        if (string.Equals(CatalogText.Normalized(original), CatalogText.Normalized(title), StringComparison.Ordinal)) original = string.Empty;
        string alternative = CatalogText.Clean(CatalogText.Str(name, "alternative"));
        if (alternative.Length == 0 || alternative.Length > 180 || alternative.Contains("://", StringComparison.Ordinal)) alternative = string.Empty;

        int shiki = 0;
        JsonElement? shikiObj = CatalogText.Object(row, "shikimori");
        if (shikiObj.HasValue)
        {
            int value = CatalogText.Int(shikiObj.Value, "id");
            if (value is > 0 and <= 99_999_999) shiki = value;
        }

        string poster = string.Empty;
        JsonElement? posterObj = CatalogText.Object(row, "poster");
        if (posterObj.HasValue)
        {
            string path = CatalogText.Str(posterObj.Value, "preview");
            if (path.Length == 0) path = CatalogText.Str(posterObj.Value, "src");
            if (CatalogText.IsLibertyPosterPath(id, path)) poster = Site + path;
        }
        if (poster.Length == 0) return null;

        string backdrop = string.Empty;
        int latestOrdinal = 0;
        JsonElement? latest = CatalogText.Object(row, "latest_episode");
        if (latest.HasValue && CatalogText.Int(latest.Value, "release_id") == id)
        {
            backdrop = PreviewUrl(id, latest.Value);
            latestOrdinal = CatalogText.Int(latest.Value, "ordinal");
        }

        double rating = 0;
        if (shikiObj.HasValue)
        {
            double value = CatalogText.Dbl(shikiObj.Value, "rating");
            if (value > 0) rating = value;
        }
        if (rating <= 0)
        {
            JsonElement? mal = CatalogText.Object(row, "mal");
            if (mal.HasValue)
            {
                double value = CatalogText.Dbl(mal.Value, "rating");
                if (value > 0) rating = value;
            }
        }
        if (rating <= 0)
        {
            JsonElement? ratingObj = CatalogText.Object(row, "rating");
            if (ratingObj.HasValue)
            {
                double value = CatalogText.Dbl(ratingObj.Value, "average");
                if (value > 0) rating = value;
            }
        }

        int episodesTotal = CatalogText.Int(row, "episodes_total");
        if (episodesTotal < 0 || episodesTotal > 9999) episodesTotal = 0;

        return new LibRelease(
            id,
            title,
            original,
            alternative,
            year,
            kind != "MOVIE",
            kind,
            shiki,
            poster,
            backdrop,
            CatalogText.Overview(CatalogText.Str(row, "description")),
            CatalogText.ClampRating(rating),
            episodesTotal,
            latestOrdinal)
        {
            Genres = ParseGenres(row)
        };
    }

    private static bool TryGetRows(JsonDocument document, out JsonElement rows)
    {
        rows = default;
        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            rows = document.RootElement;
            return true;
        }
        if (document.RootElement.ValueKind == JsonValueKind.Object &&
            CatalogText.TryProp(document.RootElement, "data", out rows) &&
            rows.ValueKind == JsonValueKind.Array)
            return true;
        rows = default;
        return false;
    }

    private static bool ReadHasMore(JsonDocument document, int page, int rowsLength)
    {
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            JsonElement? meta = CatalogText.Object(document.RootElement, "meta");
            if (meta.HasValue)
            {
                JsonElement? pagination = CatalogText.Object(meta.Value, "pagination");
                if (pagination.HasValue)
                {
                    int current = CatalogText.Int(pagination.Value, "current_page");
                    int total = CatalogText.Int(pagination.Value, "total_pages");
                    if (total > 0)
                        return current > 0 ? current < total : page < total;
                    JsonElement? links = CatalogText.Object(pagination.Value, "links");
                    if (links.HasValue && CatalogText.Str(links.Value, "next").Length > 0) return true;
                    return false;
                }
            }
        }
        return rowsLength > 0;
    }

    private static async Task<(List<LibRelease> Rows, bool Ok, bool HasMore)> FetchRowsPageAsync(
        string url, Func<LibRelease, bool>? filter, int limit, int page, bool detectPaging, CancellationToken ct)
    {
        string raw;
        try
        {
            raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<LibRelease>(), false, false);
        }
        try
        {
            using JsonDocument document = JsonDocument.Parse(raw);
            if (!TryGetRows(document, out JsonElement rows)) return (new List<LibRelease>(), false, false);
            List<LibRelease> output = new();
            HashSet<int> seen = new();
            int rowsLength = rows.GetArrayLength();
            int count = Math.Min(rowsLength, 120);
            for (int i = 0; i < count && output.Count < limit; i++)
            {
                LibRelease? release = ParseRelease(rows[i]);
                if (release == null || !seen.Add(release.Id)) continue;
                if (filter != null && !filter(release)) continue;
                output.Add(release);
            }
            bool hasMore = detectPaging && ReadHasMore(document, page, rowsLength);
            return (output, true, hasMore);
        }
        catch (Exception)
        {
            return (new List<LibRelease>(), false, false);
        }
    }

    private static async Task<(List<LibRelease> Rows, bool Ok)> FetchRowsAsync(
        string url, Func<LibRelease, bool>? filter, int limit, CancellationToken ct)
    {
        (List<LibRelease> rows, bool ok, _) = await FetchRowsPageAsync(url, filter, limit, 1, false, ct).ConfigureAwait(false);
        return (rows, ok);
    }

    private static bool Enough(bool series, int episodes) => series ? episodes >= 2 : episodes == 1;

    private static int VerifiedEpisodesCount(int releaseId, JsonElement release, out string backdrop)
    {
        backdrop = string.Empty;
        bool voiced = false;
        if (CatalogText.TryProp(release, "members", out JsonElement members) && members.ValueKind == JsonValueKind.Array)
        {
            int limit = Math.Min(members.GetArrayLength(), 200);
            for (int i = 0; i < limit; i++)
            {
                JsonElement member = members[i];
                if (member.ValueKind != JsonValueKind.Object) continue;
                if (CatalogText.Str(CatalogText.Object(member, "role"), "value") == "voicing")
                {
                    voiced = true;
                    break;
                }
            }
        }
        if (!voiced) return 0;
        if (!CatalogText.TryProp(release, "episodes", out JsonElement episodes) ||
            episodes.ValueKind != JsonValueKind.Array)
            return 0;
        int length = episodes.GetArrayLength();
        if (length < 1 || length > 9999) return 0;
        bool[] seen = new bool[length + 1];
        string preview = string.Empty;
        int previewOrdinal = 0;
        for (int i = 0; i < length; i++)
        {
            JsonElement episode = episodes[i];
            if (episode.ValueKind != JsonValueKind.Object) return 0;
            if (CatalogText.Int(episode, "release_id") != releaseId) return 0;
            int number = CatalogText.Int(episode, "ordinal");
            double exact = CatalogText.Dbl(episode, "ordinal", -1);
            if (number < 1 || number > length || seen[number] || exact != number) return 0;
            seen[number] = true;
            if (!HasAnyVideo(episode)) return 0;
            string frame = PreviewUrl(releaseId, episode);
            if (frame.Length > 0 && (preview.Length == 0 || number > previewOrdinal))
            {
                preview = frame;
                previewOrdinal = number;
            }
        }
        backdrop = preview;
        return length;
    }

    private static Film ToFilm(LibRelease release, int episodes, string backdrop)
    {
        string frame = backdrop.Length > 0 ? backdrop : release.Backdrop;
        if (frame.Length == 0) frame = release.Poster;
        string id = release.Series && release.Shiki > 0
            ? "anime-" + release.Shiki.ToString(CultureInfo.InvariantCulture)
            : "anime-lib-" + release.Id.ToString(CultureInfo.InvariantCulture);
        int season = release.Series ? CatalogText.SeasonOf(release.Title + " " + release.Original) : 0;
        string[] genres = release.Genres.Length > 0 ? release.Genres : new[] { "Аниме" };
        return new Film(
            id,
            release.Title,
            release.Original,
            release.Year,
            release.Series,
            true,
            release.Poster,
            frame,
            release.Overview,
            release.Rating,
            release.Series ? episodes : 1,
            season,
            release.Shiki,
            release.Id)
        {
            Genres = genres
        };
    }

    internal static async Task<(List<Film> Films, bool Ok)> VerifyAsync(IReadOnlyList<LibRelease> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return (new List<Film>(), true);
        List<Film> films = new();
        bool allOk = true;
        for (int offset = 0; offset < rows.Count; offset += 50)
        {
            List<LibRelease> selected = rows.Skip(offset).Take(50).ToList();
            string ids = string.Join(",", selected.Select(row => row.Id.ToString(CultureInfo.InvariantCulture)));
            string url = Api + "anime/releases/list?ids=" + ids + "&include=" + ListInclude;
            string raw;
            try
            {
                raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return (films, false);
            }
            try
            {
                using JsonDocument document = JsonDocument.Parse(raw);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !CatalogText.TryProp(document.RootElement, "data", out JsonElement data) ||
                    data.ValueKind != JsonValueKind.Array)
                    return (films, false);
                Dictionary<int, JsonElement> byId = new();
                int count = Math.Min(data.GetArrayLength(), 100);
                for (int i = 0; i < count; i++)
                {
                    JsonElement item = data[i];
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    int id = CatalogText.Int(item, "id");
                    if (id > 0) byId[id] = item;
                }
                foreach (LibRelease row in selected)
                {
                    if (!byId.TryGetValue(row.Id, out JsonElement release)) continue;
                    int episodes = VerifiedEpisodesCount(row.Id, release, out string backdrop);
                    if (!Enough(row.Series, episodes)) continue;
                    string[] verifiedGenres = ParseGenres(release);
                    LibRelease effective = verifiedGenres.Length > 0 ? row with { Genres = verifiedGenres } : row;
                    films.Add(ToFilm(effective, episodes, backdrop));
                }
            }
            catch (Exception)
            {
                return (films, false);
            }
        }
        return (films, allOk);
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
        (List<LibRelease> rows, bool ok, bool hasMore) =
            await FetchRowsPageAsync(url, release => movies ? !release.Series : release.Series, safeLimit, page, true, ct)
                .ConfigureAwait(false);
        if (!ok) return (new List<Film>(), false, false);
        (List<Film> films, bool verifiedOk) = await VerifyAsync(rows, ct).ConfigureAwait(false);
        return (films, verifiedOk, hasMore);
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
        string raw;
        try
        {
            raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<Film>(), false, false);
        }
        List<LibRelease> candidates = new();
        bool hasMore = false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(raw);
            if (!TryGetRows(document, out JsonElement rows)) return (new List<Film>(), false, false);
            int rowsLength = rows.GetArrayLength();
            hasMore = ReadHasMore(document, page, rowsLength);
            HashSet<int> seen = new();
            int count = Math.Min(rowsLength, 120);
            for (int i = 0; i < count; i++)
            {
                JsonElement row = rows[i];
                LibRelease? release = ParseRelease(row);
                if (release == null || !release.Series || !seen.Add(release.Id)) continue;
                JsonElement? latest = CatalogText.Object(row, "latest_episode");
                if (!latest.HasValue) continue;
                if (CatalogText.Int(latest.Value, "release_id") != release.Id) continue;
                int ordinal = CatalogText.Int(latest.Value, "ordinal");
                if (ordinal < 2 || ordinal > 9999) continue;
                if (!HasAnyVideo(latest.Value)) continue;
                string frame = PreviewUrl(release.Id, latest.Value);
                candidates.Add(release with
                {
                    LatestOrdinal = ordinal,
                    Backdrop = frame.Length > 0 ? frame : release.Backdrop
                });
            }
        }
        catch (Exception)
        {
            return (new List<Film>(), false, false);
        }
        if (candidates.Count == 0) return (new List<Film>(), true, hasMore);
        (List<Film> films, bool verified) = await VerifyAsync(candidates, ct).ConfigureAwait(false);
        if (!verified && films.Count == 0) return (new List<Film>(), false, hasMore);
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
        IReadOnlyList<string> tokens = CatalogText.Tokens(query);
        string url = Api + "app/search/releases?query=" + Uri.EscapeDataString(query);
        (List<LibRelease> rows, bool ok, _) = await FetchRowsPageAsync(url, release =>
        {
            if (year > 0 && release.Year != year) return false;
            string haystack = CatalogText.Normalized(release.Title + " " + release.Original + " " + release.Alternative);
            return CatalogText.ContainsAll(haystack, tokens);
        }, 50, 1, false, ct).ConfigureAwait(false);
        if (!ok) return (new List<Film>(), false, false);
        (List<Film> films, bool verified) = await VerifyAsync(rows, ct).ConfigureAwait(false);
        return (films, verified, false);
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
