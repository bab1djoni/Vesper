using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Text, URL, query and JSON helpers shared by the catalog sources.</summary>
internal static class CatalogText
{
    private static readonly Regex Control = new(@"[\p{Cc}]+", RegexOptions.Compiled);
    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex Punctuation = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);
    private static readonly Regex Tag = new(@"<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex Breaks = new(@"(?i)<br\s*/?>", RegexOptions.Compiled);
    private static readonly Regex BlockEnd = new(@"(?i)</(?:p|div|li|h[1-6])\s*>", RegexOptions.Compiled);
    private static readonly Regex BbTag = new(@"\[/?[A-Za-z_]+(?:=[^\]]+)?\]", RegexOptions.Compiled);
    private static readonly Regex MultipleNewLines = new(@"\n{3,}", RegexOptions.Compiled);
    private static readonly Regex WebLink = new(@"(?i)https?://\S+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Season = new(
        @"(?i)(?:^|\s)(?:сезон\s+(\d{1,2})|(\d{1,2})(?:-й|nd|rd|th|st)?\s+(?:сезон|season))(?:\s|$|[.:])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex YearParen = new(
        @"^(?<t>.+?)\s*\(\s*(?<y>(?:19|20)\d{2})\s*\)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex YearSpace = new(
        @"^(?<t>.+?\S)\s+(?<y>(?:19|20)\d{2})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ZonaPosterRx = new(
        @"\Ahttps://img\d{1,3}\.zonapic\.com/images/film_240/\d{1,8}/\d{1,10}\.jpg\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ZonaBackdropRx = new(
        @"\A(?:https://[a-z0-9-]{1,40}\.imgzona\.video/\d{1,8}/\d{1,10}/frame\d{1,6}\.jpg|https://img\d{1,3}\.zonapic\.com/images/backdrop_(?:640|1280)/\d{1,8}/\d{1,10}\.jpg)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ShikiPosterRx = new(
        @"\A(?:/system/animes/original/(?<id>\d{1,9})|/uploads/poster/animes/(?<id>\d{1,9})/main(?:_alt)?-[a-f0-9]{32})\.(?:jpg|jpeg|png|webp)(?:\?\d+)?\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static string Fold(string? value)
    {
        return (value ?? string.Empty).ToLowerInvariant().Replace('ё', 'е').Trim();
    }

    internal static string Normalized(string? value)
    {
        return Punctuation.Replace(Fold(value), " ").Trim();
    }

    internal static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        string text = value.Replace('\u00a0', ' ');
        text = Control.Replace(text, " ");
        return Space.Replace(text, " ").Trim();
    }

    internal static string HtmlDecode(string? value)
    {
        return string.IsNullOrEmpty(value) ? string.Empty : WebUtility.HtmlDecode(value);
    }

    internal static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= max ? value : value.Substring(0, max).TrimEnd();
    }

    /// <summary>Cleans multiline text, keeps paragraphs and rejects web links in descriptions.</summary>
    internal static string Overview(string? raw, int max = 3000)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string source = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\u00a0', ' ');
        StringBuilder filtered = new(source.Length);
        foreach (char ch in source)
        {
            if (ch == '\n' || ch == '\t' || !char.IsControl(ch)) filtered.Append(ch);
        }
        string[] lines = WebLink.Replace(filtered.ToString(), string.Empty).Split('\n');
        List<string> cleaned = new(lines.Length);
        foreach (string line in lines) cleaned.Add(Space.Replace(line, " ").Trim());
        string joined = MultipleNewLines.Replace(string.Join("\n", cleaned), "\n\n").Trim();
        return Truncate(joined, max);
    }

    /// <summary>Converts a small HTML fragment to safe plain text.</summary>
    internal static string PlainText(string? html, int max = 3000)
    {
        if (string.IsNullOrWhiteSpace(html)) return string.Empty;
        string text = Breaks.Replace(html, "\n");
        text = BlockEnd.Replace(text, "\n");
        text = Tag.Replace(text, " ");
        text = HtmlDecode(text);
        return Overview(text, max);
    }

    internal static string StripBb(string? raw, int max = 3000)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string text = BbTag.Replace(raw, string.Empty).Replace("[[", string.Empty).Replace("]]", string.Empty);
        return Overview(text, max);
    }

    internal static int SeasonOf(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 1;
        Match match = Season.Match(text);
        if (!match.Success) return 1;
        string digits = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        if (!int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)) return 1;
        return number is >= 1 and <= 99 ? number : 1;
    }

    /// <summary>
    /// Splits a trailing release year from the title. A single four-digit query such as "1917"
    /// stays a title, matching Android's ReleaseFeed.queryYear behavior.
    /// </summary>
    internal static bool TryParseQuery(string? query, out string text, out int year)
    {
        text = string.Empty;
        year = 0;
        string raw = Clean(query);
        if (raw.Length > 120) raw = raw.Substring(0, 120).Trim();
        if (raw.Length == 0) return false;

        int latest = DateTime.Now.Year + 2;
        foreach (Regex pattern in new[] { YearParen, YearSpace })
        {
            Match match = pattern.Match(raw);
            if (!match.Success) continue;
            string title = match.Groups["t"].Value.Trim();
            if (!int.TryParse(match.Groups["y"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y)) continue;
            if (y < 1900 || y > latest || title.Length == 0) continue;
            if (!title.Any(char.IsLetterOrDigit)) continue;
            text = title;
            year = y;
            return true;
        }
        text = raw;
        return true;
    }

    internal static List<string> Tokens(string? text)
    {
        string normalized = Normalized(text);
        if (normalized.Length == 0) return new List<string>();
        return normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToList();
    }

    internal static bool ContainsAll(string? haystackNormalized, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0) return true;
        string haystack = haystackNormalized ?? string.Empty;
        foreach (string token in tokens)
            if (!haystack.Contains(token, StringComparison.Ordinal)) return false;
        return true;
    }

    internal static bool IsZonaPoster(string? url)
    {
        return !string.IsNullOrEmpty(url) && url.Length <= 300 && ZonaPosterRx.IsMatch(url);
    }

    internal static bool IsZonaBackdrop(string? url)
    {
        return !string.IsNullOrEmpty(url) && url.Length <= 300 && ZonaBackdropRx.IsMatch(url);
    }

    /// <summary>zona.plus publishes both 640x360 and 1280x720 variants of the same frame.</summary>
    internal static string UpgradeZonaBackdrop(string? url)
    {
        if (string.IsNullOrEmpty(url) || !IsZonaBackdrop(url)) return string.Empty;
        if (url.Contains("/images/backdrop_640/", StringComparison.Ordinal))
        {
            string wide = url.Replace("/images/backdrop_640/", "/images/backdrop_1280/", StringComparison.Ordinal);
            if (IsZonaBackdrop(wide)) return wide;
        }
        return url;
    }

    internal static bool IsLibertyPosterPath(int releaseId, string? path)
    {
        if (releaseId <= 0 || string.IsNullOrEmpty(path) || path.Length > 200) return false;
        return Regex.IsMatch(path,
            @"\A/storage/releases/posters/" + releaseId.ToString(CultureInfo.InvariantCulture) +
            @"/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|webp|png)\z", RegexOptions.CultureInvariant);
    }

    internal static bool IsLibertyPreviewPath(int releaseId, string? path)
    {
        if (releaseId <= 0 || string.IsNullOrEmpty(path) || path.Length > 240) return false;
        return Regex.IsMatch(path,
            @"\A/storage/releases/episodes/previews/" + releaseId.ToString(CultureInfo.InvariantCulture) +
            @"/[0-9]{1,4}/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|webp|png)\z", RegexOptions.CultureInvariant);
    }

    internal static bool IsLibertyBackgroundPath(int releaseId, string? path)
    {
        if (releaseId <= 0 || string.IsNullOrEmpty(path) || path.Length > 220) return false;
        return Regex.IsMatch(path,
            @"\A/storage/releases/background-covers/" + releaseId.ToString(CultureInfo.InvariantCulture) +
            @"/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|webp|png)\z", RegexOptions.CultureInvariant);
    }

    internal static string ShikiPosterUrl(int id, string? path)
    {
        if (id <= 0 || string.IsNullOrEmpty(path)) return string.Empty;
        Match match = ShikiPosterRx.Match(path);
        if (!match.Success || match.Groups["id"].Value != id.ToString(CultureInfo.InvariantCulture)) return string.Empty;
        int query = path.IndexOf('?');
        return "https://shikimori.io" + (query >= 0 ? path.Substring(0, query) : path);
    }

    internal static bool IsAllowedImageUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || url.Length > 400) return false;
        if (IsZonaPoster(url) || IsZonaBackdrop(url)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        string host = uri.Host;
        if (host == "pic.rtbcdn.ru")
            return url.StartsWith("https://pic.rtbcdn.ru/", StringComparison.OrdinalIgnoreCase)
                && uri.Fragment.Length == 0 && uri.AbsolutePath.Length > 1;
        if (host == "aniliberty.top")
            return IsLibertyPosterPathFromUrl(uri) || IsLibertyPreviewPathFromUrl(uri) || IsLibertyBackgroundPathFromUrl(uri);
        if (host == "shikimori.io")
            return ShikiPosterRx.IsMatch(uri.AbsolutePath);
        if (host == "smotret-anime.org")
            return uri.AbsolutePath.StartsWith("/posters/", StringComparison.Ordinal) && uri.AbsolutePath.Length < 120;
        return false;
    }

    private static bool IsLibertyPosterPathFromUrl(Uri uri)
    {
        Match m = Regex.Match(uri.AbsolutePath, @"\A/storage/releases/posters/(\d{1,9})/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|webp|png)\z");
        return m.Success && IsLibertyPosterPath(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), uri.AbsolutePath);
    }

    private static bool IsLibertyPreviewPathFromUrl(Uri uri)
    {
        Match m = Regex.Match(uri.AbsolutePath, @"\A/storage/releases/episodes/previews/(\d{1,9})/[0-9]{1,4}/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|webp|png)\z");
        return m.Success && IsLibertyPreviewPath(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), uri.AbsolutePath);
    }

    private static bool IsLibertyBackgroundPathFromUrl(Uri uri)
    {
        Match m = Regex.Match(uri.AbsolutePath, @"\A/storage/releases/background-covers/(\d{1,9})/[0-9A-Za-z_-]{1,95}\.(?:jpg|jpeg|webp|png)\z");
        return m.Success && IsLibertyBackgroundPath(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), uri.AbsolutePath);
    }

    internal static bool TryProp(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
    }

    internal static JsonElement? Object(JsonElement parent, string name)
    {
        if (TryProp(parent, name, out JsonElement value) && value.ValueKind == JsonValueKind.Object) return value;
        return null;
    }

    internal static string Str(JsonElement parent, string name)
    {
        if (!TryProp(parent, name, out JsonElement value)) return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty
        };
    }

    internal static string Str(JsonElement? parent, string name)
    {
        return parent.HasValue ? Str(parent.Value, name) : string.Empty;
    }

    internal static int Int(JsonElement parent, string name, int fallback = 0)
    {
        if (!TryProp(parent, name, out JsonElement value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out int number)) return number;
            if (value.TryGetDouble(out double d) && d >= int.MinValue && d <= int.MaxValue) return (int)d;
            return fallback;
        }
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        return fallback;
    }

    internal static double Dbl(JsonElement parent, string name, double fallback = 0)
    {
        if (!TryProp(parent, name, out JsonElement value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)) return number;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;
        return fallback;
    }

    internal static bool Bool(JsonElement parent, string name, bool fallback)
    {
        if (!TryProp(parent, name, out JsonElement value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => fallback
        };
    }

    internal static double ClampRating(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0) return 0;
        return Math.Min(10, value);
    }

    internal static string Attr(string tag, string name)
    {
        Match match = Regex.Match(tag, "\\b" + Regex.Escape(name) + "=\"([^\"]*)\"", RegexOptions.CultureInvariant);
        return match.Success ? HtmlDecode(match.Groups[1].Value) : string.Empty;
    }
}
