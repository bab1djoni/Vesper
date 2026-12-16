using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Vesper;

public partial class DetailGallery : UserControl
{
    private const int MaxFrames = 12;
    private const int ThumbDecodeWidth = 520;
    private const int ZoomDecodeWidth = 1400;
    private const double MaxZoomWidth = 920;
    private const double ThumbStepFraction = 0.75;
    private const double WideAspectRatio = 1.5;

    private readonly record struct FrameItem(string Url, BitmapImage Thumb);

    private readonly List<FrameItem> _frames = new();
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _zoomLargeCts;
    private int _generation;
    private int _zoomIndex = -1;
    private int _lastZoomIndex = -1;
    private bool _zoomOpen;
    private double _zoomReturnOffset = -1;
    private Button? _zoomReturnFocus;
    private ScrollViewer? _ancestorScroll;

    public DetailGallery()
    {
        InitializeComponent();
        UpdateStripArrows();
    }

    public bool IsZoomOpen => _zoomOpen;

    public event Action<string, string, int>? WideFrameReady;

    public void Open(Film film, CancellationToken lifetimeToken, int previewToken = 0)
    {
        CancelLoads();
        ResetVisuals();
        var generation = _generation;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        _loadCts = cts;
        _ = LoadFramesAsync(film, generation, previewToken, cts);
    }

    public void CancelPending()
    {
        CancelLoads();
    }

    public void Reset()
    {
        CancelLoads();
        ResetVisuals();
    }

    public bool CloseZoomIfOpen()
    {
        if (!IsZoomOpen)
            return false;
        CloseZoom();
        return true;
    }

    private void CancelLoads()
    {
        _generation++;
        CancelToken(ref _loadCts);
        CancelZoomLargeLoad();
    }

    private static void CancelToken(ref CancellationTokenSource? cts)
    {
        var current = cts;
        cts = null;
        if (current is null)
            return;
        try { current.Cancel(); } catch { }
        try { current.Dispose(); } catch { }
    }

    private void CancelZoomLargeLoad() => CancelToken(ref _zoomLargeCts);

    private void ResetVisuals()
    {
        _zoomOpen = false;
        _zoomIndex = -1;
        _lastZoomIndex = -1;
        _zoomReturnOffset = -1;
        _zoomReturnFocus = null;
        ZoomImage.Source = null;
        _frames.Clear();
        DetailGalleryStrip.Children.Clear();
        GalleryCountText.Text = string.Empty;
        GalleryZoomCaption.Text = string.Empty;
        StripView.Visibility = Visibility.Visible;
        ZoomView.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
    }

    private async Task LoadFramesAsync(Film film, int generation, int previewToken, CancellationTokenSource cts)
    {
        try
        {
            IReadOnlyList<string> raw;
            try
            {
                raw = await GalleryService.LoadAsync(film, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return;
            }

            if (cts.IsCancellationRequested || generation != _generation)
                return;

            var urls = SanitizeUrls(raw);
            if (urls.Count == 0)
                return;

            var tasks = new Task<FrameItem?>[urls.Count];
            for (var i = 0; i < urls.Count; i++)
                tasks[i] = LoadFrameAsync(urls[i], cts.Token);

            FrameItem?[] loaded;
            try
            {
                loaded = await Task.WhenAll(tasks).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (cts.IsCancellationRequested || generation != _generation)
                return;

            var valid = new List<FrameItem>(loaded.Length);
            foreach (var item in loaded)
            {
                if (item is { } frame)
                    valid.Add(frame);
            }

            if (valid.Count == 0)
                return;

            ShowFrames(valid);
            foreach (var frame in valid)
            {
                if (!IsWideFrame(frame.Thumb))
                    continue;
                WideFrameReady?.Invoke(film.Id, frame.Url, previewToken);
                break;
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
                _loadCts = null;
            try { cts.Dispose(); } catch { }
        }
    }

    private static bool IsWideFrame(BitmapImage thumb)
    {
        var width = thumb.PixelWidth;
        var height = thumb.PixelHeight;
        return width > 0 && height > 0 && width >= height * WideAspectRatio;
    }

    private static List<string> SanitizeUrls(IReadOnlyList<string>? raw)
    {
        var result = new List<string>();
        if (raw is null)
            return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in raw)
        {
            if (result.Count >= MaxFrames)
                break;
            var url = (candidate ?? string.Empty).Trim();
            if (url.Length == 0 || !seen.Add(url))
                continue;
            if (!PosterImageLoader.TryGetHttpUri(url, out _))
                continue;
            result.Add(url);
        }
        return result;
    }

    private static async Task<FrameItem?> LoadFrameAsync(string url, CancellationToken ct)
    {
        try
        {
            var bitmap = await PosterImageLoader.LoadAsync(url, ThumbDecodeWidth, ct).ConfigureAwait(false);
            if (bitmap is null)
                return null;
            return new FrameItem(url, bitmap);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private void ShowFrames(List<FrameItem> frames)
    {
        _frames.Clear();
        _frames.AddRange(frames);
        DetailGalleryStrip.Children.Clear();

        var style = (Style)FindResource("GalleryThumbButtonStyle");
        for (var i = 0; i < _frames.Count; i++)
        {
            var index = i;
            var button = new Button
            {
                Style = style,
                Tag = index,
                ToolTip = "Открыть кадр",
                Content = new Image
                {
                    Source = _frames[i].Thumb,
                    Stretch = Stretch.UniformToFill,
                    IsHitTestVisible = false,
                },
            };
            AutomationProperties.SetName(button, $"Кадр {index + 1} из {_frames.Count}");
            button.Click += Thumb_Click;
            DetailGalleryStrip.Children.Add(button);
        }

        GalleryCountText.Text = $"{_frames.Count} {UiText.Plural(_frames.Count, "кадр", "кадра", "кадров")}";
        StripView.Visibility = Visibility.Visible;
        ZoomView.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(new Action(UpdateStripArrows), DispatcherPriority.Loaded);
    }

    private void Thumb_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is int index)
            OpenZoom(index, button);
    }

    private void OpenZoom(int index, Button? source)
    {
        if (index < 0 || index >= _frames.Count)
            return;

        var scroll = FindAncestorScrollViewer();
        _zoomReturnOffset = scroll?.VerticalOffset ?? -1;
        _zoomReturnFocus = source;
        _zoomOpen = true;
        _zoomIndex = index;
        _lastZoomIndex = index;
        StripView.Visibility = Visibility.Collapsed;
        ZoomView.Visibility = Visibility.Visible;
        UpdateZoomLayout();
        ShowZoomFrame(loadLarge: true);
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_zoomOpen)
                return;
            var ancestor = FindAncestorScrollViewer();
            if (ancestor is not null && ancestor.IsLoaded)
            {
                var top = TranslatePoint(new Point(0, 0), ancestor).Y + ancestor.VerticalOffset;
                ancestor.ScrollToVerticalOffset(Math.Max(0, top));
            }
            UpdateZoomLayout();
            if (DetailGalleryZoomCloseButton.IsLoaded && DetailGalleryZoomCloseButton.IsEnabled)
                DetailGalleryZoomCloseButton.Focus();
        }), DispatcherPriority.Loaded);
    }

    private void ShowZoomFrame(bool loadLarge)
    {
        if (!_zoomOpen || _zoomIndex < 0 || _zoomIndex >= _frames.Count)
            return;

        var frame = _frames[_zoomIndex];
        _lastZoomIndex = _zoomIndex;
        ZoomImage.Source = frame.Thumb;
        GalleryZoomCaption.Text = $"Кадр {_zoomIndex + 1} из {_frames.Count}";
        AutomationProperties.SetName(ZoomImage, $"Кадр {_zoomIndex + 1} из {_frames.Count}");
        var multiple = _frames.Count > 1;
        DetailGalleryZoomPrevButton.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        DetailGalleryZoomNextButton.Visibility = multiple ? Visibility.Visible : Visibility.Collapsed;
        if (loadLarge)
            StartZoomLargeLoad(_zoomIndex, frame);
    }

    private void StartZoomLargeLoad(int index, FrameItem frame)
    {
        CancelZoomLargeLoad();
        var cts = new CancellationTokenSource();
        _zoomLargeCts = cts;
        var generation = _generation;
        _ = LoadZoomLargeAsync(frame.Url, index, generation, cts);
    }

    private async Task LoadZoomLargeAsync(string url, int index, int generation, CancellationTokenSource cts)
    {
        try
        {
            var big = await PosterImageLoader.LoadAsync(url, ZoomDecodeWidth, cts.Token).ConfigureAwait(true);
            if (big is null || cts.IsCancellationRequested || generation != _generation || !_zoomOpen || _zoomIndex != index)
                return;
            ZoomImage.Source = big;
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            if (ReferenceEquals(_zoomLargeCts, cts))
                _zoomLargeCts = null;
            try { cts.Dispose(); } catch { }
        }
    }

    private void StepZoom(int delta)
    {
        if (!_zoomOpen || _frames.Count == 0)
            return;
        var count = _frames.Count;
        _zoomIndex = ((_zoomIndex + delta) % count + count) % count;
        ShowZoomFrame(loadLarge: true);
    }

    public void CloseZoom()
    {
        if (!_zoomOpen)
            return;

        _zoomOpen = false;
        _zoomIndex = -1;
        CancelZoomLargeLoad();
        ZoomImage.Source = null;
        ZoomView.Visibility = Visibility.Collapsed;
        StripView.Visibility = Visibility.Visible;

        var offset = _zoomReturnOffset;
        _zoomReturnOffset = -1;
        var preferred = _zoomReturnFocus;
        _zoomReturnFocus = null;
        var focusIndex = _lastZoomIndex;
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            var scroll = FindAncestorScrollViewer();
            if (scroll is not null && offset >= 0)
                scroll.ScrollToVerticalOffset(offset);
            var target = preferred;
            if (target is null || !target.IsLoaded)
                target = FindThumbButton(focusIndex);
            if (target is not null && target.IsLoaded && target.IsEnabled)
                target.Focus();
            UpdateStripArrows();
        }), DispatcherPriority.Loaded);
    }

    private Button? FindThumbButton(int index)
    {
        if (index < 0 || index >= DetailGalleryStrip.Children.Count)
            return null;
        return DetailGalleryStrip.Children[index] as Button;
    }

    private void ZoomPrev_Click(object sender, RoutedEventArgs e) => StepZoom(-1);

    private void ZoomNext_Click(object sender, RoutedEventArgs e) => StepZoom(1);

    private void ZoomClose_Click(object sender, RoutedEventArgs e) => CloseZoom();

    private void StripPrev_Click(object sender, RoutedEventArgs e) => ScrollStrip(-1);

    private void StripNext_Click(object sender, RoutedEventArgs e) => ScrollStrip(1);

    private void ScrollStrip(int direction)
    {
        var step = Math.Max(180, DetailGalleryScroll.ViewportWidth * ThumbStepFraction);
        var target = Math.Clamp(DetailGalleryScroll.HorizontalOffset + direction * step,
            0, DetailGalleryScroll.ScrollableWidth);
        DetailGalleryScroll.ScrollToHorizontalOffset(target);
    }

    private void GalleryScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.HorizontalChange != 0 || e.ExtentWidthChange != 0 || e.ViewportWidthChange != 0)
            UpdateStripArrows();
    }

    private void Gallery_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateZoomLayout();
        UpdateStripArrows();
    }

    private void Gallery_Loaded(object sender, RoutedEventArgs e)
    {
        HookAncestorScroll();
    }

    private void HookAncestorScroll()
    {
        var scroll = FindAncestorScrollViewer();
        if (ReferenceEquals(scroll, _ancestorScroll))
            return;
        if (_ancestorScroll is not null)
            _ancestorScroll.SizeChanged -= AncestorScroll_SizeChanged;
        _ancestorScroll = scroll;
        if (_ancestorScroll is not null)
            _ancestorScroll.SizeChanged += AncestorScroll_SizeChanged;
        UpdateZoomLayout();
    }

    private void AncestorScroll_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateZoomLayout();
    }

    private void Gallery_Unloaded(object sender, RoutedEventArgs e)
    {
        CancelPending();
        if (_ancestorScroll is not null)
        {
            _ancestorScroll.SizeChanged -= AncestorScroll_SizeChanged;
            _ancestorScroll = null;
        }
    }

    private void UpdateZoomLayout()
    {
        if (!_zoomOpen)
            return;
        var available = ActualWidth;
        if (available <= 0 || double.IsNaN(available) || double.IsInfinity(available))
            return;
        var inner = Math.Max(240, available - 34);
        var width = Math.Min(MaxZoomWidth, inner);

        var scroll = _ancestorScroll ?? FindAncestorScrollViewer();
        var viewportHeight = scroll?.ViewportHeight ?? 0;
        if (!double.IsNaN(viewportHeight) && !double.IsInfinity(viewportHeight) && viewportHeight > 200)
        {
            // Gallery heading, zoom toolbar/borders and a small breathing margin stay inside the viewport,
            // so the enlarged 16:9 frame is visible whole without clipping at 1440x900 and 1024x680.
            const double chromeHeight = 132;
            var maxStageHeight = Math.Max(180, viewportHeight - chromeHeight);
            width = Math.Min(width, Math.Floor(maxStageHeight * 16d / 9d));
        }

        width = Math.Max(240, Math.Floor(width));
        ZoomStage.Width = width;
        ZoomStage.Height = Math.Floor(width * 9d / 16d);
    }

    private void UpdateStripArrows()
    {
        if (!IsLoaded)
            return;
        var scrollable = DetailGalleryScroll.ScrollableWidth;
        var canScroll = StripView.Visibility == Visibility.Visible && scrollable > 1.0;
        SetArrowState(DetailGalleryPrevButton, canScroll, canScroll && DetailGalleryScroll.HorizontalOffset > 0.5);
        SetArrowState(DetailGalleryNextButton, canScroll,
            canScroll && DetailGalleryScroll.HorizontalOffset < scrollable - 0.5);
    }

    private static void SetArrowState(Button button, bool visible, bool enabled)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (button.Visibility != visibility)
            button.Visibility = visibility;
        if (button.IsEnabled != enabled)
            button.IsEnabled = enabled;
        var opacity = enabled ? 1d : 0.35d;
        if (Math.Abs(button.Opacity - opacity) > 0.001)
            button.Opacity = opacity;
    }

    private ScrollViewer? FindAncestorScrollViewer()
    {
        DependencyObject? current = VisualTreeHelper.GetParent(this);
        while (current is not null)
        {
            if (current is ScrollViewer viewer)
                return viewer;
            current = current is Visual
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void Gallery_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_zoomOpen)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Left)
        {
            StepZoom(-1);
            e.Handled = true;
        }
        else if (key == Key.Right)
        {
            StepZoom(1);
            e.Handled = true;
        }
        else if (key == Key.Escape)
        {
            CloseZoom();
            e.Handled = true;
        }
    }
}
