using System.Text.Json.Nodes;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Vesper.CatalogText;

namespace Vesper;

// Source records are hints, never media URLs. Only pass known publication IDs to existing providers.
internal sealed class MobileVideoSources(HttpClient? client = null)
{
    internal sealed record Result(int TypeCount, int RecordCount, int ZeroKeys, VideoSource[] Publications);
    // The mobile API uses the integer build code for the 3.0.80 request format.
    private const string SourceApiVersion = "1080";
    private static readonly Result Empty = new(0, 0, 0, []);
    private static readonly Regex Ok = new(@"\Ahttps://ok\.ru/video/([0-9]{1,20})/?\z");
    private static readonly Regex Rutube = new(@"\Ahttps://rutube\.ru/(?:video|play/embed)/([0-9a-f]{32})/?\z");

    internal async Task<Result> FindAsync(VideoRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Year <= 0 || request.Title.Length is 0 or > 250 || Normalized(request.Title).Length == 0) return Empty;
        // A poster filename is only a candidate. Confirm identity before requesting any sources.
        string? candidate = IsZonaPoster(request.Poster) ? request.Poster[(request.Poster.LastIndexOf('/') + 1)..^4] : null;
        using var card = candidate != null
            ? await GetAsync("getMovieOrSerialById", new JsonObject { ["id"]=candidate,["occupancy"]="Full" }, ct).ConfigureAwait(false)
            : await GetAsync("search", new JsonObject { ["query"]=request.Title }, ct).ConfigureAwait(false);
        if (!TryProp(card.RootElement, "data", out var items) || items.ValueKind != JsonValueKind.Array
            || items.GetArrayLength() is 0 or > 128) return Empty;
        var matches = items.EnumerateArray().Where(i => (candidate == null || Str(i, "id") == candidate)
            && Matches(i, request)).Take(2).ToArray();
        if (matches.Length != 1) return Empty;
        var item = matches[0];
        string id = Str(item, "id");
        if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out int kinopoiskId) || kinopoiskId <= 0
            || !TryProp(item, "movieSourceTypes", out var types) || types.ValueKind != JsonValueKind.Array
            || types.GetArrayLength() is 0 or > 128) return Empty;
        string[] movieSourceTypes = types.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String)
            .Select(t => t.GetString()!).Where(s => s.Length is > 0 and <= 6 && s.All(char.IsAsciiDigit))
            .Distinct().ToArray();
        if (movieSourceTypes.Length == 0) return Empty;

        string episodeKey = "";
        if (request.Series)
        {
            episodeKey = FormattableString.Invariant($"S{request.Season:D2}E{request.Episode:D2}");
            if (!TryProp(item, "episodes", out var episodes) || episodes.ValueKind != JsonValueKind.Array
                || !episodes.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && e.ValueEquals(episodeKey)))
                return Empty;
        }

        using var response = await GetAsync("getVideoSources",
            new JsonObject { ["kinopoiskId"]=kinopoiskId,["episodeKey"]=episodeKey,["movieSourceTypes"]=new JsonArray(movieSourceTypes.Select(s=>(JsonNode?)JsonValue.Create(s)).ToArray()),["trailer"]=false }, ct).ConfigureAwait(false);
        if (!TryProp(response.RootElement, "data", out var data) || data.ValueKind != JsonValueKind.Array)
            return new(movieSourceTypes.Length, 0, 0, []);
        var publications = new List<VideoSource>();
        int zeroKeys = 0;
        foreach (var row in data.EnumerateArray().Take(128))
        {
            if (Str(row, "kinopoisk_id") != id) continue;
            string key = Str(row, "download_link_key");
            if (key == "0") { zeroKeys++; continue; }
            if (key.Length is 0 or > 128 || Str(row, "episode_key") != episodeKey
                || !movieSourceTypes.Contains(Str(row, "video_source_type_id"))) continue;
            if (Ok.Match(key) is { Success: true } ok)
                publications.Add(new(request, "ОК", ok.Groups[1].Value, "", 0));
            else if (Rutube.Match(key) is { Success: true } rt)
                publications.Add(new(request, "RUTUBE", rt.Groups[1].Value, "", 0));
        }
        return new(movieSourceTypes.Length, data.GetArrayLength(), zeroKeys,
            publications.DistinctBy(p => (p.Provider, p.Key)).ToArray());
    }

    private static bool Matches(JsonElement item, VideoRequest request) =>
        Str(item, "_type") == (request.Series ? "Serial" : "Movie") && Int(item, "year") == request.Year
        && TryProp(item, "name", out var names)
        && new[] { "ru", "original", "en" }.Select(k => Normalized(Str(names, k)))
            .Any(s => s.Length > 0 && (s == Normalized(request.Title) || s == Normalized(request.Original)));

    private async Task<JsonDocument> GetAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        string url = "https://apirn1.mzona.net/" + method + "?params=" +
            Uri.EscapeDataString(parameters.ToJsonString());
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/json");
        if (method == "getVideoSources")
        {
            request.Headers.Add("X-Zona-App-Version", SourceApiVersion);
            // Use this request's UTC time. The service does not document the unit for unsigned clients.
            request.Headers.Add("X-Zona-Ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        }
        using var response = await (client ?? DirectFiles.Client).SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }
}
