using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vesper;

internal sealed record CatalogFeedItem(int Id, string Title, int Year, bool Series, double Rating, long FreshTicks)
{
    internal string FilmId => (Series ? "num-tv-" : "num-movie-") + Id.ToString(CultureInfo.InvariantCulture);
}

// These fixtures exercise the framed parser protocol independently of the desktop transport.
internal static class CatalogReleaseFeed
{
    private const int MaxBytes = 4 << 20;
    internal static string NamedUrl(string name) => "https://releases.yourok.ru/releases/" + name + ".json";

    internal static async Task<List<CatalogFeedItem>> ParseAsync(string raw, bool? series, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(raw) > MaxBytes) throw new InvalidDataException();
        char mode = series switch { true => 'T', false => 'M', null => 'A' };
        var json = await CatalogCore.ExchangeAsync((byte)mode, Encoding.UTF8.GetBytes(raw), MaxBytes, ct)
            .ConfigureAwait(false);
        return ReadItems(json, series);
    }

    private static List<CatalogFeedItem> ReadItems(ReadOnlyMemory<byte> json, bool? series)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement rows = document.RootElement;
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > 3000)
            throw new InvalidDataException();
        List<CatalogFeedItem> items = new(rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var item = new CatalogFeedItem(row.GetProperty("id").GetInt32(), row.GetProperty("title").GetString() ?? "",
                row.GetProperty("year").GetInt32(), row.GetProperty("series").GetBoolean(),
                row.GetProperty("rating").GetDouble(), row.GetProperty("freshTicks").GetInt64());
            if (item.Id is <= 0 or > 999_999_999 || item.Title.Length is 0 or > 180 ||
                item.Year is < 1900 or > 2099 || item.Rating is < 0 or > 10 ||
                (series.HasValue && item.Series != series.Value))
                throw new InvalidDataException();
            items.Add(item);
        }
        return items;
    }

    internal static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetNamedAsync(
        string name, bool? series, CancellationToken ct)
    {
        try
        {
            string body = await Documents.GetAsync(NamedUrl(name), CatalogFetchKind.Feed, ct);
            return (await ParseAsync(body, series, ct), true);
        }
        catch (InvalidDataException) { return ([], false); }
    }
}

internal static class AniLibertyCatalog
{
    internal static bool Allowed(JsonElement row) =>
        CatalogCore.Call("anime.allowed", w =>
        {
            w.WritePropertyName("body");
            row.WriteTo(w);
        }).GetProperty("allowed").GetBoolean();

    internal static bool VideoAllowed(string? url) =>
        CatalogCore.Call("anime.video", w => w.WriteString("url", url)).GetProperty("allowed").GetBoolean();
}

internal sealed record ZonaCard(string Path, string Title, int Year, bool Series, string Poster, double Rating);

internal sealed record ZonaDetail(
    string Title,
    string Original,
    string Poster,
    string Backdrop,
    string Overview,
    double Rating,
    int Episodes)
{
    public int Minutes { get; init; }
    public string[] Genres { get; init; } = Array.Empty<string>();
    public string[] Countries { get; init; } = Array.Empty<string>();
}

internal static class ZonaCatalog
{
    internal const string Base = "https://w140.zona.plus";
    internal static string SearchUrl(string title) => Base + "/search/" + Uri.EscapeDataString(title);

    internal static List<ZonaCard> ParseList(string html) =>
        CatalogCore.Call("zona.list", w => w.WriteString("html", html))
            .GetProperty("cards").Deserialize<List<ZonaCard>>(DesktopEngine.Options)!;

    internal static ZonaDetail ParseDetail(string html, ZonaCard card) =>
        CatalogCore.Call("zona.detail", w =>
        {
            w.WriteString("html", html);
            foreach (var prop in JsonSerializer.SerializeToElement(card, DesktopEngine.Options).EnumerateObject())
                prop.WriteTo(w);
        }).Deserialize<ZonaDetail>(DesktopEngine.Options)!;
}

// Isolate cold-load tests from earlier runs and from the user's cache.
internal sealed class ColdCatalog : IDisposable
{
    private readonly string? previous = Environment.GetEnvironmentVariable("VESPER_CATALOG_CACHE");
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vesper-catalog-");

    internal ColdCatalog()
    {
        CatalogHttp.ClearMemory();
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", root.FullName);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", previous);
        CatalogHttp.ClearMemory();
        root.Delete(true);
    }
}

internal static class Documents
{
    public static string RawDir => Path.Combine(CatalogHttp.CacheRoot, "raw");
    public static string ResultsDir => Path.Combine(CatalogHttp.CacheRoot, "results");
    public static string Hash(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    public static async Task<string> GetAsync(string url, CatalogFetchKind kind, CancellationToken ct)
    {
        var result = await DesktopEngine.RunAsync(new { op = "document", transport = "client", url, kind = kind.ToString() }, ct);
        return result.GetProperty("body").GetString()!;
    }
}
