using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Vesper;

internal sealed record CatalogFeedItem(int Id, string Title, int Year, bool Series, double Rating, long FreshTicks)
{
    internal string FilmId => (Series ? "num-tv-" : "num-movie-") + Id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Fetch and cache public release lists. The Rust engine returns only catalog metadata.
/// </summary>
internal static class CatalogReleaseFeed
{
    private const string Base = "https://releases.yourok.ru/releases/";
    private static readonly TimeSpan ParsedTtl = TimeSpan.FromMinutes(30);
    private const int MaxBytes = 4 * 1024 * 1024;
    private static readonly ConcurrentDictionary<(string Url, bool? Series), ParsedEntry> Parsed = new();

    private sealed record ParsedEntry(List<CatalogFeedItem> Items, long Expires);

    internal static string Url(bool series, int year)
    {
        string name = series ? "tv_id" : year is >= 1900 and <= 2099 ? "movies_id_" + year.ToString(CultureInfo.InvariantCulture) : "movies_id";
        return Base + name + ".json";
    }

    internal static string NamedUrl(string name) => Base + name + ".json";

    internal static async Task<List<CatalogFeedItem>> ParseAsync(string raw, bool? series, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Encoding.UTF8.GetByteCount(raw) > MaxBytes) throw new InvalidDataException();
        string name = OperatingSystem.IsWindows() ? "vesper-engine.exe" : "vesper-engine";
        var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, name))
        {
            ArgumentList = { "release-feed", series switch { true => "tv", false => "movie", null => "all" } },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(6));
        var token = limit.Token;
        using var engine = Process.Start(start) ?? throw new IOException("Не удалось запустить движок");
        void Stop()
        {
            try { if (!engine.HasExited) engine.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
        }

        try
        {
            using var stop = token.Register(Stop);
            // The engine reads the whole feed up to EOF before writing a single JSON array.
            await using (var input = engine.StandardInput)
                await input.WriteAsync(raw.AsMemory(), token).ConfigureAwait(false);
            using var output = engine.StandardOutput;
            var reply = new ArrayBufferWriter<byte>(16 * 1024);
            int count;
            while ((count = await output.BaseStream.ReadAsync(reply.GetMemory(), token).ConfigureAwait(false)) != 0)
            {
                if (reply.WrittenCount + count > MaxBytes) throw new InvalidDataException();
                reply.Advance(count);
            }
            await engine.WaitForExitAsync(token).ConfigureAwait(false);
            if (engine.ExitCode != 0) throw new InvalidDataException("Не удалось разобрать ленту релизов");
            return ReadItems(reply.WrittenMemory, series);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            Stop();
        }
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

    internal static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetAsync(bool series, int year, CancellationToken ct)
    {
        return await GetUrlAsync(Url(series, year), series, ct).ConfigureAwait(false);
    }

    internal static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetNamedAsync(string name, bool? series, CancellationToken ct)
    {
        return await GetUrlAsync(NamedUrl(name), series, ct).ConfigureAwait(false);
    }

    private static async Task<(List<CatalogFeedItem> Items, bool Ok)> GetUrlAsync(string url, bool? series, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (url, series);
        long now = Environment.TickCount64;
        if (Parsed.TryGetValue(key, out ParsedEntry? hit) && hit.Expires > now) return (hit.Items, true);
        try
        {
            string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Feed, ct).ConfigureAwait(false);
            List<CatalogFeedItem> items = await ParseAsync(raw, series, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Parsed[key] = new ParsedEntry(items, Environment.TickCount64 + (long)ParsedTtl.TotalMilliseconds);
            return (items, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (new List<CatalogFeedItem>(), false);
        }
    }

    internal static List<CatalogFeedItem> Filter(IEnumerable<CatalogFeedItem> items, IReadOnlyList<string> tokens, int year)
    {
        List<CatalogFeedItem> result = new();
        foreach (CatalogFeedItem item in items)
        {
            if (year > 0 && item.Year != year) continue;
            if (!CatalogText.ContainsAll(CatalogText.Normalized(item.Title), tokens)) continue;
            result.Add(item);
        }
        return result;
    }

    internal static Film ToFilm(CatalogFeedItem item, ZonaDetail? art)
    {
        if (art == null)
            return new Film(item.FilmId, item.Title, string.Empty, item.Year, item.Series, false,
                string.Empty, string.Empty, string.Empty, item.Rating, 0, 1, 0, 0);
        double rating = art.Rating > 0 ? art.Rating : item.Rating;
        string title = string.IsNullOrWhiteSpace(art.Title) ? item.Title : art.Title;
        return new Film(item.FilmId, title, art.Original, item.Year, item.Series, false,
            art.Poster, art.Backdrop, art.Overview, rating, item.Series ? art.Episodes : 0, 1, 0, 0)
        {
            Minutes = art.Minutes,
            Genres = art.Genres,
            Countries = art.Countries
        };
    }

    internal static void ClearMemory()
    {
        Parsed.Clear();
    }
}
