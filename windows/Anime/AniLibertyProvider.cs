using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Resolves a public, available AniLiberty film or episode on demand.</summary>
internal sealed class AniLibertyProvider
{
    internal const string Site = "https://aniliberty.top";
    internal const string Api = Site + "/api/v1/";
    internal const string StudioName = "AniLiberty";

    private static readonly Regex HostPattern = new(
        @"\A(?:[a-zA-Z0-9-]+\.)*(?:libria\.fun|aniliberty\.top|anilibria\.top)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SeriesKind = new(
        @"\A(?:TV|ONA|OVA)\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Func<string, CancellationToken, Task<string>> get;
    private readonly AnimeCache cache = new();

    internal AniLibertyProvider()
        : this(DefaultGetAsync)
    {
    }

    internal AniLibertyProvider(Func<string, CancellationToken, Task<string>> get)
    {
        this.get = get ?? throw new ArgumentNullException(nameof(get));
    }

    internal void Clear()
    {
        cache.Clear();
    }

    private static async Task<string> DefaultGetAsync(string path, CancellationToken ct)
    {
        try
        {
            AnimeHttpAnswer answer = await AnimeHttp.SendAsync(
                HttpMethod.Get, Api + path, null, "application/json", 4 * 1024 * 1024, ct)
                .ConfigureAwait(false);
            if (answer.Status != 200) throw new IOException("HTTP " + answer.Status);
            return answer.Body;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException bad)
        {
            throw new IOException("AniLiberty не отвечает", bad);
        }
    }

    internal static bool Allowed(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return false;
        JsonElement? age = AnimeText.Object(row, "age_rating");
        return AnimeText.Has(row, "is_blocked_by_geo") &&
               AnimeText.Has(row, "is_blocked_by_copyrights") &&
               !AnimeText.Bool(row, "is_blocked_by_geo", true) &&
               !AnimeText.Bool(row, "is_blocked_by_copyrights", true) &&
               (age == null || !AnimeText.Bool(age, "is_adult", false));
    }

    internal static bool Same(Film film, JsonElement row)
    {
        if (film == null || row.ValueKind != JsonValueKind.Object) return false;
        int id = AnimeText.Int(row, "id", 0);
        string kind = AnimeText.Str(AnimeText.Object(row, "type"), "value");
        if (id <= 0 || !Allowed(row) || AnimeText.Int(row, "year", 0) != film.Year) return false;
        bool kindMatches = film.Series ? SeriesKind.IsMatch(kind) : string.Equals(kind, "MOVIE", StringComparison.Ordinal);
        if (!kindMatches) return false;

        int own = film.Liberty;
        if (own > 0) return id == own;
        int expected = film.Shiki;
        if (expected <= 0) return false;
        JsonElement? shiki = AnimeText.Object(row, "shikimori");
        if (shiki.HasValue && AnimeText.Int(shiki, "id", 0) > 0)
            return AnimeText.Int(shiki, "id", 0) == expected;
        JsonElement? mal = AnimeText.Object(row, "mal");
        return mal.HasValue &&
               AnimeText.Int(mal, "id", 0) == expected &&
               string.Equals(
                   AnimeText.Normalized(film.Title),
                   AnimeText.Normalized(AnimeText.Str(AnimeText.Object(row, "name"), "main")),
                   StringComparison.Ordinal);
    }

    /// <summary>HTTPS HLS on an AniLiberty-owned host; query strings are part of the live CDN URLs.</summary>
    internal static bool VideoAllowed(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > 4096) return false;
        if (!url.StartsWith("https://", StringComparison.Ordinal)) return false;
        foreach (char c in url)
            if (c <= 0x20 || c == 0x7f || c == '\\' || c == '#')
                return false;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
            if (!string.Equals(uri.Scheme, "https", StringComparison.Ordinal)) return false;
            int authorityEnd = url.IndexOfAny(new[] { '/', '?', '#' }, "https://".Length);
            string authority = authorityEnd < 0
                ? url.Substring("https://".Length)
                : url.Substring("https://".Length, authorityEnd - "https://".Length);
            if (authority.Length == 0 || authority.Contains('@') || authority.Contains(':')) return false;
            if (uri.UserInfo.Length != 0 || uri.Port != 443) return false;
            string host = uri.Host;
            if (string.IsNullOrEmpty(host) || !HostPattern.IsMatch(host)) return false;
            if (!string.Equals(authority, host, StringComparison.OrdinalIgnoreCase)) return false;
            int pathStart = "https://".Length + authority.Length;
            int pathEnd = url.IndexOfAny(new[] { '?', '#' }, pathStart);
            string rawPath = pathEnd < 0 ? url[pathStart..] : url[pathStart..pathEnd];
            if (rawPath.Length == 0) return false;
            string decodedPath = Uri.UnescapeDataString(rawPath);
            if (!decodedPath.EndsWith(".m3u8", StringComparison.Ordinal)) return false;
            if (decodedPath.Contains("..", StringComparison.Ordinal) ||
                decodedPath.Contains('\\') ||
                decodedPath.Contains('\0'))
                return false;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static IReadOnlyList<StreamOption> Quality(JsonElement episode)
    {
        List<StreamOption> result = new(3);
        foreach (int height in new[] { 1080, 720, 480 })
        {
            string url = AnimeText.Str(episode, "hls_" + height.ToString(CultureInfo.InvariantCulture));
            if (VideoAllowed(url))
                result.Add(new StreamOption(height + "p", url, height, StudioName));
        }
        return result.ToArray();
    }

    internal static IReadOnlyList<StreamOption> EpisodeOptions(Film film, int episode, JsonElement data)
    {
        if (film == null || data.ValueKind != JsonValueKind.Object || !Same(film, data))
            return Array.Empty<StreamOption>();
        if (!AnimeText.TryGetProperty(data, "episodes", out JsonElement episodes) ||
            episodes.ValueKind != JsonValueKind.Array)
            return Array.Empty<StreamOption>();
        int dataId = AnimeText.Int(data, "id", 0);
        double wanted = Math.Max(1, episode);
        IReadOnlyList<StreamOption>? found = null;
        foreach (JsonElement row in episodes.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) continue;
            if (AnimeText.Int(row, "release_id", 0) != dataId) continue;
            if (AnimeText.Double(row, "ordinal", -1) != wanted) continue;
            if (found != null) return Array.Empty<StreamOption>();
            found = Quality(row);
        }
        return found ?? Array.Empty<StreamOption>();
    }

    internal static IReadOnlyList<StreamOption> Quality(Film film, int episode, JsonElement data)
    {
        return EpisodeOptions(film, episode, data);
    }

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(Film film, int episode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film == null || !film.Anime) return Array.Empty<StreamOption>();
        if (film.Series)
        {
            if (episode < 1 || episode > 99999) return Array.Empty<StreamOption>();
        }
        else if (episode != 0)
        {
            return Array.Empty<StreamOption>();
        }
        if (film.Liberty <= 0)
        {
            string title = AnimeText.Clean(film.Title);
            if (title.Length == 0 || title.Length > 180) return Array.Empty<StreamOption>();
        }

        string cacheKey = string.Join("\u001f",
            "aniliberty",
            film.Title ?? string.Empty,
            film.Year.ToString(CultureInfo.InvariantCulture),
            film.Series ? "series" : "movie",
            film.Liberty.ToString(CultureInfo.InvariantCulture),
            film.Shiki.ToString(CultureInfo.InvariantCulture),
            episode.ToString(CultureInfo.InvariantCulture));
        if (cache.TryGet(cacheKey, out IReadOnlyList<StreamOption> cached)) return cached;

        int release = film.Liberty;
        if (release <= 0)
        {
            string query = AnimeText.EscapeQuery(film.Title ?? string.Empty);
            string body = await get("app/search/releases?query=" + query, ct).ConfigureAwait(false);
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    return Array.Empty<StreamOption>();
                foreach (JsonElement row in document.RootElement.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (row.ValueKind != JsonValueKind.Object || !Same(film, row)) continue;
                    int id = AnimeText.Int(row, "id", 0);
                    if (release != 0 && release != id) return Array.Empty<StreamOption>();
                    release = id;
                }
            }
            catch (JsonException)
            {
                return Array.Empty<StreamOption>();
            }
        }
        if (release <= 0) return Array.Empty<StreamOption>();

        string dataBody = await get(
            "anime/releases/" + release.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        try
        {
            using JsonDocument document = JsonDocument.Parse(dataBody);
            JsonElement data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object) return Array.Empty<StreamOption>();
            if (AnimeText.Int(data, "id", 0) != release) return Array.Empty<StreamOption>();
            IReadOnlyList<StreamOption> options = EpisodeOptions(film, episode, data);
            if (options.Count == 0) return Array.Empty<StreamOption>();
            if (options is StreamOption[] array) options = Array.AsReadOnly(array);
            cache.Set(cacheKey, options);
            return options;
        }
        catch (JsonException)
        {
            return Array.Empty<StreamOption>();
        }
    }
}
