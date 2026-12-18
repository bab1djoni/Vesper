using System.Text.RegularExpressions;

namespace Vesper;

internal abstract class AnimeSiteProvider(string site, Func<string, CancellationToken, Task<string>>? reader)
{
    private readonly AnimeCache cache = new();
    private static readonly Regex SeasonSuffix = new(
        @"(?i)(?:\s+|[(\[])\s*(?:сезон\s+([0-9]{1,2})|([0-9]{1,2})(?:-й|st|nd|rd|th)?\s+(?:сезон|season))\s*[\])]?$");

    internal void Clear() => cache.Clear();

    protected async Task<string> GetAsync(string url, CancellationToken ct, string? userAgent = null)
    {
        ct.ThrowIfCancellationRequested();
        if (reader != null) return await reader(url, ct).ConfigureAwait(false);
        var answer = await AnimeHttp.SendAsync(HttpMethod.Get, url, null, "*/*", 2 * 1024 * 1024, ct, userAgent)
            .ConfigureAwait(false);
        return answer.Status switch
        {
            200 => answer.Body,
            404 or 410 => "",
            _ => throw new IOException("Сервис не отвечает")
        };
    }

    protected static string? Unique(IEnumerable<string> values)
    {
        var found = values.Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    protected static string Text(HtmlNode? element) => AnimeText.Clean(element?.Text());
    protected static string Heading(HtmlDocument page, string tag) =>
        Text(page.Elements.FirstOrDefault(e => e.Tag == tag));

    protected static IEnumerable<(int Height, string Url)> ReadVariants(string playlist)
    {
        var lines = playlist.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || lines[0] != "#EXTM3U") yield break;
        for (int i = 1; i < lines.Length; i++)
        {
            if (!lines[i - 1].StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            var size = Regex.Match(lines[i - 1], @"RESOLUTION=[0-9]+x([1-9][0-9]{2,3})(?:,|$)");
            if (size.Success) yield return (int.Parse(size.Groups[1].Value), lines[i]);
        }
    }

    protected abstract bool MatchesCard(HtmlNode link, Film film);
    protected abstract Task<IReadOnlyList<StreamOption>> ResolvePageAsync(
        HtmlDocument page, Film film, int episode, CancellationToken ct);

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(Film film, int episode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string title = AnimeText.Clean(film.Title);
        if (film.Year < 1900 || title.Length is 0 or > 180) return [];
        if (film.Series && SeasonSuffix.Match(title) is { Success: true } suffix)
        {
            int season = int.Parse(suffix.Groups[1].Success ? suffix.Groups[1].Value : suffix.Groups[2].Value);
            if (season < 1 || film.Season > 1 && film.Season != season) return [];
            title = title[..suffix.Index].TrimEnd(' ', ':', '-');
            film = film with { Title = title, Season = season };
        }
        if (AnimeText.Normalized(title).Length == 0) return [];
        string key = $"{film.Id}|{title}|{film.Original}|{film.Year}|{film.Season}|{episode}";
        if (cache.TryGet(key, out var saved)) return saved;

        string search = site + "/index.php?do=search&subaction=search&story=" + AnimeText.EscapeQuery(title);
        var results = HtmlDocument.Parse(await GetAsync(search, ct).ConfigureAwait(false));
        string? path = Unique(results.Elements
            .Where(e => e.Tag == "a" && MatchesCard(e, film))
            .Select(e => e.Attr("href"))
            .Select(h => h.StartsWith(site + "/", StringComparison.Ordinal) ? h[site.Length..] : h)
            .Where(h => Regex.IsMatch(h, @"\A/(?:anime/)?[0-9]{1,9}-[a-z0-9_-]{1,220}\.html\z")));
        if (path == null) return [];
        var page = HtmlDocument.Parse(await GetAsync(site + path, ct).ConfigureAwait(false));
        if (!MatchesTitle(Heading(page, "h1"), film)) return [];
        var options = await ResolvePageAsync(page, film, episode, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        cache.Set(key, options);
        return options;
    }

    protected static bool MatchesTitle(string value, Film film)
    {
        string name = AnimeText.Normalized(value);
        string title = AnimeText.Normalized(film.Title);
        return name == title || film.Season > 1 && name == $"{title} {film.Season}";
    }
}
