using System.Windows;
using System.Windows.Controls;

namespace Vesper;

public partial class MainWindow
{
    private readonly Dictionary<RadioButton, Task<StreamOption[]?>> _animeRequests = new();
    private RadioButton? _chosenAnimeProvider;

    internal Func<Film, int, string, CancellationToken, Task<IReadOnlyList<StreamOption>>> ResolveAnime { get; set; }
        = AnimeService.ResolveAsync;

    internal event Action<string>? AnimeProbeFailed;

    private void ResetAnimeProviders()
    {
        foreach (var chip in ProviderPanel.Children.OfType<RadioButton>())
        {
            chip.IsChecked = chip == _chosenAnimeProvider;
            chip.Visibility = _detailFilm is { Anime: true } film && chip.Tag is string id &&
                (film.Series || !AnimeService.SeriesOnly(id)) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Provider_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton chip || !_animeRequests.ContainsKey(chip)) return;
        _chosenAnimeProvider = chip;
        _animeWatchGeneration++;
        _animeWatchPending = null;
        _onlinePlayRevision++;
        ResetOnlineResults();
        _ = ShowAnimeSelection();
    }

    private Task LoadOnlineAsync()
    {
        if (_detailFilm is not { Anime: true } film || _isClosing || _detailClosing)
            return Task.CompletedTask;

        _resolveCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        int episode = film.Series ? _selectedEpisode : 0;
        foreach (var chip in ProviderPanel.Children.OfType<RadioButton>())
        {
            if (chip.Visibility == Visibility.Visible && chip.Tag is string provider)
                _animeRequests.Add(chip, ProbeAnimeAsync(film, episode, provider, _resolveCts.Token));
        }
        return ShowAnimeSelection();
    }

    private async Task<StreamOption[]?> ProbeAnimeAsync(Film film, int episode, string provider, CancellationToken ct)
    {
        long started = Environment.TickCount64;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var rows = await ResolveAnime(film, episode, provider, timeout.Token).WaitAsync(timeout.Token);
            return rows.Where(row => !string.IsNullOrWhiteSpace(row?.Url)).Select(row => row with { AnimeProvider = provider }).ToArray();
        }
        catch (Exception error)
        {
            if (!ct.IsCancellationRequested)
            {
                string reason = timeout.IsCancellationRequested || error.InnerException is TimeoutException
                    ? "timeout" : (error.InnerException ?? error).GetType().Name;
                AnimeProbeFailed?.Invoke($"anime provider={provider} reason={reason} elapsedMs={Environment.TickCount64 - started}");
            }
            return null;
        }
    }

    private Task ShowAnimeSelection()
    {
        _onlineLoading = true;
        OnlineLoadingPanel.Visibility = Visibility.Visible;
        return _onlineLoadTask = ShowAnimeSelectionAsync(_resolveGeneration, _onlinePlayRevision);
    }

    private async Task ShowAnimeSelectionAsync(int generation, int revision)
    {
        bool Current() => generation == _resolveGeneration && revision == _onlinePlayRevision &&
            !_isClosing && !_detailClosing;

        var pending = _chosenAnimeProvider is { } selected
            ? _animeRequests.Where(pair => pair.Key == selected).ToList()
            : _animeRequests.ToList();
        bool failed = false;
        while (pending.Count > 0)
        {
            var task = await Task.WhenAny(pending.Select(pair => pair.Value));
            if (!Current()) return;
            var pair = pending.First(p => p.Value == task);
            pending.Remove(pair);
            var options = await task;
            if (options == null) failed = true;
            if (options is not { Length: > 0 }) continue;

            if (_chosenAnimeProvider == null)
            {
                pair.Key.Checked -= Provider_Checked;
                try { pair.Key.IsChecked = true; }
                finally { pair.Key.Checked += Provider_Checked; }
            }
            _onlineOptions.AddRange(options);
            OnlineContentPanel.Visibility = Visibility.Visible;
            BuildOnlineFilterControls();
            break;
        }

        _onlineLoaded = true;
        _onlineLoading = false;
        OnlineLoadingPanel.Visibility = Visibility.Collapsed;
        if (_onlineOptions.Count > 0) return;
        if (_chosenAnimeProvider != null)
        {
            OnlineErrorHint.Text = "Источник не ответил. Выберите другой или повторите попытку.";
            OnlineEmptyTitle.Text = _detailFilm?.Series == true
                ? "У этого источника нет выбранной серии." : "У этого источника нет выбранного фильма.";
            OnlineEmptyHint.Text = "Выберите другой источник или повторите поиск позже.";
        }
        (failed ? OnlineErrorPanel : OnlineEmptyPanel).Visibility = Visibility.Visible;
    }
}
