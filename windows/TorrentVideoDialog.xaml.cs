using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace Vesper;

internal partial class TorrentVideoDialog : Window
{
    private readonly IReadOnlyList<TorrentVideoItem> _items;
    private readonly CancellationToken _ct;
    private CancellationTokenRegistration _registration;
    private bool _finished;
    private bool _cancelRequested;

    internal TorrentVideoDialog(string title, string episodeLabel, IReadOnlyList<TorrentVideoChoice> files, CancellationToken ct, bool forDownload = false)
    {
        ArgumentNullException.ThrowIfNull(files);
        _ct = ct;
        ForDownload = forDownload;
        InitializeComponent();

        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "Без названия" : title.Trim();
        TitleText.ToolTip = TitleText.Text;
        EpisodeText.Text = string.IsNullOrWhiteSpace(episodeLabel) ? "Фильм" : episodeLabel.Trim();
        if (forDownload)
        {
            Title = "Vesper — выбор видео для скачивания";
            DialogHeadingText.Text = "Выберите файл для скачивания";
            DialogSubtitleText.Text = "В раздаче несколько видеофайлов. Выберите тот, который нужно скачать.";
            ShortcutHintText.Text = "↑ ↓ — выбор · Enter — скачать · Esc — назад";
            ConfirmButton.Content = "Скачать";
            AutomationProperties.SetName(ConfirmButton, "Скачать");
        }

        var items = new List<TorrentVideoItem>();
        foreach (TorrentVideoChoice choice in files)
        {
            if (choice is not null)
                items.Add(new TorrentVideoItem(choice));
        }
        _items = items;
        VideoList.ItemsSource = _items;
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        VideoList.Visibility = _items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_items.Count > 0)
            VideoList.SelectedIndex = 0;
        UpdateActions();

        try
        {
            Rect area = SystemParameters.WorkArea;
            Width = Math.Min(Width, Math.Max(480, area.Width - 32));
            Height = Math.Min(Height, Math.Max(420, area.Height - 32));
        }
        catch
        {
        }
    }

    internal int? SelectedIndex { get; private set; }
    internal bool ForDownload { get; }

    internal void Cancel()
    {
        if (_finished)
            return;
        _cancelRequested = true;
        if (!IsLoaded)
            return;
        Finish(null);
    }

    private void Finish(int? index)
    {
        if (_finished)
            return;
        _finished = true;
        SelectedIndex = index;
        _registration.Dispose();
        if (IsLoaded && IsVisible)
            Close();
    }

    private void UpdateActions()
    {
        if (ConfirmButton is not null)
            ConfirmButton.IsEnabled = _items.Count > 0 && VideoList.SelectedItem is TorrentVideoItem;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_cancelRequested || _ct.IsCancellationRequested)
        {
            Finish(null);
            return;
        }
        _registration = _ct.Register(CancelFromToken);
        if (_cancelRequested || _ct.IsCancellationRequested)
        {
            Finish(null);
            return;
        }
        FocusSelected();
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _finished = true;
        _registration.Dispose();
    }

    private void CancelFromToken()
    {
        if (_finished)
            return;
        _cancelRequested = true;
        try
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;
            if (Dispatcher.CheckAccess())
                Cancel();
            else
                Dispatcher.BeginInvoke(new Action(Cancel));
        }
        catch (InvalidOperationException)
        {
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void FocusSelected()
    {
        if (_items.Count == 0)
        {
            if (CancelButton is not null)
                CancelButton.Focus();
            return;
        }
        if (VideoList.SelectedIndex < 0)
            VideoList.SelectedIndex = 0;
        VideoList.UpdateLayout();
        if (VideoList.ItemContainerGenerator.ContainerFromIndex(VideoList.SelectedIndex) is ListBoxItem item)
        {
            item.BringIntoView();
            item.Focus();
        }
        else
        {
            VideoList.Focus();
        }
    }

    private void SelectIndex(int index)
    {
        if (_items.Count == 0)
            return;
        index = Math.Clamp(index, 0, _items.Count - 1);
        VideoList.SelectedIndex = index;
        VideoList.ScrollIntoView(VideoList.Items[index]);
        if (VideoList.ItemContainerGenerator.ContainerFromIndex(index) is ListBoxItem item)
        {
            item.Focus();
            item.BringIntoView();
        }
        else
        {
            VideoList.Focus();
        }
        UpdateActions();
    }

    private void MoveSelection(int delta)
    {
        if (_items.Count == 0)
            return;
        int current = VideoList.SelectedIndex;
        if (current < 0)
            current = delta >= 0 ? -1 : _items.Count;
        SelectIndex(current + delta);
    }

    private void ConfirmSelected()
    {
        if (VideoList.SelectedItem is TorrentVideoItem item)
            Finish(item.Index);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        switch (key)
        {
            case Key.Escape:
                e.Handled = true;
                Cancel();
                break;
            case Key.Up:
                e.Handled = true;
                MoveSelection(-1);
                break;
            case Key.Down:
                e.Handled = true;
                MoveSelection(1);
                break;
            case Key.PageUp:
                e.Handled = true;
                MoveSelection(-5);
                break;
            case Key.PageDown:
                e.Handled = true;
                MoveSelection(5);
                break;
            case Key.Home:
                e.Handled = true;
                SelectIndex(0);
                break;
            case Key.End:
                e.Handled = true;
                SelectIndex(_items.Count - 1);
                break;
            case Key.Enter:
                e.Handled = true;
                if (Keyboard.FocusedElement is Button focused && (ReferenceEquals(focused, CancelButton) || ReferenceEquals(focused, CloseButton)))
                    Cancel();
                else
                    ConfirmSelected();
                break;
        }
    }

    private void VideoList_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActions();

    private void VideoList_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 2)
            return;
        if (ItemsControl.ContainerFromElement(VideoList, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: TorrentVideoItem item })
        {
            VideoList.SelectedItem = item;
            e.Handled = true;
            Finish(item.Index);
        }
    }

    private void Confirm_Click(object sender, RoutedEventArgs e) => ConfirmSelected();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed || e.OriginalSource is null)
            return;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
        }
    }
}

internal sealed class TorrentVideoItem
{
    public TorrentVideoItem(TorrentVideoChoice choice)
    {
        Choice = choice;
        Index = choice.Index;
        FullName = choice.Name ?? string.Empty;
        (FileName, FolderText) = SplitName(FullName);
        SizeText = UiText.FormatSize(choice.Size);
        if (string.IsNullOrEmpty(SizeText))
            SizeText = "—";
    }

    public TorrentVideoChoice Choice { get; }
    public int Index { get; }
    public string FullName { get; }
    public string FileName { get; }
    public string FolderText { get; }
    public string SizeText { get; }

    private static (string FileName, string FolderText) SplitName(string raw)
    {
        raw = raw.Trim();
        if (raw.Length == 0)
            return ("Без названия", "В корне раздачи");
        string[] parts = raw.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return (raw, "В корне раздачи");
        string fileName = parts[^1].Trim();
        if (fileName.Length == 0)
            return (raw, "В корне раздачи");
        if (parts.Length == 1)
            return (fileName, "В корне раздачи");
        var folders = new List<string>(parts.Length - 1);
        for (int i = 0; i < parts.Length - 1; i++)
        {
            string segment = parts[i].Trim();
            if (segment.Length > 0)
                folders.Add(segment);
        }
        return folders.Count == 0
            ? (fileName, "В корне раздачи")
            : (fileName, "Папка: " + string.Join(" / ", folders));
    }
}
