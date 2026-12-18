using System.Text.RegularExpressions;

namespace Vesper;

internal sealed class AniMediaProvider(Func<string, CancellationToken, Task<string>>? reader = null)
    : AnimeSiteProvider("https://amd.online", reader)
{
    protected override bool MatchesCard(HtmlNode link, Film film) =>
        link.HasClass("poster__link") && MatchesTitle(Text(link.FirstDescendant("h3")), film);

    protected override async Task<IReadOnlyList<StreamOption>> ResolvePageAsync(
        HtmlDocument page, Film film, int episode, CancellationToken ct)
    {
        var meta = page.Elements.FirstOrDefault(e => e.HasClass("amd-meta"));
        if (meta == null || !meta.Children.Any(e => e.Attr("href") == $"https://amd.online/anime/god/{film.Year}/")
            || meta.Children.Any(e => Text(e).Contains("фильм", StringComparison.OrdinalIgnoreCase))) return [];
        var season = Regex.Match(Heading(page, "title"), @"\(([0-9]{1,2}) сезон\)");
        if (!season.Success && film.Season > 1 &&
            !AnimeText.Normalized(Heading(page, "h1")).EndsWith($" {film.Season}")) return [];
        if (season.Success && int.Parse(season.Groups[1].Value) != Math.Max(1, film.Season))
        {
            string original = AnimeText.Normalized(film.Original);
            if (film.Season > 1 || original.Length == 0 ||
                AnimeText.Normalized(Text(page.Elements.FirstOrDefault(e => e.HasClass("amd-sub")))) != original)
                return [];
        }

        string? frame = Unique(page.Elements.Where(e => e.Tag == "a" && e.Attr("data-vid") == episode.ToString())
            .Select(e => e.Attr("data-vlnk"))
            .Where(s => Regex.IsMatch(s, @"\Ahttps://aser\.pro/vod/[0-9]{1,10}\z")));
        if (frame == null) return [];
        string id = frame.Split('/')[^1];
        string body = (await GetAsync(frame, ct).ConfigureAwait(false)).Replace(@"\/", "/");
        string? master = Unique(Regex.Matches(body,
            $@"""(https://a[0-9]+\.aser\.pro/content/stream/[A-Za-z0-9_-]+/0*{episode}_{id}/hls/index\.m3u8)""")
            .Select(m => m.Groups[1].Value));
        if (master == null) return [];
        string playlist = await GetAsync(master, ct).ConfigureAwait(false);
        List<StreamOption> options = [];
        foreach (var (height, file) in ReadVariants(playlist))
        {
            if (file != $"{height}/index.m3u8" && file != $"./{height}/index.m3u8") continue;
            var url = new Uri(new Uri(master), file);
            options.Add(new("AniMedia", url.AbsoluteUri, height, "AniMedia"));
        }
        return options.DistinctBy(o => o.Height).OrderByDescending(o => o.Height).ToArray();
    }
}
