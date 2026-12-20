using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Vesper;

internal static class CatalogText
{
    internal static string Normalized(string? value)
        => PlaybackCore.Call(new { op = "catalog.normalize", title = value ?? string.Empty }).GetProperty("title").GetString()!;

    internal static string HtmlDecode(string? value)
    {
        return string.IsNullOrEmpty(value) ? string.Empty : WebUtility.HtmlDecode(value);
    }

    internal static bool TryProp(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value)) return true;
        value = default;
        return false;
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
}
