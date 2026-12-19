using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using static Vesper.CatalogText;

namespace Vesper;

internal static class RutubeCatalog
{
    internal static async Task<List<Film>> SearchAsync(string text, int year, CancellationToken ct)
    {
        // Cache confirmed cards separately from the legacy unfiltered search response.
        string key = $"https://rutube.ru/api/search/video/?vesper=cards-v1&year={year}&query={Uri.EscapeDataString(text)}";
        string body = await CatalogHttp.GetAsync(key, CatalogFetchKind.Api, ct, async token =>
        {
            var request = new JsonObject
            {
                ["op"] = "provider", ["provider"] = "rutube", ["mode"] = "catalog",
                ["query"] = new JsonObject { ["title"] = text, ["year"] = year }
            };
            using var reply = await ProviderEngine.CallAsync(request, token).ConfigureAwait(false);
            if (!TryProp(reply.RootElement, "films", out var films) || films.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException();
            return films.GetRawText();
        }).ConfigureAwait(false);

        using var cards = JsonDocument.Parse(body);
        var results = new List<Film>();
        foreach (var row in cards.RootElement.EnumerateArray().Take(100))
        {
            string id = Str(row, "id"), title = Str(row, "name"), poster = Str(row, "poster"), type = Str(row, "type");
            if (id.Length != 39 || !id.StartsWith("rutube-", StringComparison.Ordinal) || !id[7..].All(char.IsAsciiHexDigit)
                || title.Length == 0 || type is not ("series" or "movie") || !IsAllowedImageUrl(poster)) continue;
            results.Add(new Film(id, title, "", Int(row, "year"), type == "series", false,
                poster, poster, "", Dbl(row, "imdbRating")));
        }
        return results;
    }
}
