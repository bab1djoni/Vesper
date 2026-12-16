using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

/// <summary>Shared text, URL-encoding and JSON helpers for the anime resolvers.</summary>
internal static class AnimeText
{
    private static readonly Regex Control = new(@"[\p{Cc}]+", RegexOptions.Compiled);
    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex Punctuation = new(@"[^\p{L}\p{Nd}]+", RegexOptions.Compiled);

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

    /// <summary>Same original-title fallback as Android's CinemaWeb.original(Film).</summary>
    internal static string OriginalOf(Film film)
    {
        string original = (film.Original ?? string.Empty).Trim();
        if (original.Length > 0 && original.Length <= 180) return original;
        return film.Title ?? string.Empty;
    }

    /// <summary>Java URLEncoder.encode(value, "UTF-8"): space becomes '+', then hex is uppercase.</summary>
    internal static string JavaUrlEncode(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        StringBuilder output = new(bytes.Length * 2);
        foreach (byte b in bytes)
        {
            if (b >= 'a' && b <= 'z' || b >= 'A' && b <= 'Z' || b >= '0' && b <= '9' ||
                b == '-' || b == '_' || b == '.' || b == '*')
            {
                output.Append((char)b);
            }
            else if (b == ' ')
            {
                output.Append('+');
            }
            else
            {
                output.Append('%');
                output.Append(((b >> 4) & 0xF).ToString("X", CultureInfo.InvariantCulture));
                output.Append((b & 0xF).ToString("X", CultureInfo.InvariantCulture));
            }
        }
        return output.ToString();
    }

    internal static string EscapeQuery(string? value)
    {
        return JavaUrlEncode(value).Replace("+", "%20", StringComparison.Ordinal);
    }

    internal static bool TryGetProperty(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    internal static bool Has(JsonElement parent, string name)
    {
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out _);
    }

    internal static JsonElement? Object(JsonElement parent, string name)
    {
        if (TryGetProperty(parent, name, out JsonElement value) && value.ValueKind == JsonValueKind.Object)
            return value;
        return null;
    }

    internal static string Str(JsonElement parent, string name)
    {
        if (!TryGetProperty(parent, name, out JsonElement value)) return string.Empty;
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
        if (!TryGetProperty(parent, name, out JsonElement value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out int number)) return number;
            if (value.TryGetDouble(out double d) && d >= int.MinValue && d <= int.MaxValue)
                return (int)d;
            return fallback;
        }
        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            return parsed;
        return fallback;
    }

    internal static int Int(JsonElement? parent, string name, int fallback = 0)
    {
        return parent.HasValue ? Int(parent.Value, name, fallback) : fallback;
    }

    internal static double Double(JsonElement parent, string name, double fallback = 0)
    {
        if (!TryGetProperty(parent, name, out JsonElement value)) return fallback;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number))
            return number;
        if (value.ValueKind == JsonValueKind.String &&
            double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
            return parsed;
        return fallback;
    }

    internal static double Double(JsonElement? parent, string name, double fallback = 0)
    {
        return parent.HasValue ? Double(parent.Value, name, fallback) : fallback;
    }

    internal static bool Bool(JsonElement parent, string name, bool fallback)
    {
        if (!TryGetProperty(parent, name, out JsonElement value)) return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(value.GetString(), out bool parsed) ? parsed : fallback,
            _ => fallback
        };
    }

    internal static bool Bool(JsonElement? parent, string name, bool fallback)
    {
        return parent.HasValue ? Bool(parent.Value, name, fallback) : fallback;
    }
}
