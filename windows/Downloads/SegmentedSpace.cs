namespace Vesper;

internal sealed class InsufficientSpaceException() : IOException("Недостаточно места на диске");

internal static class DownloadSpace
{
    internal static Func<string, long?>? FreeOverride { get; set; }

    internal static void Require(string path, long bytes, bool remux = false)
    {
        if (bytes < 0) throw new ArgumentOutOfRangeException(nameof(bytes));
        long? free;
        try
        {
            free = FreeOverride != null ? FreeOverride(path)
                : new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        // Some providers (e.g. network shares) cannot report their quota.
        // Leave the actual write and cleanup path in charge in that case.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return; }
        if (free is null or < 0) return;
        var result = PlaybackCore.Call(new { op = "downloads.space", free, bytes, remux });
        if (!result.GetProperty("allowed").GetBoolean()) throw new InsufficientSpaceException();
    }
}
