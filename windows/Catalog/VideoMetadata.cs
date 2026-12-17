using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vesper;

internal static class VideoMetadata
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    internal static readonly Regex Excluded = new(
        @"\b(трейлер|тизер|обзор|пересказ|нарезка|отрывок|реакция|интервью|саундтрек|trailer|teaser|shorts|review|recap|soundtrack)\b", Options);
    internal static readonly Regex Voice = new(
        @"\b(дубляж|дублированный|оригинал|original|закадровый|с тифлокомментариями|кубик в кубе|lostfilm|newstudio|hdrezka studio|alexfilm|coldfilm)\b", Options);

    internal static bool Flag(JsonElement e, string key, bool expected = true) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value)
        && value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);

    internal static string Text(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
}
