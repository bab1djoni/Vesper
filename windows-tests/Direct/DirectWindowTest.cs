using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Automation;
using LibVLCSharp.WPF;
using Vesper;

internal static class DirectWindowTest
{
    internal static Task<IReadOnlyList<StreamOption>> LoadRowsAsync(Film film, bool playOk = false, bool siteOnly = false)
    {
        var done = new TaskCompletionSource<IReadOnlyList<StreamOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new Vesper.App();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var window = new MainWindow
                {
                    WindowStartupLocation = WindowStartupLocation.Manual, Top = -32000, Left = -32000,
                    ShowInTaskbar = false, ShowActivated = false
                };
                app.Dispatcher.InvokeAsync(async () =>
                {
                    try
                    {
                        int discoveries = 0;
                        var pending = new TaskCompletionSource<IReadOnlyList<StreamOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (siteOnly)
                        {
                            CinemaPlayback.ResetPrepareCacheForTests();
                            CinemaPlayback.PageFetchOverride = (_, _) => Task.FromResult(new CinemaPlayback.CinemaPageResponse(
                                200, """{"is_trailer":false,"kp_id":111,"slug":"offline"}"""));
                            CinemaPlayback.OptionsDiscoveryOverride = (_, ct) =>
                            {
                                discoveries++;
                                return pending.Task.WaitAsync(ct);
                            };
                            CinemaPlayback.MediaProbeOverride = (_, _) => Task.FromResult(CinemaPlayback.CinemaMediaStatus.Ok);
                        }
                        typeof(MainWindow).GetMethod("OpenDetailForFilm", BindingFlags.NonPublic | BindingFlags.Instance)!
                            .Invoke(window, new object?[] { film, null });
                        var button = (Button)window.FindName("QualityVoiceButton");
                        for (int i = 0; i < 40 && !button.IsVisible; i++) await Task.Delay(50);
                        if (!button.IsVisible)
                        {
                            var parts = new List<string>();
                            for (DependencyObject? p = button; p != null; p = System.Windows.Media.VisualTreeHelper.GetParent(p))
                                if (p is FrameworkElement e && e.Name != "") parts.Add($"{e.Name}={e.Visibility}/{e.IsEnabled}");
                            throw new Exception("Unavailable quality button " + string.Join(" ", parts));
                        }
                        var providers = (RadioButton)window.FindName("TabOnline");
                        var site = (RadioButton)window.FindName("TabSite");
                        var launch = (Button)window.FindName("SiteWatchButton");
                        if (providers.IsChecked != true || !site.IsVisible || launch.IsVisible || CinemaPlayback.ActiveView != null)
                            throw new Exception("Providers must open first without the site player");
                        site.IsChecked = true;
                        if (button.IsVisible || !launch.IsVisible || CinemaPlayback.ActiveView != null)
                            throw new Exception("Site tab must wait for an explicit click");
                        if (siteOnly)
                        {
                            if (button.IsEnabled || discoveries != 1 || CinemaPlayback.PageFetchCount != 1
                                || CinemaPlayback.PrepareCacheHits == 0)
                                throw new Exception("Card did not start both provider discovery and site preparation");
                            pending.SetResult([new StreamOption("HD", "https://cdn.example.org/test.mp4", 720, "Дубляж")]);
                            var options = (ItemsControl)window.FindName("OnlineOptionsList");
                            for (int i = 0; i < 100 && options.Items.Count == 0; i++) await Task.Delay(30);
                            if (options.Items.Count != 1 || discoveries != 1 || !button.IsEnabled
                                || CinemaPlayback.ActiveView != null || PlaybackHost.IsActive(window))
                                throw new Exception("Provider search did not finish in the background without playback");
                            Console.WriteLine("PASS automatic search, shared site preparation, tab switch without autoplay");
                            CinemaPlayback.ResetPrepareCacheForTests();
                            int calls = 0;
                            CinemaPlayback.PageFetchOverride = (_, _) =>
                            {
                                calls++;
                                return Task.FromResult(new CinemaPlayback.CinemaPageResponse(451, ""));
                            };
                            try
                            {
                                launch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                var error = (TextBlock)window.FindName("SiteError");
                                for (int i = 0; i < 100 && !error.IsVisible; i++) await Task.Delay(50);
                                if (calls != 1 || !error.IsVisible || error.Text != CinemaPlayback.LegalUnavailableMessage
                                    || !launch.IsEnabled || CinemaPlayback.ActiveView != null)
                                    throw new Exception($"Site error handling failed: calls={calls} visible={error.IsVisible}");
                            }
                            finally { CinemaPlayback.PageFetchOverride = null; }
                            var other = (Button)window.FindName("SiteOtherButton");
                            if (!other.IsVisible) throw new Exception("Missing alternate source action");
                            other.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            if (providers.IsChecked != true) throw new Exception("Alternate source action did not return to providers");
                        }
                        providers.IsChecked = true;
                        window.UpdateLayout();
                        if (!button.IsVisible || launch.IsVisible || CinemaPlayback.ActiveView != null)
                            throw new Exception("Returning to providers must hide site controls");
                        if (siteOnly)
                        {
                            var prepared = (ItemsControl)window.FindName("OnlineOptionsList");
                            if (discoveries != 1 || !prepared.IsVisible || prepared.Items.Count != 1)
                                throw new Exception($"Returning to providers lost the preloaded list: searches={discoveries}, visible={prepared.IsVisible}, rows={prepared.Items.Count}, content={((FrameworkElement)window.FindName("OnlineContentPanel")).Visibility}");
                            await CheckSeriesPreparationAsync(window, film, site, providers);
                            done.TrySetResult(Array.Empty<StreamOption>());
                            return;
                        }
                        var list = (ItemsControl)window.FindName("OnlineOptionsList");
                        for (int i = 0; i < 220 && list.Items.Count == 0; i++) await Task.Delay(100);
                        window.UpdateLayout();
                        void Expand()
                        {
                            var more = (Button)window.FindName("ToggleOptions");
                            if (more.IsVisible && more.Content.ToString()!.StartsWith("Все варианты"))
                                more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        int compactCount = list.Items.Count;
                        Expand();
                        if (list.Items.Count < compactCount) throw new Exception("Missing expanded choices");
                        Console.WriteLine($"PASS {compactCount} groups, {list.Items.Count} exact options");
                        var rows = list.Items.Cast<OnlineOptionRow>().Select(r => r.Option).ToArray();
                        if (!list.IsVisible || rows.Length == 0)
                        {
                            var status = new[] { "OnlineErrorTitle", "OnlineEmptyTitle", "OnlineErrorHint", "OnlineEmptyHint" }
                                .Select(name => (TextBlock)window.FindName(name)).Where(t => t.IsVisible).Select(t => t.Text);
                            throw new Exception("Empty quality list " + string.Join(" ", status));
                        }
                        if (rows.Select(r => r.Source?.Provider).Distinct().Count() > 1)
                        {
                            var filters = ((Panel)window.FindName("SourceFilterPanel")).Children.OfType<RadioButton>().ToArray();
                            foreach (var filter in filters.Skip(1))
                            {
                                filter.IsChecked = true;
                                Expand();
                                var expected = rows.Where(r => r.Source?.Provider == filter.Content.ToString());
                                if (list.Items.Count == 0 || !list.Items.Cast<OnlineOptionRow>().Select(r => r.Option).SequenceEqual(expected))
                                    throw new Exception("Provider filter returned other sources");
                            }
                            filters[0].IsChecked = true;
                            Expand();
                            if (filters.Length < 3 || list.Items.Count != rows.Length) throw new Exception("Provider filter reset failed");
                            Console.WriteLine("PASS WPF provider filters and reset");
                        }
                        if (playOk)
                        {
                            await PlaySelectedAsync(window, list, 720);
                            await PlaySelectedAsync(window, list, 480);
                        }
                        done.TrySetResult(rows);
                    }
                    catch (Exception e) { done.TrySetException(e); }
                    finally
                    {
                        CinemaPlayback.PageFetchOverride = null;
                        CinemaPlayback.MediaProbeOverride = null;
                        CinemaPlayback.OptionsDiscoveryOverride = null;
                        window.Close();
                        app.Shutdown();
                    }
                }, System.Windows.Threading.DispatcherPriority.Loaded);
                window.Show();
                System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception e) { done.TrySetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(75));
    }

    private static async Task CheckSeriesPreparationAsync(MainWindow window, Film film, RadioButton site, RadioButton providers)
    {
        void Invoke(string name, params object?[] args) =>
            typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args);
        Invoke("CloseDetail");
        CinemaPlayback.PageFetchOverride = (address, _) =>
        {
            string episode = address.Split("episode-").Last().TrimEnd('/');
            string page = """{"is_trailer":false,"kp_id":111,"slug":"offline","currentSeasonSlug":"1","currentEpisodeSlug":"EP"}""";
            return Task.FromResult(new CinemaPlayback.CinemaPageResponse(200, page.Replace("EP", episode)));
        };
        var started = new List<int>();
        CancellationToken first = default, last = default;
        var pending = new TaskCompletionSource<IReadOnlyList<StreamOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CinemaPlayback.OptionsDiscoveryOverride = (prep, ct) =>
        {
            started.Add(prep.Episode);
            if (prep.Episode == 1) first = ct;
            if (prep.Episode == 3) last = ct;
            return prep.Episode == 2 ? Task.FromResult<IReadOnlyList<StreamOption>>(
                [new StreamOption("HD", "https://cdn.example.org/second.mp4", 720, "Дубляж")]) : pending.Task.WaitAsync(ct);
        };
        Invoke("OpenDetailForFilm", film with { Id = "zona/tvseries/offline", Series = true }, null);
        Invoke("CancelEpisodePickerLoads");
        site.IsChecked = true;
        Invoke("EpisodeChip_Checked", new RadioButton { Tag = 2 }, new RoutedEventArgs());
        var list = (ItemsControl)window.FindName("OnlineOptionsList");
        for (int i = 0; i < 100 && list.Items.Count == 0; i++) await Task.Delay(30);
        providers.IsChecked = true;
        if (!first.IsCancellationRequested || !started.SequenceEqual(new[] { 1, 2 })
            || list.Items.Count != 1 || ((OnlineOptionRow)list.Items[0]).Option.Url != "https://cdn.example.org/second.mp4")
            throw new Exception("Series prefetch failed on episode change: " + string.Join(",", started));
        Invoke("EpisodeChip_Checked", new RadioButton { Tag = 3 }, new RoutedEventArgs());
        Invoke("CloseDetail");
        if (!last.IsCancellationRequested || CinemaPlayback.ActiveView != null || PlaybackHost.IsActive(window))
            throw new Exception("Closing the detail must cancel provider discovery");
        Console.WriteLine("PASS series, episode change on site tab, cancellation on navigation");
    }

    private static async Task PlaySelectedAsync(MainWindow window, ItemsControl list, int height)
    {
        var row = list.Items.Cast<OnlineOptionRow>().FirstOrDefault(r => r.Option.Height == height
            && DownloadSources.IsOkVideoFile(new Uri(r.Option.Url))) ?? throw new Exception($"No {height}p MP4");
        list.UpdateLayout();
        var panel = list.ItemContainerGenerator.ContainerFromItem(row);
        var button = Buttons(panel).First(b => AutomationProperties.GetName(b) == row.AutomationName);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var slot = (Panel)window.FindName("DetailPlayerSlot");
        for (int i = 0; i < 100 && !PlaybackHost.IsActive(window); i++) await Task.Delay(20);
        var view = slot.Children.OfType<PlayerWindow>().Single();
        ((Button)view.FindName("MuteButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var source = typeof(PlayerWindow).GetField("_source", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view);
        if (!ReferenceEquals(source, row.Option)) throw new Exception("Unexpected media source");
        var output = (VideoView)view.FindName("PlayerView");
        for (int i = 0; i < 200; i++)
        {
            if (output.MediaPlayer is { } mp)
            {
                if (!mp.Mute) mp.Mute = true;
                if (mp.Mute && mp.Time > 1000 && mp.VoutCount > 0)
                {
                    Console.WriteLine($"PASS WPF selected OK {height}p time={mp.Time} video outputs={mp.VoutCount}");
                    PlaybackHost.Stop(window);
                    await Task.Delay(400);
                    var info = (TextBlock)window.FindName("QuickWatchInfo");
                    if (StateStore.LastDirect != row.Option.Preference || !info.Text.Contains($"{height}p")
                        || !info.Text.Contains("Как в прошлый раз"))
                        throw new Exception("Last played option was not restored to the quick action");
                    Console.WriteLine($"PASS WPF remembers {height}p after playback");
                    return;
                }
            }
            await Task.Delay(100);
        }
        throw new Exception("No native video output from selected row");
    }

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        if (parent is Button button) yield return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Buttons(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
}
