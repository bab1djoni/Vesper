using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Converts engine streams to desktop options. Playback URLs stay in memory.</summary>
internal sealed class RustAnimeProvider(Func<JsonObject, CancellationToken, Task<JsonDocument>> exchange)
{
    private readonly AnimeCache cache = new();
    private static readonly Regex Master = new(@"\A/s[0-9]{1,3}/[a-f0-9]{32}\z");

    internal void Clear() => cache.Clear();

    internal async Task<IReadOnlyList<StreamOption>> ResolveAsync(
        Film film, int episode, string provider, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (provider is not ("animevost" or "tsm" or "sameband" or "animedia" or "anidub") ||
            film == null || !film.Anime || film.Year is < 1900 or > 2100) return [];
        if (film.Series ? episode is < 1 or > 99999 || film.Season is < 1 or > 999
                        : episode != 0 || AnimeService.SeriesOnly(provider)) return [];
        string title = AnimeText.Clean(film.Title);
        if (title.Length is 0 or > 180) return [];

        var request = new JsonObject
        {
            ["op"] = "provider",
            ["mode"] = "resolve",
            ["provider"] = provider,
            ["userAgent"] = DownloadHttp.UserAgent,
            ["query"] = new JsonObject
            {
                ["filmId"] = film.Id,
                ["title"] = title,
                ["original"] = AnimeText.Clean(film.Original),
                ["year"] = film.Year,
                ["season"] = film.Series ? film.Season : 0,
                ["episode"] = episode,
                ["episodes"] = film.Episodes,
                ["shiki"] = film.Shiki,
                ["liberty"] = film.Liberty
            }
        };
        string key = request.ToJsonString();
        if (cache.TryGet(key, out var saved)) return saved;
        using var reply = await exchange(request, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var rows = ParseStreams(reply.RootElement, provider);
        cache.Set(key, rows);
        return rows;
    }

    internal async Task<StreamOption?> PrepareAniDubAsync(StreamOption selected, string userAgent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (selected.AniDubMaster is not { } path || !Master.IsMatch(path) ||
            selected.Height is < 1 or > 4320 || !Allowed("anidub", selected.Url, path)) return null;

        // The engine refreshes the master and verifies the selected playlist with the playback user agent.
        var request = new JsonObject
        {
            ["op"] = "provider", ["mode"] = "refresh", ["provider"] = "anidub",
            ["master"] = path, ["height"] = selected.Height, ["userAgent"] = userAgent
        };
        try
        {
            using var reply = await exchange(request, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var rows = ParseStreams(reply.RootElement, "anidub");
            return rows.Count == 1 && rows[0].Height == selected.Height && rows[0].AniDubMaster == path
                ? rows[0] : null;
        }
        catch (IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    private static IReadOnlyList<StreamOption> ParseStreams(JsonElement root, string provider)
    {
        if (AnimeText.Has(root, "error")) throw new IOException("Источник не отвечает");
        if (!AnimeText.TryGetProperty(root, "streams", out var rows) ||
            rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 64) return [];

        List<StreamOption> options = [];
        foreach (var row in rows.EnumerateArray())
        {
            if (AnimeText.Str(row, "provider") != provider ||
                !AnimeText.TryGetProperty(row, "height", out var value) ||
                value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int height) ||
                height is < 1 or > 4320) continue;
            string url = AnimeText.Str(row, "url");
            string master = AnimeText.Str(row, "master");
            string voice = AnimeText.Str(row, "voice");
            if (voice.Length is 0 or > 100 || !Allowed(provider, url, master) ||
                options.Any(o => o.Url == url)) continue;
            string label = provider switch
            {
                "sameband" => "SameBand",
                "animedia" => "AniMedia",
                "anidub" => "AniDUB",
                _ => height + "p"
            };
            options.Add(new(label, url, height, voice)
            {
                AnimeProvider = provider,
                AniDubMaster = provider == "anidub" ? master : null,
                ResolvedAt = Environment.TickCount64
            });
        }
        options.Sort((a, b) => b.Height.CompareTo(a.Height));
        return options.AsReadOnly();
    }

    // Constrain the engine reply again where a URL enters the desktop player.
    private static bool Allowed(string provider, string url, string master)
    {
        if (url.Length is 0 or > 8192 || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '#' or '\\') ||
            url.Contains("..", StringComparison.Ordinal)) return false;
        return provider switch
        {
            "animevost" => Regex.IsMatch(url, @"\Ahttps://video\.animetop\.info/(?:720/)?[1-9][0-9]{0,11}\.mp4\z"),
            "tsm" => Regex.IsMatch(url, @"\Ahttps://nero\.studiomir\.club/animes/vids/encoded/[1-9][0-9]{0,7}/[1-9][0-9]{0,7}/hls/(720|1080|4k)/[0-9a-f]{32}_\1\.m3u8\z"),
            "sameband" => Regex.IsMatch(url, @"\Ahttps://sameband\.studio/v/anime/(?:[A-Za-z0-9_.'!()/-]|%20)+\.m3u8\z"),
            "animedia" => Regex.IsMatch(url, @"\Ahttps://a[0-9]+\.aser\.pro/content/stream/[A-Za-z0-9_-]+/[0-9]+_[0-9]+/hls/[0-9]+/index\.m3u8\z"),
            "anidub" => Master.IsMatch(master) && Regex.IsMatch(url,
                $@"\Ahttps://cdn[0-9]+\.anivids\.link/vod[0-9]+{master}/[a-z0-9]+\.mp4/chunk\.m3u8(?:\?.*)?\z"),
            _ => false
        };
    }
}
