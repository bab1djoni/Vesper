using System.Windows;

namespace Vesper;

public partial class MainWindow
{
    private TorrentService.SearchResult? _torrentMatches;
    private CancellationTokenSource? _torrentProbeCts;

    private void ShowUnverified_Click(object sender, RoutedEventArgs e) => ApplyTorrentFilter();

    private void StopTorrentProbe()
    {
        if (_torrentProbeCts is not { } cts) return;
        _torrentProbeCts = null;
        cts.Cancel();
        ProbeTorrentButton.Visibility = Visibility.Collapsed;
        TorrentCountText.Text = "Проверка остановлена. " + TorrentCountText.Text;
    }

    private async void ProbeTorrent_Click(object sender, RoutedEventArgs e)
    {
        if (_torrentProbeCts != null)
        {
            StopTorrentProbe();
            return;
        }
        if (_isClosing || _detailClosing || !_torrentsEngaged || _currentSourceTab != "torrents"
            || _torrentMatches is not { } search || _detailFilm is not { } film) return;
        if (!ApplyManualSelection())
        {
            FocusManualSelectionInput();
            return;
        }
        if (_torrentMatches != search || !IsCurrentSelection(film, search.Query.Season, search.Query.Episode)) return;

        var visible = _torrentRows.ToArray();
        var ids = search.ProbeCandidates(visible.Select(row => row.Choice.Id));
        if (ids.Length == 0) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _torrentProbeCts = cts;
        ProbeTorrentButton.Content = "Остановить проверку";
        ShowUnverifiedButton.Visibility = Visibility.Visible;
        _torrentRows.Clear();
        TorrentListScroll.Visibility = Visibility.Collapsed;
        int completed = 0, verified = 0;
        UpdateCount();
        try
        {
            await Task.WhenAll(ids.Select(CheckAsync));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            if (_torrentProbeCts == cts)
            {
                _torrentProbeCts = null;
                ProbeTorrentButton.Visibility = Visibility.Collapsed;
                if (verified == 0)
                    TorrentCountText.Text = $"Проверено {completed} из {ids.Length}. Не удалось получить первый фрагмент. Остальные раздачи можно открыть вручную.";
            }
        }

        void UpdateCount() => TorrentCountText.Text = $"Проверено {completed} из {ids.Length} · Доступно {verified}";

        async Task CheckAsync(string id)
        {
            bool ok = await search.ProbeAsync(id, cts.Token);
            if (_torrentProbeCts != cts || cts.IsCancellationRequested || _torrentMatches != search
                || !IsCurrentSelection(film, search.Query.Season, search.Query.Episode)) return;
            completed++;
            if (ok)
            {
                verified++;
                // Append new matches without shifting the row under the pointer.
                foreach (var row in visible.Where(row => row.Choice.Id == id))
                    _torrentRows.Add(row);
                TorrentListScroll.Visibility = Visibility.Visible;
            }
            UpdateCount();
        }
    }
}
