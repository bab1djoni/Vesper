using System.Text.Json;

namespace Vesper;

internal static class GalleryService
{
    internal static async Task<IReadOnlyList<string>> LoadAsync(Film film, CancellationToken ct, byte[]? release = null)
    {
        try
        {
            var result = await DesktopEngine.RunAsync(new { op = "gallery", transport = "client", film, release }, ct)
                .ConfigureAwait(false);
            return result.GetProperty("images").Deserialize<string[]>()!;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return []; }
    }
}
