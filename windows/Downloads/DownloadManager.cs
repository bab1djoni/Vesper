using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;

namespace Vesper;

/// <summary>
/// Общий фоновый список загрузок: онлайн MP4/HLS и видео из раздач.
/// Окно списка немодальное, принадлежит главному окну и прячется по закрытию, не отменяя задачи.
/// </summary>
internal sealed class DownloadManager
{
    private static readonly Regex QualityPattern = new(
        @"(?<![0-9])(2160|1440|1080|720|576|480|360|240)p(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly Window owner;
    private readonly DownloadBackend backend;
    private readonly Dispatcher dispatcher;
    private readonly ObservableCollection<DownloadItem> items = new();
    private readonly object gate = new();
    private readonly Dictionary<string, Job> activeByKey = new(StringComparer.Ordinal);
    private readonly HashSet<Task> runningTasks = new();
    private readonly CancellationTokenSource lifetime = new();

    private DownloadsWindow? window;
    private Task? stopTask;
    private int stopped;

    internal bool IsStopping => Volatile.Read(ref stopped) != 0;

    internal DownloadManager(Window owner)
        : this(owner, DownloadBackend.CreateLive(owner), null)
    {
    }

    internal DownloadManager(Window owner, DownloadBackend backend)
        : this(owner, backend, null)
    {
    }

    internal DownloadManager(Window owner, DownloadBackend backend, string? downloadsDirectory)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        DownloadDirectory = string.IsNullOrWhiteSpace(downloadsDirectory)
            ? StateStore.DownloadDirectory ?? DownloadFiles.DefaultDirectory
            : downloadsDirectory;
        dispatcher = owner.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    internal ObservableCollection<DownloadItem> Items => items;

    internal string DownloadDirectory { get; private set; }

    internal event EventHandler? DownloadDirectoryChanged;

    internal static string DefaultDownloadsDirectory => DownloadFiles.DefaultDirectory;

    internal async Task ChangeDownloadDirectoryAsync(string? directory)
    {
        dispatcher.VerifyAccess();
        if (directory is not null)
            directory = await Task.Run(() => DownloadFiles.CheckDestination(directory));
        if (IsStopping) return;
        if (string.Equals(directory, DefaultDownloadsDirectory, StringComparison.OrdinalIgnoreCase))
            directory = null;
        if (!StateStore.SaveDownloadDirectory(directory))
            throw new DownloadException("Не удалось сохранить настройку. Папка загрузок не изменилась.");
        DownloadDirectory = directory ?? DefaultDownloadsDirectory;
        DownloadDirectoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private sealed class Job
    {
        internal Job(string key, DownloadItem item, CancellationTokenSource cts, string directory)
        {
            Key = key;
            Item = item;
            Cts = cts;
            Directory = directory;
        }

        internal string Key { get; }
        internal DownloadItem Item { get; }
        internal CancellationTokenSource Cts { get; }
        internal string Directory { get; }
        internal Task? Task { get; set; }
        internal long LastProgressTick;
        internal int AcceptProgress = 1;
        internal int Finished;
    }

    public void Show()
    {
        if (!dispatcher.CheckAccess())
        {
            try
            {
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                    dispatcher.BeginInvoke(new Action(Show));
            }
            catch (Exception)
            {
            }
            return;
        }
        if (Volatile.Read(ref stopped) != 0) return;
        try
        {
            if (window is null)
            {
                DownloadsWindow created = new DownloadsWindow(this);
                window = created;
                if (owner.IsLoaded && owner.IsVisible)
                    created.Owner = owner;
                created.Closed += (_, _) =>
                {
                    if (ReferenceEquals(window, created)) window = null;
                };
            }
            if (owner.IsLoaded && owner.IsVisible && !ReferenceEquals(window.Owner, owner))
                window.Owner = owner;
            if (!window.IsVisible)
                window.Show();
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
        }
        catch (Exception)
        {
            // Сбой окна не должен терять запущенные загрузки.
        }
    }

    public void StartOnline(Film film, int season, int episode, StreamOption option)
    {
        if (film is null || option is null) return;
        if (!dispatcher.CheckAccess())
        {
            QueueOnUi(() => StartOnline(film, season, episode, option));
            return;
        }
        if (Volatile.Read(ref stopped) != 0) return;

        if (option.Source is { } origin && (film.Anime || origin.Request.FilmId != film.Id
            || origin.Request.Season != season || origin.Request.Episode != episode)) return;
        Film capturedFilm = Capture(film);
        var capturedOption = option with
        {
            Label = option.Label ?? string.Empty,
            Url = (option.Url ?? string.Empty).Trim(),
            Studio = option.Studio ?? string.Empty
        };
        var identity = capturedOption.Source is { } source
            ? $"{source.Provider}\n{source.Key}\n{capturedOption.Height}\n{capturedOption.Studio}"
            : capturedOption.Url;
        string sourceKey = DownloadSources.HashForDedupe(identity);

        string title = DisplayTitle(capturedFilm);
        string quality = QualityOf(capturedOption.Height, capturedOption.Label);
        string studio = CleanDisplay(capturedOption.Studio, 40);
        string subtitle = EpisodeLabel(capturedFilm, season, episode) + " · " + (capturedOption.Source?.Provider ?? "Онлайн") +
                          (quality.Length > 0 ? " · " + quality : string.Empty) +
                          (studio.Length > 0 ? " · " + studio : string.Empty);
        string baseName = DownloadFiles.BuildBaseName(capturedFilm, season, episode, quality, studio);

        var item = new DownloadItem(dispatcher, title, subtitle);
        Job? job = StartJob(capturedFilm.Id, season, episode, false, sourceKey, item,
            j => RunOnlineAsync(j, capturedFilm, season, episode, capturedOption, baseName));
        if (job is null)
        {
            if (Volatile.Read(ref stopped) == 0) Show();
            return;
        }
        if (backend.AutoShowWindow) Show();
    }

    public void StartTorrent(Film film, int season, int episode, TorrentChoice choice)
    {
        if (film is null || choice is null) return;
        if (!dispatcher.CheckAccess())
        {
            QueueOnUi(() => StartTorrent(film, season, episode, choice));
            return;
        }
        if (Volatile.Read(ref stopped) != 0) return;

        Film capturedFilm = Capture(film);
        var capturedChoice = new TorrentChoice(
            choice.Id ?? string.Empty,
            choice.Label ?? string.Empty,
            choice.Studio ?? string.Empty,
            choice.Height,
            choice.Seeds);
        string title = DisplayTitle(capturedFilm);
        string quality = QualityOf(capturedChoice.Height, capturedChoice.Label);
        string studio = CleanDisplay(capturedChoice.Studio, 40);
        string subtitle = EpisodeLabel(capturedFilm, season, episode) + " · Торрент" +
                          (quality.Length > 0 ? " · " + quality : string.Empty) +
                          (studio.Length > 0 ? " · " + studio : string.Empty);
        string baseName = DownloadFiles.BuildBaseName(capturedFilm, season, episode, quality, studio);

        var item = new DownloadItem(dispatcher, title, subtitle);
        Job? job = StartJob(capturedFilm.Id, season, episode, true, capturedChoice.Id, item,
            j => RunTorrentAsync(j, capturedFilm, season, episode, capturedChoice, baseName));
        if (job is null)
        {
            if (Volatile.Read(ref stopped) == 0) Show();
            return;
        }
        if (backend.AutoShowWindow) Show();
    }

    public Task StopAsync()
    {
        TaskCompletionSource<bool> completion;
        lock (gate)
        {
            if (stopTask is not null) return stopTask;
            completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            stopTask = completion.Task;
            Volatile.Write(ref stopped, 1);
            try { lifetime.Cancel(); } catch (Exception) { }
            foreach (Job job in activeByKey.Values)
            {
                try { job.Cts.Cancel(); } catch (Exception) { }
            }
        }
        if (dispatcher.CheckAccess()) CloseWindowForShutdown();
        else QueueOnUi(CloseWindowForShutdown);
        _ = DrainAsync(completion);
        return stopTask;
    }

    private void CloseWindowForShutdown()
    {
        DownloadsWindow? open = window;
        window = null;
        if (open is null) return;
        try
        {
            open.Close();
        }
        catch (Exception)
        {
        }
    }

    internal void Cancel(DownloadItem? item) => item?.RequestCancel();

    internal async Task WaitForIdleAsync()
    {
        while (true)
        {
            Task[] pending;
            lock (gate)
            {
                pending = new Task[runningTasks.Count];
                runningTasks.CopyTo(pending);
            }
            if (pending.Length == 0) return;
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            await Task.Yield();
        }
    }

    internal void Reveal(DownloadItem? item)
    {
        if (item is null) return;
        string path = item.FilePath;
        if (path.Length == 0) return;
        DownloadFiles.RevealInFolder(path);
    }

    private async Task DrainAsync(TaskCompletionSource<bool> completion)
    {
        try
        {
            while (true)
            {
                Task[] pending;
                lock (gate)
                {
                    pending = new Task[runningTasks.Count];
                    runningTasks.CopyTo(pending);
                }
                if (pending.Length == 0) break;
                try
                {
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
                break;
            }
            completion.TrySetResult(true);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private void QueueOnUi(Action action)
    {
        try
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
            dispatcher.BeginInvoke(action);
        }
        catch (Exception)
        {
        }
    }

    private Job? StartJob(string film, int season, int episode, bool torrent, string source,
        DownloadItem item, Func<Job, Task> work)
    {
        lock (gate)
        {
            if (Volatile.Read(ref stopped) != 0) return null;
            var admission = PlaybackCore.Call(new
            {
                op = "downloads.begin", film, season, episode, torrent, source, active = activeByKey.Keys,
            });
            if (!admission.GetProperty("accepted").GetBoolean()) return null;
            string key = admission.GetProperty("key").GetString()!;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var job = new Job(key, item, cts, DownloadDirectory);
            item.CancelRequest = () => CancelJob(job);
            activeByKey[key] = job;
            items.Add(item);
            Task task = Task.Run(async () =>
            {
                try
                {
                    await work(job).ConfigureAwait(false);
                }
                finally
                {
                    CompleteJob(job);
                }
            });
            job.Task = task;
            runningTasks.Add(task);
            _ = task.ContinueWith(t =>
            {
                lock (gate)
                {
                    runningTasks.Remove(t);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return job;
        }
    }

    private void CompleteJob(Job job)
    {
        Interlocked.Exchange(ref job.AcceptProgress, 0);
        Interlocked.Exchange(ref job.Finished, 1);
        lock (gate)
        {
            if (activeByKey.TryGetValue(job.Key, out Job? current) && ReferenceEquals(current, job))
                activeByKey.Remove(job.Key);
        }
        try { job.Cts.Dispose(); } catch (Exception) { }
    }

    private static void CancelJob(Job job)
    {
        if (Volatile.Read(ref job.Finished) != 0) return;
        try { job.Cts.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    private Action<long, long> CreateProgress(Job job)
    {
        return (received, total) =>
        {
            if (Volatile.Read(ref job.AcceptProgress) == 0) return;
            long now = Environment.TickCount64;
            long last = Volatile.Read(ref job.LastProgressTick);
            bool final = total > 0 && received >= total;
            if (!final && now - last < 80) return;
            Interlocked.Exchange(ref job.LastProgressTick, now);
            job.Item.SetDownloading(received, total);
        };
    }

    private async Task RunOnlineAsync(Job job, Film film, int season, int episode, StreamOption option, string baseName)
    {
        CancellationToken ct = job.Cts.Token;
        try
        {
            job.Item.SetPreparing("Подготовка загрузки…");
            option = await backend.RefreshOnlineAsync(option, ct).ConfigureAwait(false);
            if (!DownloadSources.TryValidateOnlineUrl(option.Url, out OnlineDownloadKind kind, out Uri uri, out string urlError))
                throw new DownloadException(urlError);
            DownloadFiles.EnsureDirectory(job.Directory);
            if (kind == OnlineDownloadKind.Hls)
            {
                string hlsPath = await DownloadTransfer.SegmentedAsync(uri, job.Directory, baseName, backend,
                    CreateProgress(job), ct, option.Height, () => job.Item.SetFinalizing(true)).ConfigureAwait(false);
                job.Item.SetCompleted(hlsPath, SafeFileSize(hlsPath));
                return;
            }

            HttpMessageHandler handler = backend.CreatePublicHttpHandler();
            string finalPath = await DownloadTransfer.DirectAsync(uri, job.Directory, baseName, handler,
                CreateProgress(job), ct).ConfigureAwait(false);
            job.Item.SetCompleted(finalPath, SafeFileSize(finalPath));
        }
        catch (OperationCanceledException)
        {
            job.Item.SetCanceled();
        }
        catch (DownloadException ex)
        {
            job.Item.SetFailed(ex.Message);
        }
        catch (Exception)
        {
            if (ct.IsCancellationRequested) job.Item.SetCanceled();
            else job.Item.SetFailed("Не удалось загрузить видео");
        }
    }

    private async Task RunTorrentAsync(Job job, Film film, int season, int episode, TorrentChoice choice, string baseName)
    {
        CancellationToken ct = job.Cts.Token;
        string dialogTitle = DisplayTitle(film);
        string dialogEpisode = EpisodeLabel(film, season, episode);
        try
        {
            job.Item.SetPreparing("Открытие раздачи…");
            TorrentDownload download = await backend.OpenTorrentAsync(film, season, episode, choice,
                async (files, token) =>
                {
                    if (token.IsCancellationRequested) return (int?)null;
                    job.Item.SetWaiting("Выбор видео в раздаче…");
                    int? selected = await backend.ChooseTorrentVideoAsync(owner, dialogTitle, dialogEpisode, files, token)
                        .ConfigureAwait(false);
                    if (selected is null || token.IsCancellationRequested) return (int?)null;
                    foreach (VideoFileChoice file in files)
                    {
                        if (file.Index == selected.Value)
                        {
                            job.Item.SetPreparing("Подготовка загрузки…");
                            return selected;
                        }
                    }
                    return (int?)null;
                }, ct).ConfigureAwait(false);

            await using (download)
            {
                ct.ThrowIfCancellationRequested();
                if (download.Length <= 0)
                    throw new DownloadException("Размер видео в раздаче некорректен");
                if (!DownloadSources.TryNormalizeTorrentExtension(download.FileExtension, out string extension))
                    throw new DownloadException("Формат видео не поддерживается");
                if (!DownloadSources.TryValidateLoopbackUrl(download.Url, out _))
                    throw new DownloadException("Локальный поток раздачи недоступен");

                job.Item.SetPreparing("Подготовка загрузки…");
                DownloadFiles.EnsureDirectory(job.Directory);
                string url = download.Url;
                long length = download.Length;
                HttpMessageHandler handler = backend.CreateLoopbackHttpHandler();
                string finalPath = await DownloadTransfer.TorrentAsync(url, length, extension, job.Directory,
                    baseName, handler, CreateProgress(job), ct).ConfigureAwait(false);
                job.Item.SetCompleted(finalPath, SafeFileSize(finalPath));
            }
        }
        catch (OperationCanceledException)
        {
            job.Item.SetCanceled();
        }
        catch (DownloadException ex)
        {
            job.Item.SetFailed(ex.Message);
        }
        catch (IOException ex)
        {
            job.Item.SetFailed(DownloadSources.SafeTorrentError(ex.Message));
        }
        catch (Exception)
        {
            if (ct.IsCancellationRequested) job.Item.SetCanceled();
            else job.Item.SetFailed("Не удалось скачать раздачу");
        }
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static Film Capture(Film film) => new(
        film.Id ?? string.Empty,
        film.Title ?? string.Empty,
        film.Original ?? string.Empty,
        film.Year,
        film.Series,
        film.Anime,
        film.Poster ?? string.Empty,
        film.Backdrop ?? string.Empty,
        film.Overview ?? string.Empty,
        film.Rating,
        film.Episodes,
        film.Season,
        film.Shiki,
        film.Liberty);

    private static string DisplayTitle(Film film)
    {
        string title = CleanDisplay(film.Title, 200);
        return title.Length > 0 ? title : "Без названия";
    }

    private static string EpisodeLabel(Film film, int season, int episode)
    {
        if (!film.Series) return "Фильм";
        if (season > 0 && episode > 0)
            return "Сезон " + season.ToString(CultureInfo.InvariantCulture) + " · серия " +
                   episode.ToString(CultureInfo.InvariantCulture);
        return "Сериал";
    }

    private static string QualityOf(int height, string? label)
    {
        if (height > 0)
            return height.ToString(CultureInfo.InvariantCulture) + "p";
        if (string.IsNullOrWhiteSpace(label)) return string.Empty;
        Match match = QualityPattern.Match(label);
        return match.Success ? match.Value.ToLowerInvariant() : string.Empty;
    }

    private static string CleanDisplay(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var builder = new StringBuilder(value.Length);
        bool pendingSpace = false;
        foreach (char c in value)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                if (builder.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace && builder.Length > 0)
            {
                builder.Append(' ');
                pendingSpace = false;
            }
            builder.Append(c);
        }
        string text = builder.ToString().Trim();
        if (text.Length > maxLength)
        {
            int cut = maxLength;
            if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
            text = text[..cut].TrimEnd() + "…";
        }
        return text;
    }
}
