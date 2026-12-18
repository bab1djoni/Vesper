using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Vesper;

public partial class MainWindow
{
    private const int DetailOverviewCollapsedLines = 3;
    private const double DetailPosterWidth = 148;
    private const double DetailPosterGap = 24;
    private const double DetailTopBarHeight = 58;
    private const double DetailMaxFrameWidth = 960;
    private const double DetailWideAspectRatio = 1.5;
    // «Способ просмотра»: заголовок 24 + отступ 4 + вкладки 40 + отступ вкладок 8 + отступ панели 4.
    private const double DetailSourcesBlockHeight = 80;
    private const double DetailSourcesTopGap = 8;
    private const double DetailPlayerMarginTop = 24;
    private const double DetailPlayerMarginBottom = 36;
    private const double DetailTightPlayerMarginTop = 16;
    private const double DetailTightPlayerMarginBottom = 16;
    private bool _detailOverviewExpanded;
    private double _detailOverviewWidth;
    private int _detailPreviewGeneration;
    private string _detailPreviewBackdropUrl = string.Empty;
    private string? _detailGalleryWideFrameUrl;
    private bool _detailPreviewBackdropDecided = true;
    private bool _detailPreviewBackdropWide;
    private Image? _detailBackdropProbeImage;
    private DependencyPropertyDescriptor? _detailBackdropProbeDescriptor;

    private void ApplyDetailLayout()
    {
        if (!_uiReady)
            return;

        var w = RootLayout.ActualWidth > 0 ? RootLayout.ActualWidth : (ActualWidth > 0 ? ActualWidth : Width);
        var h = RootLayout.ActualHeight > 0 ? RootLayout.ActualHeight : (ActualHeight > 0 ? ActualHeight : Height);
        var compact = w < 1080;
        var tight = compact || h < 720;
        var horizontal = compact ? 22d : 48d;
        var contentWidth = Math.Max(320d, Math.Min(1180d, w - horizontal * 2));
        var playerMarginTop = tight ? DetailTightPlayerMarginTop : DetailPlayerMarginTop;
        var playerMarginBottom = tight ? DetailTightPlayerMarginBottom : DetailPlayerMarginBottom;
        var viewportHeight = Math.Max(260d, h - DetailTopBarHeight);
        var playerAreaHeight = Math.Max(0d, viewportHeight - DetailSourcesBlockHeight - DetailSourcesTopGap - playerMarginTop - playerMarginBottom);
        var maxFrameByHeight = Math.Floor(playerAreaHeight * 16d / 9d);
        var maxFrameWidth = Math.Max(320d, Math.Min(contentWidth, Math.Min(DetailMaxFrameWidth, maxFrameByHeight)));
        var frameWidth = Math.Floor(maxFrameWidth);
        var frameHeight = frameWidth * 9d / 16d;

        DetailBackdropHost.Height = frameHeight;
        DetailBackdropHost.Margin = new Thickness(0, playerMarginTop, 0, playerMarginBottom);
        DetailPreviewCell.Width = frameWidth;
        DetailPreviewCell.Height = frameHeight;
        DetailContent.Width = contentWidth;
        DetailContent.Margin = new Thickness(0, tight ? 12 : 20, 0, 0);
        UpdateDetailCloseAlignment();

        UpdateDetailOverviewLayout(Math.Max(240d, contentWidth - DetailPosterWidth - DetailPosterGap));

        var playerVisible = DetailPlayerSlot.Visibility == Visibility.Visible;
        var torrentsMode = _detailFilm is not null && string.Equals(_currentSourceTab, "torrents", StringComparison.Ordinal);
        DetailWatchButton.Visibility = playerVisible ? Visibility.Hidden : torrentsMode ? Visibility.Collapsed : Visibility.Visible;
        DetailPreviewTorrentNotice.Visibility = torrentsMode && !playerVisible ? Visibility.Visible : Visibility.Collapsed;
        if (playerVisible)
            EnsureDetailPlayerVisible();
    }

    private void UpdateDetailCloseAlignment()
    {
        var contentWidth = DetailContent.Width;
        if (double.IsNaN(contentWidth) || contentWidth <= 0)
            return;
        var viewportWidth = DetailScroll.ViewportWidth;
        if (double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0)
            return;
        var left = Math.Max(0, (viewportWidth - contentWidth) / 2);
        var margin = new Thickness(left, 0, 0, 0);
        if (!DetailCloseButton.Margin.Equals(margin))
            DetailCloseButton.Margin = margin;
    }

    private void DetailScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_uiReady || _detailFilm is null)
            return;
        if (e.ViewportWidthChange != 0 || e.ExtentWidthChange != 0)
            UpdateDetailCloseAlignment();
    }

    private void EnsureDetailPlayerVisible()
    {
        if (DetailScroll.ViewportHeight <= 0 || DetailBackdropHost.ActualHeight <= 0)
            return;

        var viewportTop = DetailScroll.VerticalOffset;
        var viewportHeight = DetailScroll.ViewportHeight;
        var stageTop = DetailBackdropHost.TranslatePoint(new Point(0, 0), DetailScroll).Y + viewportTop;
        var stageHeight = DetailBackdropHost.ActualHeight;
        if (stageTop >= viewportTop - 0.5 && stageTop + stageHeight <= viewportTop + viewportHeight + 0.5)
            return;

        var maxOffset = Math.Max(0, DetailScroll.ScrollableHeight);
        var target = Math.Clamp(stageTop, 0, maxOffset);
        if (Math.Abs(DetailScroll.VerticalOffset - target) > 0.5)
            DetailScroll.ScrollToVerticalOffset(target);
    }

    private void QuickWatch_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSourceTab == "torrents") DetailJumpToPlayerButton_Click(sender, e);
        else DetailWatch_Click(sender, e);
    }

    void ISourcePicker.RememberSource(StreamOption option) => StateStore.RememberDirect(option);

    void ISourcePicker.ShowOtherSources()
    {
        if (_isClosing || _detailClosing || _detailFilm == null) return;
        if (_currentSourceTab == "site") SetSourceTab("online");
        if (_currentSourceTab == "online")
        {
            BuildOnlineFilterControls();
            _showAllOptions = true;
            RenderOnlineOptions();
            _ = EnsureOnlineLoadedAsync();
        }
        DetailJumpToPlayerButton_Click(this, new RoutedEventArgs());
    }

    private void ChooseSite_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is not { Anime: false } || _currentSourceTab != "online") return;
        SetSourceTab("site");
        SiteWatchButton.BringIntoView();
        SiteWatchButton.Focus();
    }

    private void SiteOther_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm == null || _currentSourceTab != "site") return;
        SetSourceTab("online");
        DetailJumpToPlayerButton_Click(sender, e);
        _ = EnsureOnlineLoadedAsync();
    }

    private void UpdateQuickWatchInfo()
    {
        var option = _filteredOnline.FirstOrDefault();
        QuickWatchInfo.Text = _currentSourceTab switch
        {
            "site" => "Плеер сайта",
            "online" when option != null => string.Join(" · ", new[] {
                option.Preference != null && option.Preference == StateStore.LastDirect ? "Как в прошлый раз" : "",
                option.Source?.Provider, option.Studio, UiText.Quality(option), option.RuntimeWarning
            }.Where(s => !string.IsNullOrWhiteSpace(s))),
            _ => ""
        };
    }

    private void DetailJumpToPlayerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is null)
            return;
        DetailScroll.UpdateLayout();
        var top = DetailSourcesSection.TranslatePoint(new Point(0, 0), DetailScroll).Y + DetailScroll.VerticalOffset;
        DetailScroll.ScrollToVerticalOffset(Math.Clamp(top - 8, 0, Math.Max(0, DetailScroll.ScrollableHeight)));
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_detailFilm is null)
                return;
            var tab = TabTorrents.IsChecked == true ? TabTorrents : TabSite.IsChecked == true ? TabSite : TabOnline;
            if (tab.IsLoaded && tab.IsEnabled)
                tab.Focus();
        }), DispatcherPriority.Input);
    }

    private void NestedList_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
            return;
        var canScrollInner = viewer.ScrollableHeight > 0.5
            && (e.Delta < 0 ? viewer.VerticalOffset < viewer.ScrollableHeight - 0.5 : viewer.VerticalOffset > 0.5);
        if (!canScrollInner)
        {
            // The list is at its boundary (or has nothing to scroll): hand the wheel to the page.
            ScrollDetailPageByWheel(e.Delta);
            e.Handled = true;
            return;
        }
        viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset - e.Delta * 0.6, 0, viewer.ScrollableHeight));
        e.Handled = true;
    }

    private void ScrollDetailPageByWheel(int delta)
    {
        if (DetailScroll.ScrollableHeight <= 0.5)
            return;
        var target = Math.Clamp(DetailScroll.VerticalOffset - delta * 0.75, 0, DetailScroll.ScrollableHeight);
        DetailScroll.ScrollToVerticalOffset(target);
    }

    private void ApplyOnlinePanelMode(Film? film)
    {
        UpdateDetailSourceOptionsCardVisibility(film);
        if (film is null)
            return;
        ProviderSection.Visibility = film.Anime ? Visibility.Visible : Visibility.Collapsed;
        CinemaOnlineSection.Visibility = film.Anime ? Visibility.Collapsed : Visibility.Visible;
        // Для фильмов и сериалов видимость панелей состояниями управляет онлайн-резолвер.
    }

    private void UpdateDetailSourceOptionsCardVisibility(Film? film)
    {
        DetailSourceOptionsCard.Visibility = film is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateDetailPreviewState()
    {
        if (_detailFilm is not { } film)
        {
            DetailPreviewProgress.Visibility = Visibility.Collapsed;
            DetailPreviewProgressBar.Value = 0;
            DetailWatchButton.Visibility = Visibility.Visible;
            DetailPreviewTorrentNotice.Visibility = Visibility.Collapsed;
            return;
        }

        var season = film.Series ? _selectedSeason : 0;
        var episode = film.Series ? _selectedEpisode : 0;
        var startMs = StartMsFor(film, season, episode);
        var label = startMs > 0
            ? $"Продолжить с {UiText.FormatTime(startMs)}"
            : "Смотреть";
        var playerVisible = DetailPlayerSlot.Visibility == Visibility.Visible;
        var torrentsMode = string.Equals(_currentSourceTab, "torrents", StringComparison.Ordinal);
        QuickWatchButton.Content = torrentsMode ? "К раздачам" : label;
        QuickWatchButton.IsEnabled = !playerVisible;
        UpdateQuickWatchInfo();
        if (torrentsMode)
        {
            DetailWatchLabel.Text = "Выберите раздачу выше";
            AutomationProperties.SetName(DetailWatchButton, "Выберите раздачу в списке торрентов");
            DetailWatchButton.IsEnabled = false;
            DetailWatchButton.ToolTip = null;
            AutomationProperties.SetName(DetailPreviewTorrentNotice, "Выберите раздачу выше");
            DetailPreviewTorrentNotice.Visibility = playerVisible ? Visibility.Collapsed : Visibility.Visible;
        }
        else
        {
            DetailWatchLabel.Text = label;
            AutomationProperties.SetName(DetailWatchButton, label);
            DetailWatchButton.IsEnabled = true;
            DetailWatchButton.ToolTip = null;
            DetailPreviewTorrentNotice.Visibility = Visibility.Collapsed;
        }
        DetailWatchButton.Visibility = playerVisible ? Visibility.Hidden : torrentsMode ? Visibility.Collapsed : Visibility.Visible;

        var entry = SavedProgressFor(film, season, episode);
        if (entry is not null && entry.DurationMs > 0)
        {
            var percent = Math.Clamp(entry.PositionMs / entry.DurationMs * 100d, 0d, 100d);
            DetailPreviewProgressBar.Value = percent;
            DetailPreviewProgress.Visibility = Visibility.Visible;
            AutomationProperties.SetName(DetailPreviewProgressBar, $"Сохранённый прогресс {Math.Round(percent):0}%");
        }
        else
        {
            DetailPreviewProgressBar.Value = 0;
            DetailPreviewProgress.Visibility = Visibility.Collapsed;
            AutomationProperties.SetName(DetailPreviewProgressBar, string.Empty);
        }
    }

    private void ResetDetailOverview()
    {
        _detailOverviewExpanded = false;
        _detailOverviewWidth = 0;
        SetOverviewToggle(false);
        DetailOverviewToggle.Visibility = Visibility.Collapsed;
        DetailOverview.MaxHeight = 69;
        DetailOverview.TextTrimming = TextTrimming.CharacterEllipsis;
    }

    private void DetailOverviewToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_detailFilm is null)
            return;
        _detailOverviewExpanded = !_detailOverviewExpanded;
        ApplyDetailOverviewState();
    }

    private void UpdateDetailOverviewLayout(double availableWidth)
    {
        if (availableWidth > 0 && !double.IsNaN(availableWidth) && !double.IsInfinity(availableWidth))
            _detailOverviewWidth = Math.Floor(availableWidth);
        ApplyDetailOverviewState();
    }

    private void SetOverviewToggle(bool expanded)
    {
        var text = expanded ? "Свернуть" : "Развернуть";
        if (!Equals(DetailOverviewToggle.Content, text))
            DetailOverviewToggle.Content = text;
        AutomationProperties.SetName(DetailOverviewToggle, expanded ? "Свернуть описание" : "Развернуть описание");
    }

    private void ApplyDetailOverviewState()
    {
        if (_detailFilm is not { } film)
            return;
        if (_detailOverviewWidth < 80)
            return;

        var full = OverviewText(film);
        var lineHeight = DetailOverview.LineHeight;
        if (double.IsNaN(lineHeight) || lineHeight <= 0)
            lineHeight = 23;
        var collapsedHeight = Math.Round(lineHeight * DetailOverviewCollapsedLines);
        var fullHeight = MeasureOverviewHeight(full, _detailOverviewWidth);

        if (fullHeight <= collapsedHeight + 0.5)
        {
            _detailOverviewExpanded = false;
            DetailOverview.Text = full;
            DetailOverview.MaxHeight = double.PositiveInfinity;
            DetailOverview.TextTrimming = TextTrimming.None;
            DetailOverviewToggle.Visibility = Visibility.Collapsed;
            SetOverviewToggle(false);
            return;
        }

        DetailOverviewToggle.Visibility = Visibility.Visible;
        if (_detailOverviewExpanded)
        {
            DetailOverview.Text = full;
            DetailOverview.MaxHeight = double.PositiveInfinity;
            DetailOverview.TextTrimming = TextTrimming.None;
            SetOverviewToggle(true);
        }
        else
        {
            DetailOverview.Text = BuildTrimmedOverview(full, _detailOverviewWidth, collapsedHeight);
            DetailOverview.MaxHeight = collapsedHeight;
            DetailOverview.TextTrimming = TextTrimming.None;
            SetOverviewToggle(false);
        }
    }

    private double MeasureOverviewHeight(string text, double width)
    {
        if (string.IsNullOrEmpty(text) || width <= 0)
            return 0;
        var probe = new TextBlock
        {
            FontFamily = DetailOverview.FontFamily,
            FontSize = DetailOverview.FontSize,
            FontWeight = DetailOverview.FontWeight,
            FontStretch = DetailOverview.FontStretch,
            FontStyle = DetailOverview.FontStyle,
            LineHeight = DetailOverview.LineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.Wrap,
            Text = text,
        };
        probe.Measure(new Size(width, double.PositiveInfinity));
        return probe.DesiredSize.Height;
    }

    private string BuildTrimmedOverview(string text, double width, double maxHeight)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
            return string.Empty;

        var low = 0;
        var high = trimmed.Length;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            var candidate = trimmed[..mid].TrimEnd() + "…";
            if (MeasureOverviewHeight(candidate, width) <= maxHeight + 0.01)
                low = mid;
            else
                high = mid - 1;
        }

        if (low <= 0)
            return "…";

        var cut = low;
        var spaceIndex = trimmed.LastIndexOfAny(new[] { ' ', '\u00A0' }, cut - 1);
        if (spaceIndex > 0 && cut - spaceIndex <= 18)
            cut = spaceIndex;
        var result = trimmed[..cut].TrimEnd().TrimEnd(',', '.', ';', ':', '-', '—');
        if (result.Length == 0)
            result = trimmed[..cut].TrimEnd();
        return result + "…";
    }

    private static string FormatDetailFacts(Film film)
    {
        var parts = new List<string>();
        if (film.Year > 0)
            parts.Add(film.Year.ToString(CultureInfo.InvariantCulture));
        if (film.Genres is { Length: > 0 })
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in film.Genres)
            {
                var genre = (raw ?? string.Empty).Trim();
                if (genre.Length == 0 || !seen.Add(genre))
                    continue;
                parts.Add(genre);
            }
        }
        return string.Join("  ·  ", parts);
    }

    private void PrepareDetailWideArt(Film film, string title)
    {
        ResetDetailWideArtProbe();
        var backdropUrl = (film.Backdrop ?? string.Empty).Trim();
        var posterUrl = UiText.Poster(film);
        var hasPoster = posterUrl.Length > 0;
        var validBackdropUrl = backdropUrl.Length > 0 && PosterImageLoader.TryGetHttpUri(backdropUrl, out _);
        var reserveUrl = validBackdropUrl ? backdropUrl : posterUrl;
        var hasReserve = reserveUrl.Length > 0;

        _detailPreviewBackdropUrl = backdropUrl;
        _detailGalleryWideFrameUrl = null;
        _detailPreviewBackdropWide = false;
        _detailPreviewBackdropDecided = !validBackdropUrl;

        DetailBackdrop.SourceUrl = reserveUrl;
        DetailBackdrop.Title = title;
        DetailBackdrop.Stretch = Stretch.Uniform;
        DetailBackdrop.SetResourceReference(Panel.BackgroundProperty, "InkBrush");
        // No artwork: keep the preview a calm dark field without a placeholder star/title under the play pill.
        DetailBackdrop.Visibility = hasReserve ? Visibility.Visible : Visibility.Hidden;
        DetailBackdropAmbient.SourceUrl = validBackdropUrl ? backdropUrl : string.Empty;
        DetailBackdropAmbient.Title = title;
        DetailBackdropAmbient.Visibility = validBackdropUrl ? Visibility.Visible : Visibility.Collapsed;

        if (!_detailPreviewBackdropDecided)
            HookDetailBackdropProbe();
    }

    private void HookDetailBackdropProbe()
    {
        UnhookDetailBackdropProbe();
        var image = FindVisualChild<Image>(DetailBackdrop);
        if (image is null)
            return;
        var descriptor = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
        if (descriptor is null)
            return;
        _detailBackdropProbeImage = image;
        _detailBackdropProbeDescriptor = descriptor;
        descriptor.AddValueChanged(image, DetailBackdropProbe_SourceChanged);
        if (image.Source is BitmapSource existing)
            InspectDetailBackdropBitmap(existing);
    }

    private void UnhookDetailBackdropProbe()
    {
        if (_detailBackdropProbeDescriptor is not null && _detailBackdropProbeImage is not null)
            _detailBackdropProbeDescriptor.RemoveValueChanged(_detailBackdropProbeImage, DetailBackdropProbe_SourceChanged);
        _detailBackdropProbeDescriptor = null;
        _detailBackdropProbeImage = null;
    }

    private void DetailBackdropProbe_SourceChanged(object? sender, EventArgs e)
    {
        if (sender is Image { Source: BitmapSource bitmap })
            InspectDetailBackdropBitmap(bitmap);
    }

    private void InspectDetailBackdropBitmap(BitmapSource bitmap)
    {
        if (_detailPreviewBackdropDecided || _detailClosing || _isClosing || _detailFilm is null)
            return;
        if (!string.Equals(DetailBackdrop.SourceUrl, _detailPreviewBackdropUrl, StringComparison.Ordinal))
            return;
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        if (width <= 0 || height <= 0)
            return;

        UnhookDetailBackdropProbe();
        _detailPreviewBackdropDecided = true;
        _detailPreviewBackdropWide = IsDetailWideBitmap(width, height);
        if (_detailPreviewBackdropWide)
            return;

        DetailBackdropAmbient.SourceUrl = string.Empty;
        DetailBackdropAmbient.Visibility = Visibility.Collapsed;
        if (_detailGalleryWideFrameUrl is { Length: > 0 } fallbackUrl)
            ApplyDetailGalleryWideFrame(_detailFilm, _detailPreviewGeneration, fallbackUrl);
    }

    private static bool IsDetailWideBitmap(double width, double height) =>
        width > 0 && height > 0 && width >= height * DetailWideAspectRatio;

    private void DetailGallery_WideFrameReady(string filmId, string url, int previewToken)
    {
        if (_detailClosing || _isClosing || _detailFilm is not { } film)
            return;
        if (previewToken != _detailPreviewGeneration)
            return;
        if (!string.Equals(film.Id, filmId, StringComparison.Ordinal))
            return;
        var trimmed = (url ?? string.Empty).Trim();
        if (!PosterImageLoader.TryGetHttpUri(trimmed, out _))
            return;

        _detailGalleryWideFrameUrl = trimmed;
        if (!_detailPreviewBackdropDecided || _detailPreviewBackdropWide)
            return;
        ApplyDetailGalleryWideFrame(film, _detailPreviewGeneration, trimmed);
    }

    private void ApplyDetailGalleryWideFrame(Film film, int generation, string url)
    {
        if (generation != _detailPreviewGeneration || _detailClosing || _isClosing)
            return;
        if (_detailFilm is not { } current || !string.Equals(current.Id, film.Id, StringComparison.Ordinal))
            return;
        if (!PosterImageLoader.TryGetHttpUri(url, out _))
            return;
        if (DetailPlayerSlot.Visibility == Visibility.Visible || PlaybackHost.IsActive(this))
            return;

        var title = UiText.Title(film);
        DetailBackdrop.SourceUrl = url;
        DetailBackdrop.Title = title;
        DetailBackdrop.Stretch = Stretch.Uniform;
        DetailBackdrop.SetResourceReference(Panel.BackgroundProperty, "InkBrush");
        DetailBackdrop.Visibility = Visibility.Visible;
        DetailBackdropAmbient.SourceUrl = url;
        DetailBackdropAmbient.Title = title;
        DetailBackdropAmbient.Visibility = Visibility.Visible;
    }

    private void ResetDetailWideArtProbe()
    {
        _detailPreviewGeneration++;
        UnhookDetailBackdropProbe();
        _detailPreviewBackdropUrl = string.Empty;
        _detailGalleryWideFrameUrl = null;
        _detailPreviewBackdropDecided = true;
        _detailPreviewBackdropWide = false;
    }

    private void PrepareDetailGallery(Film film)
    {
        DetailGallery.WideFrameReady -= DetailGallery_WideFrameReady;
        DetailGallery.WideFrameReady += DetailGallery_WideFrameReady;
        DetailGallery.Open(film, _lifetimeCts.Token, _detailPreviewGeneration);
    }

    private void CancelDetailGalleryLoad()
    {
        DetailGallery.CancelPending();
    }

    private void ResetDetailGallery()
    {
        ResetDetailWideArtProbe();
        DetailGallery.Reset();
    }

    private bool TryHandleDetailBackKey()
    {
        return DetailGallery.CloseZoomIfOpen();
    }
}

internal sealed class OnlineOptionRow
{
    public OnlineOptionRow(StreamOption option)
    {
        Option = option;
        var quality = UiText.Quality(option);
        var studio = (option.Studio ?? string.Empty).Trim();
        var rawLabel = (option.Label ?? string.Empty).Trim();
        Label = rawLabel.Length > 0
            ? rawLabel
            : quality.Length > 0 ? quality : "Вариант воспроизведения";

        var parts = new List<string>();
        if (studio.Length > 0 && !string.Equals(studio, Label, StringComparison.OrdinalIgnoreCase))
            parts.Add(studio);
        if (quality.Length > 0 && !Label.Contains(quality, StringComparison.OrdinalIgnoreCase))
            parts.Add(quality);
        if (option.RuntimeWarning.Length > 0) parts.Add(option.RuntimeWarning);
        if (option.Source is { } source && !Label.Contains(source.Provider)) parts.Insert(0, source.Provider);
        Secondary = parts.Count == 0 ? "Онлайн-поток" : string.Join(" · ", parts);
        AutomationName = string.Equals(Secondary, "Онлайн-поток", StringComparison.Ordinal)
            ? Label
            : $"{Label}, {Secondary}";
    }

    public StreamOption Option { get; }
    public string Label { get; }
    public string Secondary { get; }
    public string AutomationName { get; }
    public string DownloadAutomationName => "Скачать: " + Label;
}
