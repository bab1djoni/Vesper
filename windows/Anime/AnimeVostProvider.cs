using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Resolves one public AnimeVost film or episode on demand. No playback links enter Film.</summary>
internal sealed class AnimeVostProvider
{
    internal const string Api = "https://api.animevost.org/v1";
    internal const string StudioName = "AnimeVost";
    private const string Cdn = "video.animetop.info";
    internal const int MaxBody = 512 * 1024;
    private const int MaxEntries = 2500;
    private const int MaxForm = 4096;

    private static readonly Regex Episode = new(
        @"\A0*([0-9]{1,5}) +серия\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string FilePattern = @"/(?:720/)?[1-9][0-9]{0,11}\.mp4";
    private static readonly Regex Canonical = new(
        @"\Ahttps://" + Regex.Escape(Cdn) + FilePattern + @"\z", RegexOptions.Compiled);
    private static readonly Regex Remote = new(
        @"\A(?i:https?://" + Regex.Escape(Cdn) + @")(/(?:720/)?[1-9][0-9]{0,11}\.mp4)\z",
        RegexOptions.Compiled);

    private readonly Func<string, string, CancellationToken, Task<string>> post;
    private readonly AnimeCache cache = new();

    internal AnimeVostProvider()
        : this(DefaultPostAsync)
    {
    }

    internal AnimeVostProvider(Func<string, string, CancellationToken, Task<string>> post)
    {
        this.post = post ?? throw new ArgumentNullException(nameof(post));
    }

    internal void Clear()
    {
        cache.Clear();
    }

    private static async Task<string> DefaultPostAsync(string path, string form, CancellationToken ct)
    {
        if (!(path == "/search" || path == "/playlist") || form == null || form.Length > MaxForm)
            throw new IOException("Некорректный запрос");
        foreach (char c in form)
            if (c < 0x20 || c == 0x7f)
                throw new IOException("Некорректный запрос");
        try
        {
            AnimeHttpAnswer answer = await AnimeHttp.SendAsync(
                HttpMethod.Post, Api + path, form, "application/json", MaxBody, ct).ConfigureAwait(false);
            if (answer.Status == 200) return answer.Body;
            // The live search endpoint answers 404 with a JSON "not found" body.
            if (answer.Status == 404 && path == "/search" &&
                answer.Body.TrimStart().StartsWith("{", StringComparison.Ordinal))
                return answer.Body;
            throw new IOException("HTTP " + answer.Status);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (IOException bad)
        {
            throw new IOException("AnimeVost не отвечает", bad);
        }
    }

    internal static bool VideoAllowed(string? url)
    {
        return url != null && url.Length <= 256 && Canonical.IsMatch(url);
    }

    /// <summary>The public API still returns HTTP CDN links. Upgrade only the known host and exact MP4 path.</summary>
    internal static string SecureUrl(string? raw)
    {
        if (raw == null || raw.Length > 300) return string.Empty;
        Match match = Remote.Match(raw);
        if (!match.Success) return string.Empty;
        return "https://" + Cdn + match.Groups[1].Value;
    }

    private static string Clean(string? value)
    {
        return value == null ? string.Empty : value.Replace('\u00a0', ' ').Trim();
    }

    private static int EpisodeNumber(string? name)
    {
        string value = Clean(name);
        if (value.Length == 0 || value.Length > 40) return 0;
        Match match = Episode.Match(value);
        if (!match.Success) return 0;
        if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                out int episode))
            return 0;
        return episode >= 1 && episode <= 99999 ? episode : 0;
    }

    private static bool IsFilm(string? name)
    {
        return string.Equals("Фильм", Clean(name), StringComparison.OrdinalIgnoreCase);
    }

    private static void Add(
        List<StreamOption> output,
        HashSet<string> seen,
        JsonElement row,
        string field,
        int height)
    {
        if (!AnimeText.TryGetProperty(row, field, out JsonElement value) ||
            value.ValueKind != JsonValueKind.String)
            return;
        string url = SecureUrl(value.GetString());
        if (url.Length == 0 || !seen.Add(url)) return;
        output.Add(new StreamOption(height + "p", url, height, StudioName));
    }

    private static IReadOnlyList<StreamOption> Links(JsonElement row)
    {
        List<StreamOption> found = new(2);
        HashSet<string> seen = new(StringComparer.Ordinal);
        Add(found, seen, row, "hd", 720);
        Add(found, seen, row, "std", 480);
        if (found.Count == 0) return Array.Empty<StreamOption>();
        found.Sort((a, b) => b.Height.CompareTo(a.Height));
        return found.ToArray();
    }

    internal static IReadOnlyList<StreamOption> Options(bool series, int episode, string? body)
    {
        if (series ? episode < 1 || episode > 99999 : episode != 0)
            return Array.Empty<StreamOption>();
        if (body == null || body.Length > MaxBody) return Array.Empty<StreamOption>();
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return Array.Empty<StreamOption>();
            if (document.RootElement.GetArrayLength() > MaxEntries)
                return Array.Empty<StreamOption>();
            JsonElement? match = null;
            foreach (JsonElement item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!AnimeText.TryGetProperty(item, "name", out JsonElement nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String)
                    continue;
                string name = nameElement.GetString() ?? string.Empty;
                bool wanted = series ? EpisodeNumber(name) == episode : IsFilm(name);
                if (!wanted) continue;
                if (match != null) return Array.Empty<StreamOption>();
                match = item;
            }
            return match.HasValue ? Links(match.Value) : Array.Empty<StreamOption>();
        }
        catch (JsonException)
        {
            return Array.Empty<StreamOption>();
        }
    }

    internal static IReadOnlyList<StreamOption> Options(int episode, string? body)
    {
        return Options(true, episode, body);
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
        string title = film.Title ?? string.Empty;
        if (title.Trim().Length == 0 || title.Length > 180 || film.Year < 1900 || film.Year > 2100)
            return Array.Empty<StreamOption>();

        string original = AnimeText.OriginalOf(film);
        string cacheKey = string.Join("\u001f",
            "animevost",
            title,
            original,
            film.Year.ToString(CultureInfo.InvariantCulture),
            film.Series ? "series" : "movie",
            film.Season.ToString(CultureInfo.InvariantCulture),
            episode.ToString(CultureInfo.InvariantCulture));
        if (cache.TryGet(cacheKey, out IReadOnlyList<StreamOption> cached)) return cached;

        int id;
        try
        {
            id = await AnimeVostSearch.FindAsync(film, post, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return Array.Empty<StreamOption>();
        }
        if (id <= 0) return Array.Empty<StreamOption>();
        string body = await post("/playlist", "id=" + id.ToString(CultureInfo.InvariantCulture), ct)
            .ConfigureAwait(false);
        if (body == null || body.Length > MaxBody) return Array.Empty<StreamOption>();
        IReadOnlyList<StreamOption> found = Options(film.Series, episode, body);
        if (found.Count == 0) return Array.Empty<StreamOption>();
        cache.Set(cacheKey, found);
        return found;
    }
}
