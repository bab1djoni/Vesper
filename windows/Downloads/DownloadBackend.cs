using System.Windows;

namespace Vesper;

/// <summary>Файл раздачи в виде, не зависящем от torrent-сервиса.</summary>
internal sealed record VideoFileChoice(int Index, string Name, long Size);

/// <summary>Открытый локальный поток раздачи; освобождает сессию движка.</summary>
internal sealed class TorrentDownload : IAsyncDisposable
{
    private readonly IAsyncDisposable? owner;

    internal TorrentDownload(string url, long length, string fileExtension, IAsyncDisposable? owner = null)
    {
        Url = url ?? string.Empty;
        Length = length;
        FileExtension = fileExtension ?? string.Empty;
        this.owner = owner;
    }

    internal string Url { get; }
    internal long Length { get; }
    internal string FileExtension { get; }

    public ValueTask DisposeAsync() => owner is null ? ValueTask.CompletedTask : owner.DisposeAsync();
}

/// <summary>
/// Границы с внешним миром: torrent-движок, диалог выбора файла, HLS-загрузчик и HTTP-обработчики.
/// Боевая реализация лежит в LiveDownloadBackend.cs; тесты подменяют её.
/// </summary>
internal abstract partial class DownloadBackend
{
    internal virtual bool AutoShowWindow => true;

    internal virtual Task<StreamOption> RefreshOnlineAsync(StreamOption selected, CancellationToken ct)
        => Task.FromResult(selected);

    internal virtual HttpMessageHandler CreatePublicHttpHandler() => DownloadHttp.CreatePublicHandler();

    internal virtual HttpMessageHandler CreateLoopbackHttpHandler() => DownloadHttp.CreateLoopbackHandler();

    internal abstract Task<TorrentDownload> OpenTorrentAsync(Film film, int season, int episode, TorrentChoice choice,
        Func<IReadOnlyList<VideoFileChoice>, CancellationToken, Task<int?>> chooseVideo, CancellationToken ct);

    internal abstract Task<int?> ChooseTorrentVideoAsync(Window owner, string title, string episodeLabel,
        IReadOnlyList<VideoFileChoice> files, CancellationToken ct);

    internal virtual Task SaveSegmentedAsync(Uri source, string tempPath, IProgress<long> bytes, CancellationToken ct)
        => throw new DownloadException("Сохранение HLS-видео недоступно");

    internal virtual Task SaveSegmentedAsync(Uri source, string tempPath, IProgress<long> bytes, CancellationToken ct,
        int preferredHeight) => SaveSegmentedAsync(source, tempPath, bytes, ct);

    internal static partial DownloadBackend CreateLive(Window owner);
}
