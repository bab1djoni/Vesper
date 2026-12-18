using System.Text.RegularExpressions;

namespace Vesper;

internal sealed class AniDubProvider(Func<string, CancellationToken, Task<string>>? reader = null)
    : AnimeSiteProvider("https://anidub.com", reader)
{
    private const string Player = "https://player.ladonyvesna2005.info";

    protected override bool MatchesCard(HtmlNode link, Film film)
    {
        if (!link.HasClass("th-in") ||
            !MatchesTitle(Text(link.Children.FirstOrDefault(e => e.HasClass("th-title"))), film)) return false;
        var metadata = link.Children.Where(e => e.HasClass("th-subtitle")).Select(Text).ToArray();
        return metadata.Any(s => s.StartsWith($"{film.Year} ")) &&
            (!film.Series || metadata.Contains($"{Math.Max(1, film.Season)} сезон"));
    }

    protected override async Task<IReadOnlyList<StreamOption>> ResolvePageAsync(
        HtmlDocument page, Film film, int episode, CancellationToken ct)
    {
        var meta = page.Elements.FirstOrDefault(e => e.HasClass("fmeta"));
        if (meta == null || !meta.Descendants().Any(e => e.Attr("href") == $"https://anidub.com/xfsearch/year/{film.Year}/"))
            return [];
        bool movie = meta.Descendants().Any(e => e.Attr("href") == "https://anidub.com/anime_movie/");
        if (movie == film.Series || !Text(meta).Contains("Аниме") ||
            !Heading(page, "h4").StartsWith($"Сезон {Math.Max(1, film.Season)},", StringComparison.Ordinal)) return [];

        var frame = Unique(page.Elements.Where(e => e.Tag == "iframe" && e.Attr("id") == "playeriframe")
            .Select(e => e.Attr("src")));
        if (frame == null || !Regex.IsMatch(frame,
            @"\Ahttps://player\.ladonyvesna2005\.info/index\.php\?v=/s[0-9]{1,3}/[a-f0-9]{32}&playlist\z")) return [];
        var player = HtmlDocument.Parse(await GetAsync(frame, ct).ConfigureAwait(false));
        var path = Unique(player.Elements.Where(e => e.Tag == "option" &&
                (movie ? Text(e) is "0 серия" or "1 серия" : Text(e) == $"{episode} серия"))
            .Select(e => e.Attr("value")));
        if (path == null) return [];

        return await VariantsAsync(path, ct).ConfigureAwait(false);
    }

    internal async Task<StreamOption?> PrepareAsync(StreamOption selected, string userAgent, CancellationToken ct)
    {
        if (selected.AniDubMaster is not { } path || !Regex.IsMatch(path, @"\A/s[0-9]{1,3}/[a-f0-9]{32}\z"))
            return null;
        // A master can point to an unavailable CDN. Retry once with a fresh playlist for the same episode.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var option = selected;
                if (attempt > 0 || userAgent != DownloadHttp.UserAgent ||
                    Environment.TickCount64 - selected.ResolvedAt >= 60_000)
                {
                    var fresh = await VariantsAsync(path, ct, userAgent).ConfigureAwait(false);
                    option = fresh.FirstOrDefault(o => o.Height == selected.Height);
                    if (option == null) return null;
                }
                if (!ValidVariant(option.Url, path)) return null;
                var playlist = await GetAsync(option.Url, ct, userAgent).ConfigureAwait(false);
                if (playlist.StartsWith("#EXTM3U", StringComparison.Ordinal) &&
                    playlist.Contains("#EXTINF:") && playlist.Contains("#EXT-X-ENDLIST")) return option;
            }
            catch (IOException) when (!ct.IsCancellationRequested) { }
        }
        return null;
    }

    private static bool ValidVariant(string url, string path) => Regex.IsMatch(url,
        $@"\Ahttps://cdn[0-9]+\.anivids\.link/vod[0-9]+{path}/[a-z0-9]+\.mp4/chunk\.m3u8(?:\?[^\s]*)?\z");

    private async Task<IReadOnlyList<StreamOption>> VariantsAsync(string path, CancellationToken ct,
        string userAgent = DownloadHttp.UserAgent)
    {
        if (!Regex.IsMatch(path, @"\A/s[0-9]{1,3}/[a-f0-9]{32}\z")) return [];
        string master = Player + "/vid.php?v=" + Uri.EscapeDataString(path);
        // The CDN expects the same client identification for the playlist and its segments.
        string playlist = await GetAsync(master, ct, userAgent).ConfigureAwait(false);
        List<StreamOption> variants = [];
        foreach (var (height, url) in ReadVariants(playlist))
        {
            if (!ValidVariant(url, path)) continue;
            variants.Add(new("AniDUB", url, height, "AniDUB")
                { AniDubMaster = path, ResolvedAt = Environment.TickCount64 });
        }
        return variants.DistinctBy(o => o.Height).OrderByDescending(o => o.Height).ToArray();
    }
}
