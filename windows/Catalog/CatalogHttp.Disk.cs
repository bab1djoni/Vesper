using System.Text.Encodings.Web;
using System.Text.Json;

namespace Vesper;

internal static partial class CatalogHttp
{
    internal static bool Refresh => false;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };
    private static int _writes;

    private static RawDisk? ReadRaw(string json) => JsonSerializer.Deserialize<RawDisk>(json, JsonOptions);
    private static string WriteRaw(RawDisk value) => JsonSerializer.Serialize(value, JsonOptions);

    static partial void AfterWrite()
    {
        if (Interlocked.Increment(ref _writes) % 24 == 0) Prune(RawDir, 320, 256);
    }
}
