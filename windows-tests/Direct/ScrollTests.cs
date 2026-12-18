using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Vesper;

internal static class ScrollTests
{
    private static void Wheel(UIElement source, int delta = -120)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
            { RoutedEvent = Mouse.PreviewMouseWheelEvent };
        source.RaiseEvent(args);
        if (args.Handled) return;
        args.RoutedEvent = Mouse.MouseWheelEvent;
        source.RaiseEvent(args);
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new Exception("Wheel: " + label);
        Console.WriteLine("PASS wheel " + label);
    }

    internal static async Task DetailAsync(MainWindow window)
    {
        var page = window.DetailScroll;
        var episodes = window.DetailEpisodeScroll;
        var gallery = window.DetailGallery;
        var strip = (StackPanel)gallery.FindName("DetailGalleryStrip");
        gallery.Visibility = Visibility.Visible;
        for (int i = 0; i < 10; i++)
            strip.Children.Add(new Button { Content = new Image(), Style = (Style)gallery.FindResource("GalleryThumbButtonStyle") });
        var frame = (Button)strip.Children[0];
        var chip = new RadioButton { Content = "1", Style = (Style)window.FindResource("EpisodeNumberStyle") };
        var range = new RadioButton { Content = "1–50", Style = (Style)window.FindResource("EpisodeRangeStyle") };
        var season = new RadioButton { Content = "Сезон 1", Style = (Style)window.FindResource("SeasonTabStyle") };
        window.DetailEpisodePanel.Children.Add(chip);
        window.EpisodeRangePanel.Children.Add(range);
        window.SeasonTabsPanel.Children.Add(season);
        episodes.Visibility = window.EpisodeRangeScroll.Visibility = window.SeasonTabsRegion.Visibility = Visibility.Visible;
        await Task.Delay(280);
        page.ScrollToTop();
        window.UpdateLayout();
        Check(page.ScrollableHeight > 0 && episodes.ScrollableHeight == 0, "short list on scrollable page");
        foreach (var (target, label) in new (FrameworkElement, string)[] {
            (chip, "episode"), (range, "range"), (season, "season"), (frame, "gallery"),
            (window.DetailPoster, "poster"), (window.QuickWatchButton, "watch"), (window.OnlineOptionsList, "sources") })
        {
            Wheel(target);
            await Task.Delay(260);
            Check(target.IsVisible && page.VerticalOffset > 0, $"page moves over {label}");
            page.ScrollToTop();
            window.UpdateLayout();
        }

        for (int i = 2; i < 170; i++)
            window.DetailEpisodePanel.Children.Add(new RadioButton { Content = i, Style = chip.Style });
        window.UpdateLayout();
        Check(episodes.ScrollableHeight > 0, "long list");
        Wheel(chip);
        await Task.Delay(260);
        Check(episodes.VerticalOffset > 0 && page.VerticalOffset == 0, "scroll inside list only");
        episodes.ScrollToBottom();
        window.UpdateLayout();
        Wheel(window.DetailEpisodePanel.Children[^1]);
        await Task.Delay(260);
        Check(page.VerticalOffset > 0, "continue down at last episode");
        episodes.ScrollToTop();
        window.UpdateLayout();
        Wheel(chip, 120);
        await Task.Delay(260);
        Check(page.VerticalOffset == 0, "continue up at first episode");
        var offsets = new List<double>();
        void Record(object sender, ScrollChangedEventArgs e)
        {
            if (e.OriginalSource == page) offsets.Add(page.VerticalOffset);
        }
        page.ScrollChanged += Record;
        Wheel(frame);
        Wheel(frame);
        Wheel(frame);
        await Task.Delay(320);
        page.ScrollChanged -= Record;
        Check(page.VerticalOffset > 0 && (!Motion.Enabled || offsets.Distinct().Count() > 1),
            $"animated burst ({offsets.Count} steps, offset={page.VerticalOffset}, animation={Motion.Enabled})");
        Check(offsets.SequenceEqual(offsets.Order()), "no backward jumps");
        var before = page.VerticalOffset;
        Wheel(frame);
        Wheel(frame, 120);
        await Task.Delay(260);
        Check(page.VerticalOffset < before, "reverse immediately");
        var galleryScroll = (ScrollViewer)gallery.FindName("DetailGalleryScroll");
        ((Button)gallery.FindName("DetailGalleryNextButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(260);
        Check(galleryScroll.HorizontalOffset > 0, "gallery arrows still work");
    }

    internal static async Task CatalogAsync(MainWindow window, Film film)
    {
        await Task.Delay(260);
        var page = window.MainScroll;
        var toolbar = new CatalogToolbar();
        var card = (FrameworkElement)((DataTemplate)window.FindResource("PosterCardTemplate")).LoadContent();
        card.Width = 190;
        card.DataContext = new FilmCardVm(film);
        var panel = new StackPanel { MinHeight = 4000 };
        panel.Children.Add(toolbar);
        panel.Children.Add(card);
        window.ContentRoot.Children.Add(panel);
        toolbar.FiltersButton.IsChecked = true;
        toolbar.FiltersButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(300);
        page.ScrollToTop();
        window.UpdateLayout();
        foreach (var list in new[] { toolbar.GenreScroll, toolbar.CountryScroll })
        {
            list.ScrollToBottom();
            window.UpdateLayout();
            var last = ((Panel)list.Content).Children[^1];
            Wheel(last);
            await Task.Delay(260);
            Check(last.IsVisible && page.VerticalOffset > 0, $"pass through {list.Name}");
            page.ScrollToTop();
            window.UpdateLayout();
        }
        var poster = (Grid)card.FindName("PosterBox");
        var button = (Button)card.FindName("CardButton");
        void Hover(RoutedEvent type) => button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            { RoutedEvent = type });
        Hover(Mouse.MouseEnterEvent);
        await Task.Delay(240);
        Check(poster.RenderTransform is ScaleTransform zoom && zoom.ScaleX == (Motion.Enabled ? 1.015 : 1), "poster hover");
        Hover(Mouse.MouseLeaveEvent);
        for (int i = 0; i < 12; i++)
        {
            Wheel(poster.Children[0], -10);
            await Task.Delay(5);
        }
        await Task.Delay(260);
        Check(page.VerticalOffset > 0 && ((ScaleTransform)poster.RenderTransform).ScaleX == 1,
            $"small deltas over catalog poster, offset={page.VerticalOffset}");
        var sort = toolbar.SortBox.SelectedIndex;
        var before = page.VerticalOffset;
        Wheel(toolbar.SortBox);
        await Task.Delay(260);
        Check(toolbar.SortBox.SelectedIndex == sort && page.VerticalOffset > before, "closed combo scrolls without sorting");
    }
}
