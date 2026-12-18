using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal sealed class SameBandProvider(Func<string, CancellationToken, Task<string>>? reader = null)
    : AnimeSiteProvider(Site, reader)
{
    private const string Site = "https://sameband.studio";

    protected override bool MatchesCard(HtmlNode link, Film film) =>
        link.HasClass("info") && Text(link).Contains($"Аниме, {film.Year} г.") &&
        MatchesTitle(Text(link.Children.FirstOrDefault(e => e.HasClass("info-title"))), film);

    protected override async Task<IReadOnlyList<StreamOption>> ResolvePageAsync(
        HtmlDocument page, Film film, int episode, CancellationToken ct)
    {
        if (film.Season > 1 && !AnimeText.Normalized(Heading(page, "h1")).EndsWith($" {film.Season}"))
            return [];
        var info = page.Elements.FirstOrDefault(e => e.HasClass("first-info"));
        if (info == null || !info.Children.Any(e => Text(e) == film.Year.ToString()) ||
            !info.Children.Any(e => Text(e) == "Аниме")) return [];
        var voice = page.Elements.FirstOrDefault(e => e.Tag == "strong" && Text(e) == "Озвучка:");
        if (Text(voice?.Parent?.NextElementSibling()) != "Дубляж") return [];
        string? frame = Unique(page.Elements.Where(e => e.Tag == "iframe")
            .Select(e => e.Attr("src")).Where(s => Regex.IsMatch(s, @"\A/v/play/[a-zA-Z0-9_()-]{1,200}\.html\z")));
        if (frame == null) return [];
        string body = await GetAsync(Site + frame, ct).ConfigureAwait(false);
        var list = Unique(Regex.Matches(body, @"\bfile\s*:\s*""(/v/list/[a-zA-Z0-9_ ()-]{1,200}_list\.txt)""")
            .Select(m => m.Groups[1].Value));
        if (list == null) return [];
        string json = await GetAsync(Site + list.Replace(" ", "%20"), ct).ConfigureAwait(false);
        if (json.Length == 0) return [];
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() > 500) return [];
        List<StreamOption> options = [];
        bool found = false;
        foreach (var row in doc.RootElement.EnumerateArray())
        {
            string label = AnimeText.Str(row, "title");
            if (!Regex.IsMatch(label, $@"(?:^|>)\s*Серия\s+0*{episode}\s*\z")) continue;
            if (found) return [];
            found = true;
            foreach (string file in AnimeText.Str(row, "file").Split(','))
            {
                var match = Regex.Match(file.Trim(),
                    $@"\A\[(480|720|1080)p\](/v/anime/[a-zA-Z0-9_ ().'!-]+/[a-zA-Z0-9_ ().'!-]+ - 0*{episode}[ _]+RUS_[0-9]+/index\.m3u8)\z");
                if (!match.Success || file.Contains("..")) continue;
                string url = Site + match.Groups[2].Value.Replace(" ", "%20");
                options.Add(new("SameBand", url, int.Parse(match.Groups[1].Value), "Студийная Банда"));
            }
        }
        return options.DistinctBy(o => o.Height).OrderByDescending(o => o.Height).ToArray();
    }
}
