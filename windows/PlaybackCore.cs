using System.Runtime.InteropServices;
using System.Text.Json;

namespace Vesper;

internal static class PlaybackCore
{
    internal static int ProviderExchangeSeconds => Call(new { op = "provider.policy" }).GetProperty("exchange").GetInt32();

    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [DllImport("vesper_playback", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern IntPtr vesper_decide(byte[] input, nuint length);

    [DllImport("vesper_playback", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern void vesper_release(IntPtr reply);

    [DllImport("vesper_playback", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern byte vesper_store_poster(byte[] input, nuint length, byte[] data, nuint size);

    internal static string? ArtworkUrl(string? url)
        => string.IsNullOrEmpty(url) ? null : Call(new { op = "poster.resolve", url }).GetProperty("url").GetString();

    internal static bool StorePoster(object request, byte[] bytes)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(request, Options);
        return vesper_store_poster(input, (nuint)input.Length, bytes, (nuint)bytes.Length) != 0;
    }

    [DllImport("vesper_playback", CallingConvention = CallingConvention.Cdecl)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories)]
    private static extern IntPtr vesper_storage_save(byte[] metadata, nuint length, byte[] data, nuint size);

    internal static JsonElement Call(object request, byte[]? content = null)
    {
        var input = JsonSerializer.SerializeToUtf8Bytes(request, Options);
        var result = content == null
            ? vesper_decide(input, (nuint)input.Length)
            : vesper_storage_save(input, (nuint)input.Length, content, (nuint)content.Length);
        if (result == IntPtr.Zero)
            throw new InvalidDataException("Некорректный запрос к модулю воспроизведения");
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(Marshal.PtrToStringUTF8(result)!);
        }
        finally
        {
            vesper_release(result);
        }
    }
}
