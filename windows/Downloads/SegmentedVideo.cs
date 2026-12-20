namespace Vesper;

/// <summary>
/// Saves a clear VOD HLS stream as a real MP4 without transcoding.
/// Handles single-rendition playlists, highest compatible muxed master variants,
/// fragmented MP4 pass-through and MPEG-TS remuxing through the bundled LibVLC.
/// </summary>
internal static partial class SegmentedVideo
{
    internal const int MaxPlaylistBytes = 1024 * 1024;
    internal static readonly long MaxTotalMediaBytes = PlaybackCore.Call(new { op = "downloads.limits" }).GetProperty("hls").GetInt64();
    internal const long MaxSegmentBytes = 512L * 1024 * 1024;
    internal const int MaxFragmentBytes = 128 * 1024 * 1024;
    internal const int MaxMapBytes = 32 * 1024 * 1024;
    private const int MediaTimeoutSeconds = 120;

    internal static async Task SaveAsync(Uri source, string tempPath, IProgress<long>? bytes, CancellationToken ct,
        int preferredHeight = 0, Action? finalizing = null)
    {
        ct.ThrowIfCancellationRequested();
        if (source == null) throw new ArgumentNullException(nameof(source));
        if (tempPath == null) throw new ArgumentNullException(nameof(tempPath));
        string fullTemp = ValidateDestination(tempPath);
        DownloadSpace.Require(fullTemp, 0);
        SegmentedUrl.ValidateSyntax(source);
        if (!source.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unsupported source format; expected an HLS playlist");

        bool createdOutput = false;
        string? scratchDir = null;
        SegmentedTransport? transport = null;
        long downloaded = 0;
        try
        {
            transport = new SegmentedTransport();
            await transport.ValidateDestinationAsync(source, ct).ConfigureAwait(false);
            SegmentedText rootText = await transport.GetTextAsync(source, MaxPlaylistBytes, ct).ConfigureAwait(false);
            SegmentedHlsPlaylist root = SegmentedHlsParser.Parse(rootText.Text, rootText.FinalUri, preferredHeight);
            SegmentedHlsMedia media;
            if (root.IsMaster)
            {
                var candidates = root.Master!;
                if (candidates.Count == 0)
                    throw new SegmentedUnsupportedException(preferredHeight > 0
                        ? "Requested HLS quality is not available" : "No compatible muxed HLS variant");
                SegmentedHlsMedia? chosen = null;
                SegmentedUnsupportedException? lastUnsupported = null;
                foreach (Uri variant in candidates)
                {
                    ct.ThrowIfCancellationRequested();
                    SegmentedText variantText = await transport.GetTextAsync(variant, MaxPlaylistBytes, ct)
                        .ConfigureAwait(false);
                    try
                    {
                        SegmentedHlsPlaylist parsed = SegmentedHlsParser.Parse(variantText.Text, variantText.FinalUri);
                        if (parsed.IsMaster)
                            throw new SegmentedUnsupportedException("Nested master playlists are not supported");
                        chosen = parsed.Media!;
                        break;
                    }
                    catch (SegmentedUnsupportedException ex)
                    {
                        lastUnsupported = ex;
                    }
                }
                if (chosen == null)
                    throw lastUnsupported ?? new SegmentedUnsupportedException("No compatible muxed HLS variant");
                media = chosen;
            }
            else
            {
                media = root.Media!;
            }

            void OnBytes(int count)
            {
                downloaded += count;
                if (downloaded > MaxTotalMediaBytes) throw new IOException("HLS media exceeds size limit");
                bytes?.Report(downloaded);
            }

            if (media.IsFragmentedMp4)
            {
                if (media.MapUri == null) throw new IOException("Malformed HLS playlist: missing initialization map");
                long remainingMap = MaxTotalMediaBytes - downloaded;
                if (remainingMap <= 0) throw new IOException("HLS media exceeds size limit");
                int mapLimit = (int)Math.Min(MaxMapBytes, remainingMap);
                byte[] init = await transport.GetBytesAsync(media.MapUri, mapLimit, MediaTimeoutSeconds, ct, OnBytes)
                    .ConfigureAwait(false);
                if (init.Length == 0) throw new IOException("Empty MP4 init segment");
                SegmentedMp4Init info = SegmentedMp4Inspector.ParseInit(init);
                uint? lastSequence = null;
                FileStream output = new(fullTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                createdOutput = true;
                await using (output)
                {
                    DownloadSpace.Require(fullTemp, init.Length);
                    await output.WriteAsync(init.AsMemory(), ct).ConfigureAwait(false);
                    for (int i = 0; i < media.Segments.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long remaining = MaxTotalMediaBytes - downloaded;
                        if (remaining <= 0) throw new IOException("HLS media exceeds size limit");
                        int limit = (int)Math.Min(MaxFragmentBytes, remaining);
                        byte[] fragment = await transport
                            .GetBytesAsync(media.Segments[i].Url, limit, MediaTimeoutSeconds, ct, OnBytes)
                            .ConfigureAwait(false);
                        if (fragment.Length == 0) throw new IOException("Empty HLS segment");
                        lastSequence = SegmentedMp4Inspector.ValidateFragment(fragment, info, lastSequence);
                        DownloadSpace.Require(fullTemp, fragment.Length);
                        await output.WriteAsync(fragment.AsMemory(), ct).ConfigureAwait(false);
                    }
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                ct.ThrowIfCancellationRequested();
                finalizing?.Invoke();
                SegmentedMp4Inspector.ValidateFile(fullTemp, requireFragmented: true);
            }
            else
            {
                scratchDir = CreateScratchDirectory();
                string inputTs = Path.Combine(scratchDir, "input.ts");
                string outputMp4 = Path.Combine(scratchDir, "output.mp4");
                SegmentedTsValidator validator = new(media.Segments.Count);
                await using (FileStream ts = new(inputTs, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                                 FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    for (int i = 0; i < media.Segments.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        long remaining = MaxTotalMediaBytes - downloaded;
                        if (remaining <= 0) throw new IOException("HLS media exceeds size limit");
                        long limit = Math.Min(MaxSegmentBytes, remaining);
                        DownloadSpace.Require(inputTs, 0);
                        validator.BeginSegment(i);
                        await transport.DownloadAsync(media.Segments[i].Url, limit, MediaTimeoutSeconds, ct,
                            async chunk =>
                            {
                                if ((ts.Position >> 22) != ((ts.Position + chunk.Length) >> 22))
                                    DownloadSpace.Require(inputTs, 0);
                                validator.Feed(chunk.Span);
                                await ts.WriteAsync(chunk, ct).ConfigureAwait(false);
                            }, OnBytes).ConfigureAwait(false);
                        validator.EndSegment();
                    }
                    await ts.FlushAsync(ct).ConfigureAwait(false);
                }
                validator.EndStream();
                ct.ThrowIfCancellationRequested();
                finalizing?.Invoke();
                DownloadSpace.Require(outputMp4, downloaded, remux: true);
                DownloadSpace.Require(fullTemp, downloaded, remux: true);
                await SegmentedRemuxer.RemuxTsToMp4Async(inputTs, outputMp4, ct).ConfigureAwait(false);
                SegmentedMp4Inspector.ValidateFile(outputMp4, requireFragmented: false);
                TryDeleteFile(inputTs);
                DownloadSpace.Require(fullTemp, new FileInfo(outputMp4).Length);

                FileStream output = new(fullTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024,
                    FileOptions.Asynchronous);
                createdOutput = true;
                await using (output)
                {
                    await using FileStream input = new(outputMp4, FileMode.Open, FileAccess.Read, FileShare.Read,
                        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    byte[] buffer = new byte[64 * 1024];
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read <= 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
                SegmentedMp4Inspector.ValidateFile(fullTemp, requireFragmented: false);
            }
        }
        catch
        {
            if (createdOutput) TryDeleteFile(fullTemp);
            throw;
        }
        finally
        {
            transport?.Dispose();
            if (scratchDir != null) TryDeleteDirectory(scratchDir);
        }
    }

    private static string ValidateDestination(string tempPath)
    {
        if (string.IsNullOrWhiteSpace(tempPath)) throw new IOException("Destination path is empty");
        if (tempPath.IndexOf('\0') >= 0) throw new IOException("Destination path is invalid");
        if (!Path.IsPathFullyQualified(tempPath)) throw new IOException("Destination path must be absolute");
        string full;
        try
        {
            full = Path.GetFullPath(tempPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new IOException("Destination path is invalid", ex);
        }
        if (full.Length > 32767) throw new IOException("Destination path is too long");
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new IOException("Destination path is invalid");
        if (full.IndexOf(':', 2) >= 0) throw new IOException("Destination path is invalid");
        if (Directory.Exists(full)) throw new IOException("Destination path is a directory");
        if (!string.Equals(Path.GetExtension(full), ".part", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Destination path must end with .part");
        if (File.Exists(full)) throw new IOException("Destination path already exists");
        string? dir = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            throw new IOException("Destination directory does not exist");
        string name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.EndsWith(' ') || name.EndsWith('.'))
            throw new IOException("Destination path is invalid");
        foreach (char c in name)
        {
            if (c < 0x20 || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                throw new IOException("Destination path is invalid");
        }
        string stem = Path.GetFileNameWithoutExtension(full).ToUpperInvariant();
        if (IsReservedDeviceName(stem)) throw new IOException("Destination path is invalid");
        return full;
    }

    private static bool IsReservedDeviceName(string stem)
    {
        if (stem is "CON" or "PRN" or "AUX" or "NUL") return true;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] >= '1' && stem[3] <= '9')
            return true;
        return false;
    }

    private static string CreateScratchDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "Vesper", "Segmented");
        Directory.CreateDirectory(root);
        string dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void TryDeleteFile(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            catch (Exception)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                return;
            }
            catch (Exception)
            {
                Thread.Sleep(50);
            }
        }
    }
}
