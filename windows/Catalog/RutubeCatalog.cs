using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal sealed record RutubeMatch(string Id, string Title, int Year, int Season, int Episode,
    string Voice, string Channel, string Poster, int Seconds, double Rating, bool Official);

internal static class RutubeCatalog
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Year = new(@"\b(19\d{2}|20\d{2})\b", Options);
    private static readonly Regex Series = new(
        @"\b(?:(\d{1,3})\s*сезон|сезон\s*(\d{1,3}))[\s,|.–-]+(?:(\d{1,5})\s*серия|серия\s*(\d{1,5}))\b(?!\s*[-–—+]\s*\d)", Options);
    private static readonly Regex Excluded = new(
        @"\b(трейлер|тизер|обзор|пересказ|нарезка|отрывок|реакция|интервью|саундтрек|trailer|teaser|shorts|review|recap|soundtrack)\b", Options);
    private static readonly Regex Voice = new(
        @"\b(дубляж|дублированный|оригинал|original|закадровый|с тифлокомментариями|кубик в кубе|lostfilm|newstudio|hdrezka studio|alexfilm|coldfilm)\b", Options);

    internal static async Task<List<RutubeMatch>> SearchAsync(string query, CancellationToken ct)
    {
        string url = "https://rutube.ru/api/search/video/?query=" + Uri.EscapeDataString(query);
        string text = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
        return Parse(text);
    }

    internal static List<RutubeMatch> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var matches = new List<RutubeMatch>();
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Нет списка видео");
        foreach (var row in results.EnumerateArray().Take(100))
        {
            if (row.ValueKind != JsonValueKind.Object || !Flag(row, "is_paid", false) || !Flag(row, "is_locked", false)
                || Flag(row, "is_deleted") || Flag(row, "is_hidden") || Flag(row, "is_audio")
                || Flag(row, "is_livestream") || Flag(row, "is_adult")) continue;
            string id = Text(row, "id");
            string raw = CatalogText.Clean(Text(row, "title"));
            if (id.Length != 32 || !id.All(char.IsAsciiHexDigit) || raw.Length is < 2 or > 350 || Excluded.IsMatch(raw))
                continue;
            var episode = Series.Match(raw);
            int season = 0, number = 0;
            if (episode.Success)
            {
                season = int.Parse(episode.Groups[1].Value + episode.Groups[2].Value);
                number = int.Parse(episode.Groups[3].Value + episode.Groups[4].Value);
                if (season < 1 || number < 1) continue;
            }
            if (!row.TryGetProperty("duration", out var duration) || duration.ValueKind != JsonValueKind.Number
                || !duration.TryGetInt32(out int seconds) || seconds < (episode.Success ? 180 : 2400)) continue;
            var meta = row.TryGetProperty("movie_meta", out var info) ? info : default;
            string kind = Text(meta, "content_type");
            bool official = Flag(row, "is_official");
            string voice = Voice.Match(raw).Value;
            if (kind.Length == 0 && !official && voice.Length == 0) continue;
            if (kind.Length > 0 && kind != (episode.Success ? "Сериал" : "Фильм")) continue;
            var yearMatch = Year.Match(raw, 1);
            int year = yearMatch.Success ? int.Parse(yearMatch.Value) : 0;
            if (!episode.Success && year == 0) continue;
            int end = episode.Success ? episode.Index : yearMatch.Index;
            string title = raw[..end].Split('(', '|', '/', '[')[0].Trim(' ', ',', '–', '—', '-', '.', '«', '»', '"');
            if (title.Length < 1) continue;
            double rating = meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("kinopoisk_rating", out var score)
                && score.ValueKind == JsonValueKind.Number && score.TryGetDouble(out double n) && n is > 0 and <= 10 ? n : 0;
            string channel = row.TryGetProperty("author", out var author) ? CatalogText.Clean(Text(author, "name")) : "";
            string poster = Text(row, "thumbnail_url");
            if (!poster.StartsWith("https://pic.rtbcdn.ru/", StringComparison.OrdinalIgnoreCase)) poster = "";
            matches.Add(new(id, title, year, season, number, voice, channel, poster, seconds, rating, official));
        }
        return matches;
    }

    internal static bool Flag(JsonElement e, string key, bool expected = true) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value)
        && value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);

    internal static string Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
