using System.Windows;

namespace Vesper;

internal abstract partial class DownloadBackend
{
    internal static partial DownloadBackend CreateLive(Window owner) => new LiveDownloadBackend();
}

/// <summary>Боевые зависимости загрузок: torrent-сервис, диалог выбора файла и HLS-загрузчик.</summary>
internal sealed class LiveDownloadBackend : DownloadBackend
{
    internal LiveDownloadBackend()
    {
    }

    internal override async Task<StreamOption> RefreshOnlineAsync(StreamOption selected, CancellationToken ct)
    {
        try { return await DirectStreams.Default.RefreshAsync(selected, ct, SegmentedTransport.UserAgent).ConfigureAwait(false); }
        catch (CinemaPlayback.PageUnavailableException ex) { throw new DownloadException(ex.Message); }
    }

    internal override async Task<TorrentDownload> OpenTorrentAsync(Film film, int season, int episode, TorrentChoice choice,
        Func<IReadOnlyList<VideoFileChoice>, CancellationToken, Task<int?>> chooseVideo, CancellationToken ct)
    {
        TorrentSession? session = null;
        try
        {
            session = await TorrentService.OpenAsync(film, season, episode, choice,
                async (files, token) =>
                {
                    var mapped = new VideoFileChoice[files.Count];
                    for (int i = 0; i < files.Count; i++)
                    {
                        TorrentVideoChoice file = files[i];
                        mapped[i] = new VideoFileChoice(file.Index, file.Name, file.Size);
                    }
                    return await chooseVideo(mapped, token).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
            TorrentSession opened = session;
            session = null;
            try
            {
                return new TorrentDownload(opened.Url, opened.Length, opened.FileExtension, opened);
            }
            catch (Exception)
            {
                await opened.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DownloadException ex)
        {
            throw new DownloadException(ex.Message, ex);
        }
        catch (IOException ex)
        {
            throw new DownloadException(DownloadSources.SafeTorrentError(ex.Message), ex);
        }
        catch (ArgumentException ex)
        {
            throw new DownloadException(DownloadSources.SafeTorrentError(ex.Message), ex);
        }
        catch (Exception ex)
        {
            throw new DownloadException("Не удалось открыть раздачу", ex);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }

    internal override async Task<int?> ChooseTorrentVideoAsync(Window owner, string title, string episodeLabel,
        IReadOnlyList<VideoFileChoice> files, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || files is null || files.Count == 0) return null;
        try
        {
            return await owner.Dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested || owner.Dispatcher.HasShutdownStarted || owner.Dispatcher.HasShutdownFinished)
                    return (int?)null;
                var choices = new TorrentVideoChoice[files.Count];
                for (int i = 0; i < files.Count; i++)
                {
                    VideoFileChoice file = files[i];
                    choices[i] = new TorrentVideoChoice(file.Index, file.Name, file.Size);
                }
                var dialog = new TorrentVideoDialog(title, episodeLabel, choices, ct, true);
                if (owner.IsLoaded && owner.IsVisible)
                    dialog.Owner = owner;
                dialog.ShowDialog();
                if (dialog.SelectedIndex is not int selected || ct.IsCancellationRequested)
                    return (int?)null;
                foreach (VideoFileChoice file in files)
                {
                    if (file.Index == selected) return (int?)selected;
                }
                return (int?)null;
            });
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (InvalidOperationException) when (owner.Dispatcher.HasShutdownStarted || owner.Dispatcher.HasShutdownFinished)
        {
            return null;
        }
    }

    internal override Task SaveSegmentedAsync(Uri source, string tempPath, IProgress<long> bytes, CancellationToken ct)
        => SaveSegmentedAsync(source, tempPath, bytes, ct, 0);

    internal override Task SaveSegmentedAsync(Uri source, string tempPath, IProgress<long> bytes, CancellationToken ct,
        int preferredHeight) => SegmentedVideo.SaveAsync(source, tempPath, bytes, ct, preferredHeight);
}
