using System.Text.Json;
using System.Text.RegularExpressions;
using static Vesper.CatalogText;

namespace Vesper;

internal sealed class ArchiveStreams(HttpClient? client = null) : IVideoProvider
{
    private static readonly Regex Identifier = new(@"\A[a-zA-Z0-9][a-zA-Z0-9_.-]{0,99}\z");
    private static readonly Regex Server = new(@"\A(?:dn|ia)[0-9]{5,8}(?:\.[a-z]{2})?\.archive\.org\z");
    private static readonly Regex License = new(
        @"\Ahttps?://creativecommons\.org/(?:publicdomain/(?:zero|mark)/1\.0|licenses/(?:publicdomain|by(?:-nc)?(?:-sa|-nd)?/[1-4]\.0))/?\z");
    public string Name => "Internet Archive";
    public TimeSpan Timeout => TimeSpan.FromSeconds(12);
    public bool Supports(VideoRequest request) => !request.Series && request.Year > 0;
    private HttpClient Http => client ?? DirectFiles.Client;

    public async Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct)
    {
        if (!Supports(request)) return [];
        var titles = new[] { Normalized(request.Original), Normalized(request.Title) }
            .Where(s => s.Length is > 0 and <= 200).Distinct().Select(s => $"title:\"{s}\"").ToArray();
        if (titles.Length == 0) return [];
        string query = $"({string.Join(" OR ", titles)}) AND year:{request.Year} AND mediatype:movies AND collection:feature_films";
        string url = "https://archive.org/advancedsearch.php?q=" + Uri.EscapeDataString(query) +
            "&fl[]=identifier&fl[]=title&fl[]=year&fl[]=licenseurl&rows=25&output=json";
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct).ConfigureAwait(false));
        if (!TryProp(doc.RootElement, "response", out var response) || !TryProp(response, "docs", out var docs)
            || docs.ValueKind != JsonValueKind.Array) return [];
        return docs.EnumerateArray().Where(d => Int(d, "year") == request.Year && Matches(d, request))
            .Select(d => Str(d, "identifier")).Where(s => Identifier.IsMatch(s)).Distinct()
            .OrderDescending(StringComparer.Ordinal).Take(3).Select(id => new VideoSource(request, Name, id, "", 0)).ToArray();
    }

    private static bool Matches(JsonElement item, VideoRequest request)
    {
        if (!License.IsMatch(Str(item, "licenseurl"))) return false;
        string title = Normalized(Str(item, "title"));
        return new[] { request.Title, request.Original }.Select(Normalized)
            .Any(s => s.Length > 0 && (title == s || title == $"{s} {request.Year}"));
    }

    public async Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        if (!Identifier.IsMatch(source.Key) || source.Request.Series) return [];
        using var doc = JsonDocument.Parse(await Http.GetStringAsync("https://archive.org/metadata/" + source.Key, ct)
            .ConfigureAwait(false));
        var root = doc.RootElement;
        if (!TryProp(root, "metadata", out var info) || Str(info, "identifier") != source.Key
            || Str(info, "mediatype") != "movies" || !Matches(info, source.Request)
            || Str(info, "date").Split('-')[0] != source.Request.Year.ToString()
            || TryProp(info, "access-restricted-item", out _) || TryProp(info, "require_auth", out _)
            || TryProp(root, "is_dark", out _) || !TryProp(root, "files", out var files)
            || files.ValueKind != JsonValueKind.Array) return [];
        string server = Str(root, "d1"), dir = Str(root, "dir");
        if (!Server.IsMatch(server) || !Regex.IsMatch(dir, @"\A/[0-9]{1,3}/items/" + Regex.Escape(source.Key) + @"\z")) return [];
        var candidates = new List<(string Name, int Height, double Seconds, long Size)>();
        foreach (var file in files.EnumerateArray())
        {
            string name = Str(file, "name");
            int height = Int(file, "height");
            double duration = Dbl(file, "length");
            if (!name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || name.Length > 255
                || name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl) || TryProp(file, "private", out _)
                || VideoMetadata.Excluded.IsMatch(name) || height is < 1 or > 4320 || !(duration is >= 2400 and <= 21600)
                || !long.TryParse(Str(file, "size"), out long size) || size is <= 16 or > DownloadTransfer.MaxDownloadBytes) continue;
            candidates.Add((name, height, duration, size));
        }
        if (candidates.Count == 0) return [];
        var longest = candidates.Max(f => f.Seconds);
        var probes = candidates.Where(f => longest - f.Seconds <= 30).OrderByDescending(f => f.Height)
            .DistinctBy(f => f.Height).Take(6).Select(f => DirectFiles.ProbeAsync(Http,
                new Uri($"https://{server}{dir}/{Uri.EscapeDataString(f.Name)}"), Name, f.Height, "", ct, f.Size));
        return (await Task.WhenAll(probes).ConfigureAwait(false)).OfType<StreamOption>().ToArray();
    }
}
