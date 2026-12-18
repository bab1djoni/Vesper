using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Vesper.VideoMetadata;

namespace Vesper;

internal sealed class OkStreams(HttpClient? client = null) : IVideoProvider
{
    private const RegexOptions Linear = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Result = new(
        @"<h3 class=""video_search_result_name"" title=""([^""]+)""><a href=""/video/([0-9]+)[?""]", Linear);
    private static readonly Regex Duration = new(@"class=""video-card_duration"">([0-9:]+)<", Linear);
    private static readonly Regex Player = new(@"data-options=""([^""]+)""", Linear);
    private static readonly Regex Quality = new(@"(?:^|,)QUALITY=([a-z0-9]+)(?:,|$)", Linear);
    private static readonly Regex Size = new(@"(?:^|,)RESOLUTION=[0-9]+x([0-9]+)(?:,|$)", Linear);
    private static readonly Regex Pack = new(@"\b(?:все серии|сборник|серии|все сезоны|часть|клип|тизер|фрагмент)\b|(?:серия\s*)?\d+\s*[-–—+]\s*\d+\s*(?:серии|серия|$)", Linear);

    public string Name => "ОК";
    public TimeSpan Timeout => TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct)
    {
        if (request.Title.Length > 250 || !request.Series && request.Year <= 0) return [];
        string query = request.Series ? $"{request.Title} {request.Season} сезон {request.Episode} серия"
            : $"{request.Title} {request.Year}";
        var search = await (client ?? DirectFiles.Client).GetStringAsync("https://ok.ru/video/search?st.v.sq=" + Uri.EscapeDataString(query), ct)
            .ConfigureAwait(false);
        var candidates = Candidates(search, request).OrderBy(s => s.RuntimeRank).DistinctBy(s => s.Key).ToArray();
        // Keep a second publication for fallback, and prefer a distinct voice when available.
        return candidates.GroupBy(s => CatalogText.Normalized(s.Voice)).Select(g => g.First())
            .Concat(candidates).DistinctBy(s => s.Key).Take(3).ToArray();
    }

    public async Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        if (source.Key.Length is 0 or > 20 || !source.Key.All(char.IsAsciiDigit)) return [];
        var http = client ?? DirectFiles.Client;
        return await ExtractPageAsync(http, source, true, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<StreamOption>> ExtractPageAsync(HttpClient http, VideoSource source,
        bool retry, CancellationToken ct)
    {
        var page = await http.GetStringAsync("https://ok.ru/video/" + source.Key, ct).ConfigureAwait(false);
        var data = ReadPlayer(page, source);
        if (data == null) return [];
        string playlist;
        try { playlist = await http.GetStringAsync(data.Master, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (retry && ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Gone)
        {
            // A signed playlist can expire before the page does. Revalidate this publication once.
            return await ExtractPageAsync(http, source, false, ct).ConfigureAwait(false);
        }
        var heights = ParseHeights(playlist);
        var probes = data.Files.Where(f => heights.ContainsKey(f.Key))
            .Select(f => DirectFiles.ProbeAsync(http, f.Value, Name, heights[f.Key], data.Voice, ct));
        var rows = await Task.WhenAll(probes).ConfigureAwait(false);
        return rows.OfType<StreamOption>().DistinctBy(o => o.Height).ToArray();
    }

    private IEnumerable<VideoSource> Candidates(string html, VideoRequest request)
    {
        foreach (var card in html.Split("tsid=\"movie-card\"", 25, StringSplitOptions.None).Skip(1).Take(23))
        {
            var result = Result.Match(card);
            if (!result.Success || result.Groups[2].Length > 20) continue;
            string title = WebUtility.HtmlDecode(result.Groups[1].Value);
            string clock = Duration.Match(card).Groups[1].Value;
            if (TimeSpan.TryParseExact(clock, new[] { @"h\:mm\:ss", @"hh\:mm\:ss", @"mm\:ss" },
                    CultureInfo.InvariantCulture, out var duration)
                && Matches(title, (int)duration.TotalSeconds, request))
                yield return new VideoSource(request, Name, result.Groups[2].Value, Voice.Match(title).Value,
                    (int)duration.TotalSeconds);
        }
    }

    internal static bool Matches(string title, int seconds, VideoRequest film)
    {
        if (title.Length is 0 or > 350 || seconds < (film.Series ? 300 : 2400)
            || seconds > (film.Series ? 10800 : 21600) || Excluded.IsMatch(title)
            || title.Contains("://") || Pack.IsMatch(CatalogText.Fold(title))) return false;
        string text = CatalogText.Normalized(title);
        foreach (string name in new[] { film.Title, film.Original })
        {
            string prefix = CatalogText.Normalized(name);
            if (prefix.Length == 0 || !text.StartsWith(prefix + " ", StringComparison.Ordinal)) continue;
            string rest = text[(prefix.Length + 1)..];
            if (!film.Series)
            {
                if (film.Year < 1) continue;
                if (rest.StartsWith("фильм ", StringComparison.Ordinal)) rest = rest[6..];
                if (rest.Split(' ', 2)[0] == film.Year.ToString(CultureInfo.InvariantCulture)
                    && !rest.Contains("сезон") && !rest.Contains("серия")) return true;
            }
            else
            {
                var tokens = rest.Split(' ');
                if (tokens.Length < 4) continue;
                bool Pair(int i, string label, int value) =>
                    tokens[i] == label && int.TryParse(tokens[i + 1], out int a) && a == value
                    || tokens[i + 1] == label && int.TryParse(tokens[i], out int b) && b == value;
                if (Pair(0, "сезон", film.Season) && Pair(2, "серия", film.Episode)
                    && (tokens.Length == 4 || !int.TryParse(tokens[4], out _))) return true;
            }
        }
        return false;
    }

    internal sealed record PlayerData(Uri Master, Dictionary<string, Uri> Files, string Voice);

    internal static PlayerData? ReadPlayer(string html, VideoSource source)
    {
        string id = source.Key;
        foreach (Match tag in Player.Matches(html).Take(6))
        {
            string json = WebUtility.HtmlDecode(tag.Groups[1].Value);
            if (!json.Contains("VideoPopup_player_" + id, StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (Text(root, "playerId") != "VideoPopup_player_" + id ||
                !root.TryGetProperty("flashvars", out var flash) || flash.ValueKind != JsonValueKind.Object
                || !flash.TryGetProperty("metadata", out var data) || data.ValueKind != JsonValueKind.Object
                || Text(data, "provider") is not ("UPLOADED_ODKL" or "PARTNER") || data.TryGetProperty("drm", out _)
                || Flag(data, "isPaid") || Flag(data, "blocked")
                || !data.TryGetProperty("movie", out var movie) || Text(movie, "id") != id
                || Text(movie, "status") != "OK" || !Flag(movie, "isLive", false)
                || !Flag(movie, "notPublished", false) || Flag(movie, "isClip") || Flag(movie, "isPaid")
                || !int.TryParse(Text(movie, "duration"), out int seconds)
                || source.DurationSeconds != 0 && Math.Abs((long)seconds - source.DurationSeconds) > 5
                || !Matches(Text(movie, "title"), seconds, source.Request)
                || !Uri.TryCreate(Text(data, "hlsManifestUrl"), UriKind.Absolute, out var master)
                || !DownloadSources.IsOkVideoHost(master) || !master.AbsolutePath.EndsWith(".m3u8", StringComparison.Ordinal)
                || !data.TryGetProperty("videos", out var files) || files.ValueKind != JsonValueKind.Array) return null;
            var result = new Dictionary<string, Uri>();
            foreach (var file in files.EnumerateArray().Take(10))
            {
                if (!Flag(file, "disallowed", false)
                    || !DownloadSources.TryValidateOnlineUrl(Text(file, "url"), out _, out var uri, out _)
                    || !DownloadSources.IsOkVideoFile(uri)) continue;
                result.TryAdd(Text(file, "name"), uri);
            }
            string voice = Voice.Match(Text(movie, "title")).Value;
            if (source.Voice.Length > 0 && !source.Voice.Equals(voice, StringComparison.OrdinalIgnoreCase)) return null;
            return result.Count == 0 ? null : new PlayerData(master, result, voice);
        }
        return null;
    }

    // Match the provider's file labels to measured heights instead of assuming "sd" means 480p.
    internal static Dictionary<string, int> ParseHeights(string playlist)
    {
        var heights = new Dictionary<string, int>();
        if (!playlist.StartsWith("#EXTM3U", StringComparison.Ordinal) || playlist.Contains("#EXT-X-SESSION-KEY")) return heights;
        foreach (var line in playlist.Split('\n').Take(128))
        {
            if (!line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal)) continue;
            string attrs = line["#EXT-X-STREAM-INF:".Length..].Trim();
            string quality = Quality.Match(attrs).Groups[1].Value;
            if (quality.Length > 0 && int.TryParse(Size.Match(attrs).Groups[1].Value, out var h) && h is > 0 and <= 4320)
                heights.TryAdd(quality, h);
        }
        return heights;
    }
}
