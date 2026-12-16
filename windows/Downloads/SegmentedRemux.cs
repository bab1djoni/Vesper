using LibVLCSharp.Shared;

namespace Vesper;

internal static class SegmentedRemuxer
{
    private static readonly object InitLock = new();
    private static bool _coreInitialized;
    private static readonly TimeSpan RemuxTimeout = TimeSpan.FromMinutes(10);

    private static void EnsureCore()
    {
        lock (InitLock)
        {
            if (_coreInitialized) return;
            string dir = Path.Combine(AppContext.BaseDirectory, "libvlc", "win-x64");
            try
            {
                if (File.Exists(Path.Combine(dir, "libvlc.dll"))) Core.Initialize(dir);
                else Core.Initialize();
                _coreInitialized = true;
            }
            catch (Exception ex)
            {
                throw new IOException("MP4 remuxer is unavailable", ex);
            }
        }
    }

    internal static async Task RemuxTsToMp4Async(string tsPath, string mp4Path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureCore();
        LibVLC? libVlc = null;
        Media? media = null;
        MediaPlayer? player = null;
        TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int stopRequested = 0;
        try
        {
            libVlc = new LibVLC("--no-video-title-show", "--aout=dummy", "--vout=dummy", "--no-osd", "--quiet");
            player = new MediaPlayer(libVlc);
            player.EndReached += (_, _) => completion.TrySetResult(true);
            player.EncounteredError += (_, _) => completion.TrySetResult(false);
            player.Stopped += (_, _) =>
            {
                if (Volatile.Read(ref stopRequested) == 0) completion.TrySetResult(false);
            };

            string dst = mp4Path.Replace('\\', '/');
            string[] options =
            {
                ":sout=#std{access=file,mux=mp4,dst=\"" + dst + "\"}",
                ":sout-all"
            };
            media = new Media(libVlc, new Uri(Path.GetFullPath(tsPath)).AbsoluteUri, FromType.FromLocation, options);
            if (!player.Play(media)) throw new IOException("MP4 remux failed to start");

            using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(RemuxTimeout);
            Task delay = Task.Delay(Timeout.InfiniteTimeSpan, waitCts.Token);
            Task finished = await Task.WhenAny(completion.Task, delay).ConfigureAwait(false);
            if (finished != completion.Task)
            {
                Volatile.Write(ref stopRequested, 1);
                ct.ThrowIfCancellationRequested();
                throw new IOException("MP4 remux timed out");
            }
            bool ok = await completion.Task.ConfigureAwait(false);
            Volatile.Write(ref stopRequested, 1);
            if (!ok) throw new IOException("MP4 remux failed");
        }
        finally
        {
            Volatile.Write(ref stopRequested, 1);
            await Task.Run(() =>
            {
                if (player == null) return;
                try { player.Stop(); } catch (Exception) { }
            }).ConfigureAwait(false);
            try { media?.Dispose(); } catch (Exception) { }
            try { player?.Dispose(); } catch (Exception) { }
            try { libVlc?.Dispose(); } catch (Exception) { }
        }
    }
}
