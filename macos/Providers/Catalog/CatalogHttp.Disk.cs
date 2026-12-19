using System.Text.Json;

namespace Vesper;

internal static partial class CatalogHttp
{
    internal static bool Refresh { get; set; }
    internal static void TrimCache() => Prune(RawDir, 64, 44);
    private static RawDisk? ReadRaw(string json) => JsonSerializer.Deserialize(json, Wire.Default.RawDisk);
    private static string WriteRaw(RawDisk value) => JsonSerializer.Serialize(value, Wire.Default.RawDisk);
}
