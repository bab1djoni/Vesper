namespace Vesper;

/// <summary>
/// Открытый torrent-поток: URL для LibVLC и освобождение моста вместе с процессом движка.
/// </summary>
public sealed class TorrentSession : IAsyncDisposable
{
    private readonly PlaybackBridge bridge;
    private readonly TorrentPlayback playback;
    private int disposed;

    internal TorrentSession(TorrentPlayback playback, PlaybackBridge bridge, string fileExtension)
    {
        this.playback = playback;
        this.bridge = bridge;
        Url = bridge.Url;
        FileExtension = fileExtension;
    }

    /// <summary>Локальный адрес потока со случайным портом и секретным путём.</summary>
    public string Url { get; }

    /// <summary>Расширение выбранного видео с точкой в нижнем регистре или пустая строка.</summary>
    internal string FileExtension { get; }

    internal long Length => playback.Length;
    internal void SetDuration(long duration) => Interlocked.Exchange(ref playback.DurationMs, duration);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        ValueTask bridgeDispose = bridge.DisposeAsync();
        ValueTask playbackDispose = playback.DisposeAsync();
        await bridgeDispose.ConfigureAwait(false);
        await playbackDispose.ConfigureAwait(false);
    }
}
