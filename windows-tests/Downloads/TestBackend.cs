using System.Net.Http;
using System.Windows;

namespace Vesper;

internal abstract partial class DownloadBackend
{
    internal static partial DownloadBackend CreateLive(Window owner) => new TestBackend();
}

/// <summary>Заменяет движок, диалог и HLS-загрузчик в изолированных тестах.</summary>
internal sealed class TestBackend : DownloadBackend
{
    internal override bool AutoShowWindow => false;
    internal Func<StreamOption, CancellationToken, Task<StreamOption>>? Refresh { get; set; }
    internal override Task<StreamOption> RefreshOnlineAsync(StreamOption selected, CancellationToken ct)
        => Refresh?.Invoke(selected, ct) ?? base.RefreshOnlineAsync(selected, ct);

    internal Func<HttpMessageHandler>? PublicHandlerFactory { get; set; }
    internal Func<HttpMessageHandler>? LoopbackHandlerFactory { get; set; }
    internal Func<Film, int, int, TorrentChoice, Func<IReadOnlyList<VideoFileChoice>, CancellationToken, Task<int?>>, CancellationToken, Task<TorrentDownload>>? OpenTorrentHandler { get; set; }
    internal Func<Window, string, string, IReadOnlyList<VideoFileChoice>, CancellationToken, Task<int?>>? ChooseHandler { get; set; }
    internal Func<Uri, string, IProgress<long>, CancellationToken, Task>? SaveSegmentedHandler { get; set; }

    internal List<(Film Film, int Season, int Episode, TorrentChoice Choice)> OpenCalls { get; } = new();
    internal List<(string Title, string EpisodeLabel, IReadOnlyList<VideoFileChoice> Files)> ChooseCalls { get; } = new();
    internal List<(Uri Source, string TempPath)> SegmentedCalls { get; } = new();
    internal int PublicHandlerCalls;
    internal int LoopbackHandlerCalls;

    internal override HttpMessageHandler CreatePublicHttpHandler()
    {
        Interlocked.Increment(ref PublicHandlerCalls);
        return PublicHandlerFactory is not null ? PublicHandlerFactory() : DownloadHttp.CreatePublicHandler();
    }

    internal override HttpMessageHandler CreateLoopbackHttpHandler()
    {
        Interlocked.Increment(ref LoopbackHandlerCalls);
        return LoopbackHandlerFactory is not null ? LoopbackHandlerFactory() : DownloadHttp.CreateLoopbackHandler();
    }

    internal override async Task<TorrentDownload> OpenTorrentAsync(Film film, int season, int episode, TorrentChoice choice,
        Func<IReadOnlyList<VideoFileChoice>, CancellationToken, Task<int?>> chooseVideo, CancellationToken ct)
    {
        lock (OpenCalls) OpenCalls.Add((film, season, episode, choice));
        if (OpenTorrentHandler is null) throw new DownloadException("Не удалось открыть раздачу");
        return await OpenTorrentHandler(film, season, episode, choice, chooseVideo, ct).ConfigureAwait(false);
    }

    internal override async Task<int?> ChooseTorrentVideoAsync(Window owner, string title, string episodeLabel,
        IReadOnlyList<VideoFileChoice> files, CancellationToken ct)
    {
        lock (ChooseCalls) ChooseCalls.Add((title, episodeLabel, files.ToArray()));
        if (ChooseHandler is null) return null;
        return await ChooseHandler(owner, title, episodeLabel, files, ct).ConfigureAwait(false);
    }

    internal override async Task SaveSegmentedAsync(Uri source, string tempPath, IProgress<long> bytes, CancellationToken ct,
        int preferredHeight, Action? finalizing)
    {
        lock (SegmentedCalls) SegmentedCalls.Add((source, tempPath));
        if (SaveSegmentedHandler is null) throw new DownloadException("Сохранение HLS-видео недоступно");
        await SaveSegmentedHandler(source, tempPath, bytes, ct);
        finalizing?.Invoke();
    }
}

/// <summary>Заглушка окна списка: в тестах окно не создаётся и не показывается.</summary>
internal sealed class DownloadsWindow : Window
{
    internal DownloadsWindow(DownloadManager manager)
    {
        _ = manager;
    }
}
