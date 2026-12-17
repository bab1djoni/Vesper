using System.Text.Json;
using static Vesper.CatalogText;

namespace Vesper;

internal sealed class CommonsStreams(HttpClient? client = null) : IVideoProvider
{
    private const string Api = "https://commons.wikimedia.org/w/api.php?action=query&format=json&prop=videoinfo&";
    public string Name => "Wikimedia Commons";
    public TimeSpan Timeout => TimeSpan.FromSeconds(10);
    public bool Supports(VideoRequest request) => !request.Series && request.Year > 0;
    private HttpClient Http => client ?? DirectFiles.Client;

    public async Task<IReadOnlyList<VideoSource>> FindAsync(VideoRequest request, CancellationToken ct)
    {
        if (!Supports(request)) return [];
        // Request exact file titles in one API call, independent of the full text search service.
        var names = new[] { request.Original, request.Title }.Select(Clean)
            .Where(s => s.Length is > 0 and <= 200 && !s.Contains('|')).Distinct()
            .SelectMany(s => new[] { $"File:{s} ({request.Year}).webm", $"File:{s} ({request.Year} film).webm",
                $"File:{s} {request.Year}.webm" }).ToArray();
        if (names.Length == 0) return [];
        string url = Api + "viprop=size&redirects=1&titles=" + Uri.EscapeDataString(string.Join('|', names));
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct).ConfigureAwait(false));
        if (!TryProp(doc.RootElement, "query", out var query) || !TryProp(query, "pages", out var pages)
            || pages.ValueKind != JsonValueKind.Object) return [];
        var results = new List<(VideoSource Source, int Height)>();
        foreach (var page in pages.EnumerateObject())
        {
            if (TryRead(page.Value, request, page.Name, out var info))
                results.Add((new(request, Name, page.Name, "", (int)Dbl(info, "duration")), Int(info, "height")));
        }
        return results.OrderByDescending(s => s.Height).Take(3).Select(s => s.Source).ToArray();
    }

    private static bool TryRead(JsonElement page, VideoRequest request, string key, out JsonElement info)
    {
        info = default;
        string file = Str(page, "title");
        if (Int(page, "ns") != 6 || Str(page, "pageid") != key || !long.TryParse(key, out long id) || id < 1
            || !file.StartsWith("File:", StringComparison.Ordinal) || !file.EndsWith(".webm", StringComparison.OrdinalIgnoreCase)
            || !TryProp(page, "videoinfo", out var videos) || videos.ValueKind != JsonValueKind.Array
            || videos.GetArrayLength() != 1) return false;
        string title = Normalized(file[5..^5]);
        if (!new[] { request.Original, request.Title }.Select(Normalized)
            .Any(s => s.Length > 0 && (title == $"{s} {request.Year}" || title == $"{s} {request.Year} film"))) return false;
        info = videos[0];
        return Dbl(info, "duration") is >= 2400 and <= 21600;
    }

    public async Task<IReadOnlyList<StreamOption>> ExtractAsync(VideoSource source, CancellationToken ct)
    {
        if (source.Request.Series || source.Key.Length is 0 or > 18 || !source.Key.All(char.IsAsciiDigit)) return [];
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(Api + "viprop=url%7Csize%7Cderivatives&pageids=" +
            source.Key, ct).ConfigureAwait(false));
        if (!TryProp(doc.RootElement, "query", out var query) || !TryProp(query, "pages", out var pages)
            || !TryProp(pages, source.Key, out var page) || !TryRead(page, source.Request, source.Key, out var info)
            || Math.Abs(Dbl(info, "duration") - source.DurationSeconds) > 2) return [];
        var files = new Dictionary<int, Uri>();
        void Add(JsonElement file, string field)
        {
            int height = Int(file, "height");
            if (height is > 0 and <= 4320 && DownloadSources.TryValidateOnlineUrl(Str(file, field),
                out var kind, out var uri, out _) && kind == OnlineDownloadKind.DirectWebM)
                files.TryAdd(height, new Uri(uri.GetLeftPart(UriPartial.Path)));
        }
        if (TryProp(info, "derivatives", out var variants) && variants.ValueKind == JsonValueKind.Array)
            foreach (var variant in variants.EnumerateArray())
                if (Str(variant, "type").Split(';')[0] == "video/webm" && Int(variant, "bandwidth") > 0)
                    Add(variant, "src");
        Add(info, "url");
        // The API identifies completed encodes. Leave the CDN untouched until a quality is selected.
        return files.OrderByDescending(f => f.Key).Take(6)
            .Select(f => new StreamOption(Name + " · WebM", f.Value.AbsoluteUri, f.Key, "")).ToArray();
    }
}
