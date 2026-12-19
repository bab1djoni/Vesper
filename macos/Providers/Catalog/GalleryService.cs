using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal static class GalleryService
{
    private const int MaxItems = 12;
    private const int ZonaFrameCount = 8;
    private const int ImageGateLimit = 6;

    private static readonly TimeSpan LoadBudget = TimeSpan.FromSeconds(10);
    private static readonly SemaphoreSlim ShikiGate = new(1, 1);
    private static long _lastShikiTicks;

    private static readonly Regex FilmPathRx = new(
        @"\A/(?:movies|tvseries)/[a-z0-9][a-z0-9-]{0,110}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex TagRx = new(
        @"<[a-z][a-z0-9]*\b[^>]*>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ClassRx = AttrRx("class");
    private static readonly Regex DataIdRx = AttrRx("data-id");
    private static readonly Regex StyleRx = AttrRx("style");
    private static readonly Regex CssUrlRx = new(
        @"url\(\s*(?:""([^""]*)""|'([^']*)'|([^)\s]+))\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DigitsRx = new(
        @"\A[1-9][0-9]{0,9}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ZonaImagePathRx = new(
        @"\A/(?<prefix>[1-9][0-9]{0,7})/(?<id>[1-9][0-9]{2,9})/(?<kind>frame[0-9]{1,6}|bigthumb0)\.jpg\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ZonaPicHostRx = new(
        @"\Aimg[1-4]\.zonapic\.com\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex LibertyPreviewPathRx = new(
        @"\A/storage/releases/episodes/previews/[0-9]{1,9}/[0-9]{1,4}/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|png)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex FullPreviewExtensionRx = new(
        @"\.(?:jpg|jpeg|png)\z",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ShikiScreenshotRx = new(
        @"\A/system/screenshots/original/[0-9a-fA-F]{40}\.(?:jpg|jpeg|png)(?:\?[0-9]{1,12})?\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static async Task<IReadOnlyList<string>> LoadAsync(Film film, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (film is null) return Array.Empty<string>();

        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(LoadBudget);
        CancellationToken token = budget.Token;

        Collector collector = new(film);
        if (film.Anime)
        {
            if (film.Liberty is > 0 and <= 99_999_999)
            {
                await RunSafeAsync(
                    t => AddAniLibertyAsync(film.Liberty, collector, t), ct, token).ConfigureAwait(false);
            }
            if (film.Shiki is > 0 and <= 99_999_999 && collector.Count < MaxItems)
            {
                await RunSafeAsync(
                    t => AddShikimoriAsync(film.Shiki, collector, t), ct, token).ConfigureAwait(false);
            }
        }
        else
        {
            await RunSafeAsync(
                t => AddZonaAsync(film, collector, t), ct, token).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();

        return await FilterWorkingAsync(collector.Items, ct, token).ConfigureAwait(false);
    }

    private static async Task RunSafeAsync(
        Func<CancellationToken, Task> action, CancellationToken caller, CancellationToken token)
    {
        try
        {
            await action(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
        caller.ThrowIfCancellationRequested();
    }

    private static async Task<IReadOnlyList<string>> FilterWorkingAsync(
        IReadOnlyList<string> candidates, CancellationToken caller, CancellationToken token)
    {
        if (candidates.Count == 0) return Array.Empty<string>();
        if (token.IsCancellationRequested)
        {
            caller.ThrowIfCancellationRequested();
            return Array.Empty<string>();
        }

        bool[] working = new bool[candidates.Count];
        using SemaphoreSlim gate = new(ImageGateLimit, ImageGateLimit);
        List<Task> tasks = new(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            int index = i;
            tasks.Add(Check(index));
        }
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
        caller.ThrowIfCancellationRequested();

        List<string> result = new(working.Length);
        for (int i = 0; i < working.Length; i++)
            if (working[i]) result.Add(candidates[i]);
        return result.Count == 0 ? Array.Empty<string>() : result.AsReadOnly();

        async Task Check(int index)
        {
            bool acquired = false;
            try
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                acquired = true;
                working[index] = await CatalogHttp.ImageOkAsync(candidates[index], token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (caller.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
            finally
            {
                if (acquired) gate.Release();
            }
        }
    }

    private static async Task AddZonaAsync(Film film, Collector collector, CancellationToken ct)
    {
        string path = await ResolveZonaPathAsync(film, ct).ConfigureAwait(false);
        if (path.Length == 0) return;
        string html = await CatalogHttp
            .GetAsync(ZonaCatalog.Base + path, CatalogFetchKind.Detail, ct)
            .ConfigureAwait(false);
        AddZonaFromHtml(html, film.Series, collector);
    }

    internal static async Task<string> ResolveZonaPathAsync(Film film, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(film.Id)) return string.Empty;
        if (film.Id.StartsWith("zona/", StringComparison.Ordinal))
        {
            string path = "/" + film.Id.Substring("zona/".Length);
            if (!FilmPathRx.IsMatch(path)) return string.Empty;
            bool pathSeries = path.StartsWith("/tvseries/", StringComparison.Ordinal);
            return pathSeries == film.Series ? path : string.Empty;
        }

        string idPrefix = film.Series ? "num-tv-" : "num-movie-";
        if (!film.Id.StartsWith(idPrefix, StringComparison.Ordinal)) return string.Empty;
        if (film.Year < 1900 || film.Year > 2100 || string.IsNullOrWhiteSpace(film.Title)) return string.Empty;
        string normalized = CatalogText.Normalized(film.Title);
        if (normalized.Length == 0) return string.Empty;

        (List<ZonaCard> cards, bool ok, _) = await ZonaCatalog
            .SearchPageAsync(film.Title, film.Year, 1, ct)
            .ConfigureAwait(false);
        if (!ok) return string.Empty;
        string found = string.Empty;
        foreach (ZonaCard card in cards)
        {
            if (card.Series != film.Series || card.Year != film.Year) continue;
            if (!string.Equals(CatalogText.Normalized(card.Title), normalized, StringComparison.Ordinal)) continue;
            if (!FilmPathRx.IsMatch(card.Path)) continue;
            bool pathSeries = card.Path.StartsWith("/tvseries/", StringComparison.Ordinal);
            if (pathSeries != film.Series) continue;
            if (found.Length > 0 && !string.Equals(found, card.Path, StringComparison.Ordinal)) return string.Empty;
            found = card.Path;
        }
        return found;
    }

    private static void AddZonaFromHtml(string html, bool series, Collector collector)
    {
        long videoId = FindZonaVideoId(html);
        if (videoId > 0)
        {
            string id = videoId.ToString(CultureInfo.InvariantCulture);
            string prefix = (videoId / 1000).ToString(CultureInfo.InvariantCulture);
            for (int frame = 1; frame <= ZonaFrameCount && collector.Count < MaxItems; frame++)
            {
                string number = frame.ToString("D5", CultureInfo.InvariantCulture);
                collector.Add("https://img-vibio.imgzona.video/" + prefix + "/" + id + "/frame" + number + ".jpg");
            }
        }
        if (!series) return;

        foreach (Match tagMatch in TagRx.Matches(html))
        {
            string tag = tagMatch.Value;
            if (!HasClass(tag, "entity-episode-img")) continue;
            string style = ReadAttr(tag, StyleRx);
            foreach (Match urlMatch in CssUrlRx.Matches(style))
            {
                string raw = urlMatch.Groups[1].Success
                    ? urlMatch.Groups[1].Value
                    : urlMatch.Groups[2].Success
                        ? urlMatch.Groups[2].Value
                        : urlMatch.Groups[3].Value;
                string candidate = CatalogText.HtmlDecode(raw).Trim();
                if (IsZonaEpisodePreviewUrl(candidate)) collector.Add(candidate);
                if (collector.Count >= MaxItems) return;
            }
        }
    }

    private static long FindZonaVideoId(string html)
    {
        foreach (Match tagMatch in TagRx.Matches(html))
        {
            string tag = tagMatch.Value;
            if (!HasClass(tag, "entity-player") || HasClass(tag, "promo")) continue;
            string raw = ReadAttr(tag, DataIdRx);
            if (!DigitsRx.IsMatch(raw)) continue;
            if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long id)) continue;
            if (id is < 1000 or > 9_999_999_999) continue;
            return id;
        }
        return 0;
    }

    private static bool IsZonaEpisodePreviewUrl(string url)
    {
        if (!TryParseHttps(url, out Uri uri)) return false;
        if (uri.Query.Length > 0) return false;
        if (!IsZonaImageHost(uri.Host)) return false;
        Match path = ZonaImagePathRx.Match(uri.AbsolutePath);
        return path.Success && path.Groups["kind"].Value == "bigthumb0" && PrefixMatches(path);
    }

    private static async Task AddAniLibertyAsync(int releaseId, Collector collector, CancellationToken ct)
    {
        string id = releaseId.ToString(CultureInfo.InvariantCulture);
        string url = AniLibertyCatalog.Api + "anime/releases/list?ids=" + id +
                     "&include=id,episodes.ordinal,episodes.release_id,episodes.preview";
        string raw = await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
        using JsonDocument document = JsonDocument.Parse(raw);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !CatalogText.TryProp(document.RootElement, "data", out JsonElement rows) ||
            rows.ValueKind != JsonValueKind.Array)
            return;

        int rowCount = Math.Min(rows.GetArrayLength(), 20);
        for (int rowIndex = 0; rowIndex < rowCount && collector.Count < MaxItems; rowIndex++)
        {
            JsonElement row = rows[rowIndex];
            if (row.ValueKind != JsonValueKind.Object || CatalogText.Int(row, "id") != releaseId) continue;
            if (!CatalogText.TryProp(row, "episodes", out JsonElement episodes) ||
                episodes.ValueKind != JsonValueKind.Array)
                continue;

            List<(int Ordinal, string Url)> previews = new();
            int count = Math.Min(episodes.GetArrayLength(), 500);
            for (int i = 0; i < count; i++)
            {
                JsonElement episode = episodes[i];
                if (episode.ValueKind != JsonValueKind.Object) continue;
                if (CatalogText.Int(episode, "release_id") != releaseId) continue;
                int ordinal = CatalogText.Int(episode, "ordinal");
                double exact = CatalogText.Dbl(episode, "ordinal", -1);
                if (ordinal < 1 || ordinal > 9999 || exact != ordinal) continue;
                JsonElement? preview = CatalogText.Object(episode, "preview");
                if (!preview.HasValue) continue;
                string path = CatalogText.Str(preview.Value, "preview");
                if (path.Length == 0) path = CatalogText.Str(preview.Value, "src");
                if (!CatalogText.IsLibertyPreviewPath(releaseId, path)) continue;
                string prefix = "/storage/releases/episodes/previews/" + id + "/" +
                                ordinal.ToString(CultureInfo.InvariantCulture) + "/";
                if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;
                if (!FullPreviewExtensionRx.IsMatch(path)) continue;
                previews.Add((ordinal, AniLibertyCatalog.Site + path));
            }
            previews.Sort((left, right) => left.Ordinal.CompareTo(right.Ordinal));
            foreach ((int _, string previewUrl) in previews)
            {
                collector.Add(previewUrl);
                if (collector.Count >= MaxItems) break;
            }
            return;
        }
    }

    private static async Task AddShikimoriAsync(int shikiId, Collector collector, CancellationToken ct)
    {
        string url = ShikimoriCatalog.Shiki + "/api/animes/" +
                     shikiId.ToString(CultureInfo.InvariantCulture) + "/screenshots";
        string raw = await GetShikiAsync(url, ct).ConfigureAwait(false);
        using JsonDocument document = JsonDocument.Parse(raw);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return;

        int count = Math.Min(document.RootElement.GetArrayLength(), 120);
        for (int i = 0; i < count && collector.Count < MaxItems; i++)
        {
            JsonElement row = document.RootElement[i];
            if (row.ValueKind != JsonValueKind.Object) continue;
            string path = CatalogText.Str(row, "original");
            if (!ShikiScreenshotRx.IsMatch(path)) continue;
            collector.Add(ShikimoriCatalog.Shiki + path);
        }
    }

    private static async Task<string> GetShikiAsync(string url, CancellationToken ct)
    {
        await ShikiGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            long wait = _lastShikiTicks + 160 - Environment.TickCount64;
            if (wait > 0) await Task.Delay((int)wait, ct).ConfigureAwait(false);
            try
            {
                return await CatalogHttp.GetAsync(url, CatalogFetchKind.Api, ct).ConfigureAwait(false);
            }
            finally
            {
                _lastShikiTicks = Environment.TickCount64;
            }
        }
        finally
        {
            ShikiGate.Release();
        }
    }

    private static bool TryParseHttps(string? url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrEmpty(url) || url.Length > 400) return false;
        if (!url.StartsWith("https://", StringComparison.Ordinal)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttps || parsed.Port != 443) return false;
        if (!string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Fragment)) return false;
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;
        uri = parsed;
        return true;
    }

    private static bool IsAllowedImageUrl(string url)
    {
        if (!TryParseHttps(url, out Uri uri)) return false;
        string host = uri.Host;
        if (string.Equals(host, "shikimori.io", StringComparison.OrdinalIgnoreCase))
            return ShikiScreenshotRx.IsMatch(uri.PathAndQuery);
        if (uri.Query.Length > 0) return false;
        Match zona = ZonaImagePathRx.Match(uri.AbsolutePath);
        if (zona.Success && IsZonaImageHost(host) && PrefixMatches(zona))
        {
            if (zona.Groups["kind"].Value == "bigthumb0") return true;
            return string.Equals(host, "img-vibio.imgzona.video", StringComparison.OrdinalIgnoreCase);
        }
        if (string.Equals(host, "aniliberty.top", StringComparison.OrdinalIgnoreCase))
            return LibertyPreviewPathRx.IsMatch(uri.AbsolutePath);
        return false;
    }

    private static bool IsZonaImageHost(string host)
    {
        return string.Equals(host, "img-vibio.imgzona.video", StringComparison.OrdinalIgnoreCase) ||
               ZonaPicHostRx.IsMatch(host);
    }

    private static bool PrefixMatches(Match path)
    {
        if (!long.TryParse(path.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
            return false;
        if (id < 1000) return false;
        string expected = (id / 1000).ToString(CultureInfo.InvariantCulture);
        return string.Equals(path.Groups["prefix"].Value, expected, StringComparison.Ordinal);
    }

    private static bool HasClass(string tag, string name)
    {
        string classes = ReadAttr(tag, ClassRx);
        if (classes.Length == 0) return false;
        string[] tokens = classes.Split(
            new[] { ' ', '\t', '\r', '\n', '\f' },
            StringSplitOptions.RemoveEmptyEntries);
        foreach (string token in tokens)
            if (string.Equals(token, name, StringComparison.Ordinal)) return true;
        return false;
    }

    private static string ReadAttr(string tag, Regex attr)
    {
        Match match = attr.Match(tag);
        if (!match.Success) return string.Empty;
        string value = match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Groups[2].Success
                ? match.Groups[2].Value
                : match.Groups[3].Value;
        return CatalogText.HtmlDecode(value);
    }

    private static Regex AttrRx(string name)
    {
        return new Regex(
            @"(?<![\w-])" + Regex.Escape(name) + @"\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'=<>`]+))",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private sealed class Collector
    {
        private readonly List<string> _items = new();
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
        private readonly HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);

        internal Collector(Film film)
        {
            Exclude(film.Poster);
            Exclude(film.Backdrop);
        }

        internal int Count => _items.Count;
        internal IReadOnlyList<string> Items => _items;

        internal void Add(string? raw)
        {
            if (_items.Count >= MaxItems || string.IsNullOrWhiteSpace(raw)) return;
            string url = raw.Trim();
            if (_excluded.Contains(url) || !IsAllowedImageUrl(url) || !_seen.Add(url)) return;
            _items.Add(url);
        }

        private void Exclude(string? raw)
        {
            if (!string.IsNullOrWhiteSpace(raw)) _excluded.Add(raw.Trim());
        }
    }
}
