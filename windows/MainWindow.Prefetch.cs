namespace Vesper;

public partial class MainWindow
{
    private const int PrefetchMaxContinueItems = 6;
    private const int PrefetchMaxHomeCards = 6;
    private const int PrefetchMaxBackgroundQueue = 12;

    private static readonly string[] AnimeMoviePrefetchProviders =
        { "aniliberty", "animevost" };

    private static readonly string[] AnimeSeriesPrefetchProviders =
        { "aniliberty", "animevost", "tsm" };

    private enum PrefetchEnqueueResult { Added, Duplicate, Full }

    private sealed record PrefetchTarget(string Key, Film Film, int Season, int Episode, bool Foreground);

    private readonly object _prefetchGate = new();
    private readonly List<PrefetchTarget> _prefetchBackgroundQueue = new();
    private readonly HashSet<string> _prefetchBackgroundSeen = new(StringComparer.Ordinal);
    private PrefetchTarget? _prefetchDetailPending;
    private string? _prefetchDetailKey;
    private PrefetchTarget? _prefetchRunningTarget;
    private CancellationTokenSource? _prefetchRunCts;
    private Task? _prefetchWorkerTask;
    private bool _prefetchHomeEnqueued;
    private CancellationTokenSource? _sitePreparationCts;
    private Task _sitePreparation = Task.CompletedTask;

    private void StartPrefetchOnWindowLoaded()
    {
        if (_isClosing)
            return;
        EnqueueContinuePrefetch();
        EnsurePrefetchWorker();
    }

    private void EnqueueContinuePrefetch()
    {
        var seenFilms = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        foreach (ProgressEntry entry in StateStore.History(watching: true))
        {
            if (entry.Film is not { } film)
                continue;
            if (!seenFilms.Add(film.Id))
                continue;
            int season = film.Series ? entry.Season : 0;
            int episode = film.Series ? entry.Episode : 0;
            PrefetchEnqueueResult result = EnqueueBackgroundPrefetch(film, season, episode);
            if (result == PrefetchEnqueueResult.Full)
                break;
            if (result != PrefetchEnqueueResult.Added)
                continue;
            count++;
            if (count >= PrefetchMaxContinueItems)
                break;
        }
    }

    private void EnqueueHomePrefetchAfterLoad()
    {
        if (_isClosing || _prefetchHomeEnqueued)
            return;
        _prefetchHomeEnqueued = true;

        if (_heroFilm is not null)
        {
            (int season, int episode) = PrefetchSelectionForFilm(_heroFilm);
            EnqueueBackgroundPrefetch(_heroFilm, season, episode);
        }

        int columns = VisibleHomeCardCount();
        for (int index = 0; index < _homeItems.Count && index < columns; index++)
        {
            Film film = _homeItems[index].Film;
            (int season, int episode) = PrefetchSelectionForFilm(film);
            EnqueueBackgroundPrefetch(film, season, episode);
        }
    }

    private int VisibleHomeCardCount()
    {
        double width = HomeGrid.ActualWidth;
        if (width <= 0 && MainScroll.ActualWidth > 0)
            width = Math.Max(0, MainScroll.ActualWidth - 10 - ContentRoot.Margin.Left - ContentRoot.Margin.Right);
        int columns = width > 0
            ? (int)Math.Floor((width + PosterGap) / (Math.Max(1, CardWidth) + PosterGap))
            : 4;
        return Math.Clamp(columns, 1, PrefetchMaxHomeCards);
    }

    private static (int Season, int Episode) PrefetchSelectionForFilm(Film film)
    {
        if (!film.Series)
            return (0, 0);
        ProgressEntry? progress = StateStore.ContinueProgress(film.Id);
        if (progress is not null
            && progress.Season is >= 1 and <= 999
            && progress.Episode is >= 1 and <= 99999)
        {
            return (progress.Season, progress.Episode);
        }
        return (Math.Clamp(Math.Max(1, film.Season), 1, 999), 1);
    }

    private static (int Season, int Episode) NormalizePrefetchSelection(Film film, int season, int episode)
    {
        if (!film.Series)
            return (0, 0);
        int safeSeason = season is >= 1 and <= 999
            ? season
            : Math.Clamp(Math.Max(1, film.Season), 1, 999);
        int safeEpisode = episode is >= 1 and <= 99999 ? episode : 1;
        return (safeSeason, safeEpisode);
    }

    private static string PrefetchKey(Film film, int season, int episode)
    {
        (int safeSeason, int safeEpisode) = NormalizePrefetchSelection(film, season, episode);
        return string.Join("\u001f",
            film.Id ?? string.Empty,
            film.Series ? "series" : "movie",
            safeSeason.ToString(System.Globalization.CultureInfo.InvariantCulture),
            safeEpisode.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private PrefetchEnqueueResult EnqueueBackgroundPrefetch(Film film, int season, int episode)
    {
        if (_isClosing)
            return PrefetchEnqueueResult.Full;
        (int safeSeason, int safeEpisode) = NormalizePrefetchSelection(film, season, episode);
        string key = PrefetchKey(film, safeSeason, safeEpisode);
        lock (_prefetchGate)
        {
            if (_prefetchBackgroundSeen.Contains(key))
                return PrefetchEnqueueResult.Duplicate;
            if (_prefetchBackgroundQueue.Count >= PrefetchMaxBackgroundQueue)
                return PrefetchEnqueueResult.Full;
            _prefetchBackgroundSeen.Add(key);
            _prefetchBackgroundQueue.Add(new PrefetchTarget(key, film, safeSeason, safeEpisode, false));
        }
        EnsurePrefetchWorker();
        return PrefetchEnqueueResult.Added;
    }

    private void PrioritizePrefetchForCurrentDetail()
    {
        if (_isClosing || _detailFilm is not { } film)
            return;
        int season = film.Series ? _selectedSeason : 0;
        int episode = film.Series ? _selectedEpisode : 0;
        (int safeSeason, int safeEpisode) = NormalizePrefetchSelection(film, season, episode);
        string key = PrefetchKey(film, safeSeason, safeEpisode);
        // The torrent worker may already be busy with this film on the home page.
        // Start the site preparation independently as soon as the detail opens.
        if (!film.Anime && _prefetchDetailKey != key)
        {
            _sitePreparationCts?.Cancel();
            _sitePreparationCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _sitePreparation = PrepareSiteAsync(film, safeSeason, safeEpisode, _sitePreparationCts);
        }
        var target = new PrefetchTarget(key, film, safeSeason, safeEpisode, true);
        CancellationTokenSource? cancel = null;
        lock (_prefetchGate)
        {
            _prefetchDetailKey = key;
            _prefetchBackgroundQueue.RemoveAll(item => item.Key == key);
            if (_prefetchRunningTarget is { } running && running.Key == key)
            {
                _prefetchDetailPending = null;
            }
            else
            {
                _prefetchDetailPending = target;
                if (_prefetchRunningTarget is { } current)
                {
                    if (!current.Foreground
                        && !_prefetchBackgroundQueue.Any(item => item.Key == current.Key)
                        && _prefetchBackgroundQueue.Count < PrefetchMaxBackgroundQueue)
                    {
                        _prefetchBackgroundQueue.Insert(0, current);
                    }
                    cancel = _prefetchRunCts;
                }
            }
        }
        if (cancel is not null)
        {
            try { cancel.Cancel(); } catch { }
        }
        EnsurePrefetchWorker();
    }

    private async Task PrepareSiteAsync(Film film, int season, int episode, CancellationTokenSource cts)
    {
        try
        {
            if (await CinemaPlayback.PrepareAsync(film, season, episode, cts.Token))
            {
                cts.Token.ThrowIfCancellationRequested();
                await CinemaPlayerView.GetPlaybackEnvironmentAsync(this, TimeSpan.FromSeconds(8), cts.Token);
            }
        }
        catch (Exception)
        {
            // Opening the player explicitly retries preparation and reports any error.
        }
        finally
        {
            if (ReferenceEquals(_sitePreparationCts, cts))
                _sitePreparationCts = null;
            cts.Dispose();
        }
    }

    private void CancelDetailPrefetch()
    {
        _sitePreparationCts?.Cancel();
        _sitePreparation = Task.CompletedTask;
        CancellationTokenSource? cancel = null;
        lock (_prefetchGate)
        {
            string? detailKey = _prefetchDetailKey;
            _prefetchDetailKey = null;
            _prefetchDetailPending = null;
            if (_prefetchRunningTarget is { } running
                && (running.Foreground || (detailKey is not null && running.Key == detailKey)))
            {
                cancel = _prefetchRunCts;
            }
        }
        if (cancel is not null)
        {
            try { cancel.Cancel(); } catch { }
        }
    }

    private void CancelPrefetchAll()
    {
        CancellationTokenSource? cancel;
        lock (_prefetchGate)
        {
            _prefetchDetailKey = null;
            _prefetchDetailPending = null;
            _prefetchBackgroundQueue.Clear();
            cancel = _prefetchRunCts;
        }
        if (cancel is not null)
        {
            try { cancel.Cancel(); } catch { }
        }
    }

    private void EnsurePrefetchWorker()
    {
        if (_isClosing)
            return;
        lock (_prefetchGate)
        {
            if (_prefetchWorkerTask is { IsCompleted: false })
                return;
            _prefetchWorkerTask = Task.Run(PrefetchWorkerLoopAsync);
        }
    }

    private PrefetchTarget? TakeNextPrefetchLocked()
    {
        if (_prefetchDetailPending is not null)
        {
            PrefetchTarget pending = _prefetchDetailPending;
            _prefetchDetailPending = null;
            return pending;
        }
        if (_prefetchBackgroundQueue.Count > 0)
        {
            PrefetchTarget next = _prefetchBackgroundQueue[0];
            _prefetchBackgroundQueue.RemoveAt(0);
            return next;
        }
        return null;
    }

    private async Task PrefetchWorkerLoopAsync()
    {
        while (!_isClosing)
        {
            PrefetchTarget? target;
            CancellationTokenSource runCts;
            lock (_prefetchGate)
            {
                target = TakeNextPrefetchLocked();
                if (target is null)
                {
                    _prefetchWorkerTask = null;
                    return;
                }
                runCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
                _prefetchRunningTarget = target;
                _prefetchRunCts = runCts;
            }

            try
            {
                using (runCts)
                {
                    await ExecutePrefetchTargetAsync(target, runCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
            }
            catch (Exception)
            {
            }
            finally
            {
                lock (_prefetchGate)
                {
                    if (ReferenceEquals(_prefetchRunCts, runCts))
                    {
                        _prefetchRunCts = null;
                        _prefetchRunningTarget = null;
                    }
                }
            }
        }

        lock (_prefetchGate)
        {
            _prefetchWorkerTask = null;
        }
    }

    private static async Task ExecutePrefetchTargetAsync(PrefetchTarget target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Task torrentTask = SearchPrefetchTorrentsAsync(target, ct);
        Task onlineTask = target.Film.Anime && !target.Foreground ? PrepareAnimeAsync(target, ct) : Task.CompletedTask;
        await Task.WhenAll(torrentTask, onlineTask).ConfigureAwait(false);
    }

    private static async Task SearchPrefetchTorrentsAsync(PrefetchTarget target, CancellationToken ct)
    {
        try
        {
            await TorrentService.SearchAsync(target.Film, target.Season, target.Episode, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private static async Task PrepareAnimeAsync(PrefetchTarget target, CancellationToken ct)
    {
        int episode = target.Film.Series ? target.Episode : 0;
        string[] providers = target.Film.Series ? AnimeSeriesPrefetchProviders : AnimeMoviePrefetchProviders;
        foreach (string provider in providers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await AnimeService.ResolveAsync(target.Film, episode, provider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }
    }
}
