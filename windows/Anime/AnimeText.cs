using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal static class AnimeText
{
    internal static string Clean(string? value) =>
        Regex.Replace(value ?? "", @"[\s\p{Cc}]+", " ").Trim();

    internal static bool TryGetProperty(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value))
            return true;
        value = default;
        return false;
    }

    internal static bool Has(JsonElement parent, string name) =>
        TryGetProperty(parent, name, out _);

    internal static string Str(JsonElement parent, string name) =>
        TryGetProperty(parent, name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
