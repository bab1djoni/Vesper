using System.Reflection;
using System.Runtime.InteropServices;
using System.IO;
using Vesper.DesktopSmoke;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Controls.Primitives;
using System.Windows.Automation;
using LibVLCSharp.WPF;
using Vesper;

internal static class DirectWindowTest
{
    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutGetNumDevs();

    // LibVLC cannot report mute without an active audio output. Always check
    // the player controls, including on runners without a playback device.
    private static bool IsMuted(PlayerWindow view, LibVLCSharp.Shared.MediaPlayer player, bool checkNativeMute) =>
        ((FrameworkElement)view.FindName("VolumeMuteCross")).Visibility == Visibility.Visible
        && ((TextBlock)view.FindName("VolumeText")).Text == "0%"
        && (!checkNativeMute || player.Mute);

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
                        if (film.Anime)
                        {
                            await AnimeWindowTest.RunAsync(window, film);
                            done.TrySetResult([]);
                            return;
                        }
                        var clip = siteOnly ? File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "seek.mp4")) : null;
                        using var first = clip == null ? null : new LoopbackRangeServer(clip, "video/mp4", "first.mp4");
                        using var second = clip == null ? null : new LoopbackRangeServer(clip, "video/mp4", "second.mp4");
                        int discoveries = 0;
                        var pending = new TaskCompletionSource<IReadOnlyList<StreamOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
                        if (siteOnly)
                        {
                            CinemaPlayback.ResetPrepareCacheForTests();
                            CinemaPlayback.PageFetchOverride = (_, _) => Task.FromResult(new CinemaPlayback.CinemaPageResponse(
                                200, """{"is_trailer":false,"kp_id":111,"slug":"offline"}"""));
                            CinemaPlayback.OptionsDiscoveryOverride = (_, ct) =>
                            {
                                Interlocked.Increment(ref discoveries);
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
                            if (window.FindName("SiteShareAudio") != null)
                                throw new Exception("Site audio capture must not have a switch");
                            for (int i = 0; i < 100 && Volatile.Read(ref discoveries) == 0; i++) await Task.Delay(50);
                            if (button.IsEnabled || discoveries != 1 || CinemaPlayback.PageFetchCount != 1
                                || CinemaPlayback.PrepareCacheHits == 0)
                                throw new Exception($"Card preparation: enabled={button.IsEnabled}, discoveries={discoveries}, fetches={CinemaPlayback.PageFetchCount}, reused={CinemaPlayback.PrepareCacheHits}");
                            await CheckPreviewsAsync(window, film, pending);
                            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            _ = typeof(MainWindow).GetMethod("LoadCinemaOnlineOptionsAsync",
                                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
                            pending.SetResult([new StreamOption("HD", "https://cdn.example.org/test.mp4", 720, "Дубляж"),
                                new StreamOption("SD", "https://cdn.example.org/test2.mp4", 480, "Оригинал")]);
                            var options = (ItemsControl)window.FindName("OnlineOptionsList");
                            for (int i = 0; i < 100 && !button.IsEnabled; i++) await Task.Delay(30);
                            if (options.Items.Count != 2 || discoveries != 2 || !button.IsEnabled
                                || CinemaPlayback.ActiveView != null || PlaybackHost.IsActive(window))
                                throw new Exception($"Provider search did not finish in the background: rows={options.Items.Count} discoveries={discoveries} enabled={button.IsEnabled}");
                            Console.WriteLine("PASS automatic search, shared site preparation, tab switch without autoplay");
                            CinemaPlayback.ResetPrepareCacheForTests();
                            int calls = 0;
                            CinemaPlayback.PageFetchOverride = (_, _) =>
                            {
                                calls++;
                                return Task.FromResult(new CinemaPlayback.CinemaPageResponse(451, ""));
                            };
                            var other = (Button)window.FindName("SiteOtherButton");
                            try
                            {
                                launch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                var error = (TextBlock)window.FindName("SiteError");
                                for (int i = 0; i < 100 && !error.IsVisible; i++) await Task.Delay(50);
                                if (calls != 1 || !error.IsVisible || error.Text != CinemaPlayback.LegalUnavailableMessage
                                    || !launch.IsEnabled || !other.IsVisible || CinemaPlayback.ActiveView != null)
                                    throw new Exception($"Site error handling failed: calls={calls} visible={error.IsVisible}");

                                calls = 0;
                                var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                                CinemaPlayback.PageFetchOverride = async (_, token) =>
                                {
                                    calls++;
                                    await release.Task.WaitAsync(token);
                                    throw new TaskCanceledException("connection timed out", new TimeoutException());
                                };
                                launch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                for (int i = 0; i < 100 && CinemaPlayback.ActiveView is not { IsLoaded: true }; i++) await Task.Delay(50);
                                bool canLeave = CinemaPlayback.ActiveView is { LoadingVisible: true } opening
                                    && Buttons(opening).Any(b => b.IsVisible && Equals(b.Content, "Другие источники"));
                                release.TrySetResult();
                                if (!canLeave) throw new Exception("Cannot switch sources while the site is loading");
                                for (int i = 0; i < 100 && !error.IsVisible; i++) await Task.Delay(50);
                                if (calls != 2 || !error.IsVisible || !error.Text.Contains(CinemaPlayback.PageTimeoutMessage)
                                    || !error.Text.Contains("Провайдеры") || !launch.IsEnabled || CinemaPlayback.ActiveView != null)
                                    throw new Exception($"Site timeout did not offer other sources: calls={calls} error={error.Text}");
                            }
                            finally { CinemaPlayback.PageFetchOverride = null; }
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
                            if (discoveries != 2 || !prepared.IsVisible || prepared.Items.Count != 2)
                                throw new Exception($"Returning to providers lost the preloaded list: searches={discoveries}, visible={prepared.IsVisible}, rows={prepared.Items.Count}, content={((FrameworkElement)window.FindName("OnlineContentPanel")).Visibility}");
                            // Discovery accepts only HTTPS. Bind the verified options to the local player fixtures.
                            foreach (OnlineOptionRow row in prepared.Items)
                                typeof(StreamOption).GetProperty(nameof(StreamOption.Url))!.SetValue(row.Option,
                                    row.Option.Height == 720 ? first!.Url : second!.Url);
                            await CheckSourceSwitchAsync(window, prepared, second!);
                            await CheckSeriesPreparationAsync(window, film, site, providers);
                            await CheckSiteAudioAsync();
                            await ScrollTests.CatalogAsync(window, film);
                            CheckCatalogNavigation(window);
                            done.TrySetResult(Array.Empty<StreamOption>());
                            return;
                        }
                        var list = (ItemsControl)window.FindName("OnlineOptionsList");
                        var retry = (Button)window.FindName("OnlineEmptyRetryButton");
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            for (int i = 0; i < 220 && list.Items.Count == 0 && !retry.IsVisible; i++) await Task.Delay(100);
                            if (attempt > 0 || !playOk || list.Items.Count > 0 || !retry.IsVisible) break;
                            Console.WriteLine("Initial provider search empty, retrying via UI");
                            retry.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        }
                        // Live provider assertions below inspect all qualities, including late arrivals.
                        await (Task)typeof(MainWindow).GetMethod("EnsureOnlineLoadedAsync",
                            BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null)!;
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
                            Expand();
                            await CheckSourceSwitchAsync(window, list, null);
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
        return done.Task.WaitAsync(TimeSpan.FromSeconds(playOk ? 150 : 75));
    }

    private static async Task CheckPreviewsAsync(MainWindow window, Film film,
        TaskCompletionSource<IReadOnlyList<StreamOption>> pending)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var publish = typeof(MainWindow).GetMethod("PublishCinemaSnapshot", flags)!;
        var wait = typeof(MainWindow).GetMethod("WaitForCinemaOptionsAsync", flags)!;
        var source = new VideoSource(VideoRequest.From(film, 0, 0), "ОК", "123", "", 0);
        var low = new StreamOption("SD", "https://cdn.example.org/low.mp4", 480, "Дубляж") { Source = source };
        var high = low with { Url = "https://cdn.example.org/high.mp4", Height = 1080 };
        var other = low with { Source = source with { Provider = "RUTUBE" }, Url = "https://cdn.example.org/a.m3u8" };
        var first = (Task)wait.Invoke(window, [null])!;
        var exact = (Task)wait.Invoke(window, [WatchSource.From(high)])!;
        publish.Invoke(window, [new[] { low }]);
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        if (exact.IsCompleted || window.OnlineOptionsList.Items.Count != 1)
            throw new Exception("Preview must unblock play, but resume waits for the saved quality");
        publish.Invoke(window, [new[] { high, other, low }]);
        await exact.WaitAsync(TimeSpan.FromSeconds(3));
        RadioButton Pick(Panel panel, string label) =>
            panel.Children.OfType<RadioButton>().Single(chip => Equals(chip.Content, label));
        Pick(window.SourceFilterPanel, "ОК").IsChecked = true;
        Pick(window.QualityFilterPanel, "≈480p").IsChecked = true;
        publish.Invoke(window, [new[] { other, high, low with { ResolvedAt = 123 } }]);
        var selected = window.OnlineOptionsList.Items.Cast<OnlineOptionRow>().Single();
        if (!ReferenceEquals(selected.Option, low) || Pick(window.SourceFilterPanel, "ОК").IsChecked != true
            || Pick(window.QualityFilterPanel, "≈480p").IsChecked != true)
            throw new Exception("Late provider reordered the selected stream or reset its filters");
        publish.Invoke(window, [new[] { other with { Height = 720 } }]);
        if (window.OnlineOptionsList.Items.Count != 1)
            throw new Exception("Stale filters hid all remaining options");
        publish.Invoke(window, [new[] { other, high, low }]);
        var missing = WatchSource.From(high with { Height = 2160 });
        var resume = (Task)wait.Invoke(window, [missing])!;
        pending.SetException(new IOException("Closed after the second preview"));
        await resume.WaitAsync(TimeSpan.FromSeconds(3));
        var match = typeof(MainWindow).GetMethod("MatchOnlineSelection", flags)!;
        if (match.Invoke(window, [missing]) != null || !ReferenceEquals(match.Invoke(window, [WatchSource.From(low)]), low))
            throw new Exception("Interrupted search may only resume an exact match");
        Console.WriteLine("PASS early playback, exact resume, late snapshots preserve the selected stream and filters");
    }

    private static async Task CheckSiteAudioAsync()
    {
        const string audioFlag = "--disable-features=AudioServiceOutOfProcess";
        var playback = CinemaPlayerView.PlaybackConfiguration();
        var discovery = CinemaPlayerView.DiscoveryConfiguration();
        if (!playback.Arguments.Contains(audioFlag) || discovery.Arguments.Contains(audioFlag)
            || string.Equals(playback.Folder, discovery.Folder, StringComparison.OrdinalIgnoreCase))
            throw new Exception("Only the site player must use the capture-compatible WebView2 profile");

        var timeout = TimeSpan.FromSeconds(15);
        var search = await CinemaPlayerView.GetDiscoveryEnvironmentAsync(timeout, CancellationToken.None);
        var player = await CinemaPlayerView.GetPlaybackEnvironmentAsync(timeout, CancellationToken.None);
        var reopened = await CinemaPlayerView.GetPlaybackEnvironmentAsync(timeout, CancellationToken.None);
        if (!string.Equals(search.UserDataFolder, discovery.Folder, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(player.UserDataFolder, playback.Folder, StringComparison.OrdinalIgnoreCase)
            || !ReferenceEquals(player, reopened))
            throw new Exception("Opening and reopening the player must reuse the playback profile");
        Console.WriteLine("PASS site audio capture without a switch, separate discovery and reused playback profile");
    }

    private static void CheckCatalogNavigation(MainWindow window)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var header = typeof(MainWindow).GetMethod("SetSectionHeader", flags)!;
        var select = typeof(MainWindow).GetMethod("SetNavChecked", flags)!;
        if (window.FindName("NavAnime") != null || window.FindName("HomeCountText") != null ||
            window.FindName("ContinueCountText") != null)
            throw new Exception("Redundant navigation or home counter still present");

        foreach (var (section, expected) in new[] {
            ("movies", window.NavMovies), ("anime-movies", window.NavMovies),
            ("series", window.NavSeries), ("anime-series", window.NavSeries) })
        {
            header.Invoke(window, ["search", 127]);
            if (window.SectionCount.Visibility != Visibility.Visible || window.SectionCount.Text != "127 результатов")
                throw new Exception("Search count is missing");
            select.Invoke(window, [section]);
            header.Invoke(window, [section, 127]);
            if (expected.IsChecked != true || window.SectionCount.Visibility != Visibility.Collapsed
                || window.SectionCount.Text.Length != 0)
                throw new Exception("Incorrect sidebar or count in " + section);
        }
        header.Invoke(window, ["favorites", 5]);
        if (window.SectionCount.Visibility != Visibility.Visible || window.SectionCount.Text != "Сохранено: 5")
            throw new Exception("Favorites count is missing");
        header.Invoke(window, ["favorites", 0]);
        if (window.SectionCount.Visibility != Visibility.Collapsed)
            throw new Exception("Empty favorites kept a stale counter");
        Console.WriteLine("PASS sidebar, anime subcategories and counters only for search and favorites");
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
        for (int i = 0; i < 100 && !first.CanBeCanceled; i++) await Task.Delay(50);
        if (!first.CanBeCanceled) throw new Exception("Episode 1 discovery did not start");
        Invoke("EpisodeChip_Checked", new RadioButton { Tag = 2 }, new RoutedEventArgs());
        var list = (ItemsControl)window.FindName("OnlineOptionsList");
        for (int i = 0; i < 100 && list.Items.Count == 0; i++) await Task.Delay(30);
        providers.IsChecked = true;
        if (!first.IsCancellationRequested || !started.SequenceEqual(new[] { 1, 2 })
            || list.Items.Count != 1 || ((OnlineOptionRow)list.Items[0]).Option.Url != "https://cdn.example.org/second.mp4")
            throw new Exception("Series prefetch failed on episode change: " + string.Join(",", started));
        await ScrollTests.DetailAsync(window);
        Invoke("EpisodeChip_Checked", new RadioButton { Tag = 3 }, new RoutedEventArgs());
        for (int i = 0; i < 100 && !last.CanBeCanceled; i++) await Task.Delay(50);
        if (!last.CanBeCanceled) throw new Exception("Episode 3 discovery did not start");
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
        var hwnd = new WindowInteropHelper(window).Handle;
        PlayerNative.GetWindowRect(hwnd, out var before);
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
                    await CheckPlayerModesAsync(window, view, output);
                    ((Button)view.FindName("CloseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(400);
                    PlayerNative.GetWindowRect(hwnd, out var after);
                    if (PlaybackHost.IsActive(window) || !before.Equals(after) || !button.IsEnabled)
                        throw new Exception($"Back did not restore window: {before.Width}x{before.Height} -> {after.Width}x{after.Height}");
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

    private static async Task CheckSourceSwitchAsync(MainWindow window, ItemsControl rows, LoopbackRangeServer? second)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        PlayerNative.GetWindowRect(hwnd, out var before);
        var row = rows.Items.Cast<OnlineOptionRow>().First(r => r.Option.Height == 720
            && (second != null || DownloadSources.IsOkVideoFile(new Uri(r.Option.Url))));
        rows.UpdateLayout();
        var button = Buttons(rows.ItemContainerGenerator.ContainerFromItem(row)).First(b => AutomationProperties.GetName(b) == row.AutomationName);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var surface = ((IPlaybackShell)window).PlaybackSurface;
        for (int i = 0; i < 100 && !PlaybackHost.IsActive(window); i++) await Task.Delay(20);
        var view = surface.Children.OfType<PlayerWindow>().Single();
        ((Button)view.FindName("MuteButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var output = (VideoView)view.FindName("PlayerView");
        for (int i = 0; i < 400 && output.MediaPlayer is not { Time: > 380, VoutCount: > 0 }; i++) await Task.Delay(50);
        if (output.MediaPlayer is not { Time: > 0, VoutCount: > 0 } mp)
            throw new Exception("No video output from fullscreen fixture");
        mp.Time = 30000;
        for (int i = 0; i < 250 && mp.Time < 30000; i++) await Task.Delay(50);
        if (mp.Time < 30000) throw new Exception($"Seek failed: {mp.Time}");
        if (second == null)
        {
            var chrome = (FrameworkElement)view.FindName("ChromeRoot");
            for (int i = 0; i < 160 && chrome.Opacity > 0; i++) await Task.Delay(50);
            if (mp.Time < 30000 || chrome.Opacity > 0) throw new Exception($"Seek or autohide failed {mp.Time} {chrome.Opacity}");
            Console.WriteLine($"PASS controls hidden during playback time={mp.Time}");
        }
        mp.SetPause(true);
        await Task.Delay(150);
        var pausedAt = mp.Time;
        bool checkNativeMute = second == null || waveOutGetNumDevs() > 0;
        if (!checkNativeMute) Console.WriteLine("No Windows audio device: checking mute in player controls only");
        await CheckPlayerModesAsync(window, view, output, checkNativeMute);
        await Task.Delay(250);
        ((Button)view.FindName("SourcesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var list = (StackPanel)view.FindName("SourceList");
        list.Children.OfType<Button>().First(b => b.Tag is StreamOption { Height: 480 } o && (second != null || DownloadSources.IsOkVideoFile(new Uri(o.Url))))
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 400 && view.LastPlayedSource?.Height != 480; i++) await Task.Delay(50);
        for (int i = 0; i < 40 && mp.State != LibVLCSharp.Shared.VLCState.Paused; i++) await Task.Delay(50);
        if (second?.RequestCount == 0 || view.LastPlayedSource?.Height != 480 || !view.IsFullscreen
            || !ReferenceEquals(mp, output.MediaPlayer) || mp.State != LibVLCSharp.Shared.VLCState.Paused)
            throw new Exception($"Switch failed requests={second?.RequestCount} height={view.LastPlayedSource?.Height} fs={view.IsFullscreen} state={mp.State}");
        ((Button)view.FindName("PlayPauseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 300 && (!IsMuted(view, mp, checkNativeMute) || mp.Time < pausedAt + 100 || mp.VoutCount == 0); i++) await Task.Delay(40);
        if (!IsMuted(view, mp, checkNativeMute) || mp.Time < pausedAt + 100 || mp.Time > pausedAt + 3500 || mp.VoutCount == 0)
            throw new Exception($"Resume after switch: mute={mp.Mute}, volume={mp.Volume}, time={mp.Time}, vout={mp.VoutCount}, state={mp.State}");
        Console.WriteLine($"PASS resume after switch pausedAt={pausedAt} mute={mp.Mute} time={mp.Time} vout={mp.VoutCount}");
        ((Button)view.FindName("CloseButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        PlayerNative.GetWindowRect(hwnd, out var after);
        if (PlaybackHost.IsActive(window) || !before.Equals(after) || !rows.IsEnabled || surface.IsVisible)
            throw new Exception($"Back did not restore window: {before.Width}x{before.Height} -> {after.Width}x{after.Height}");
        Console.WriteLine("PASS 720p to 480p switch in fullscreen, back restores card and bounds");
    }

    private static async Task CheckPlayerModesAsync(MainWindow window, PlayerWindow view, VideoView output, bool checkNativeMute = true)
    {
        var native = output.MediaPlayer!;
        var root = (Grid)window.Content;
        var full = (Button)view.FindName("FullscreenButton");
        var icon = (FrameworkElement)view.FindName("FullscreenIcon");
        var hwnd = new WindowInteropHelper(window).Handle;
        void CheckMode(bool fullscreen)
        {
            window.UpdateLayout();
            full.UpdateLayout();
            var center = icon.TranslatePoint(new Point(icon.ActualWidth / 2, icon.ActualHeight / 2), full);
            var style = PlayerNative.GetWindowLongPtr(hwnd, PlayerNative.GWL_STYLE).ToInt64();
            if (PlaybackHost.IsFullscreen(window) != fullscreen || view.IsFullscreen != fullscreen
                || ((style & PlayerNative.WS_OVERLAPPEDWINDOW) == 0) != fullscreen
                || !ReferenceEquals(native, output.MediaPlayer) || !IsMuted(view, native, checkNativeMute)
                || Math.Abs(view.ActualWidth - root.ActualWidth) > 1 || Math.Abs(view.ActualHeight - root.ActualHeight) > 1
                || icon.ActualWidth < 16 || Math.Abs(center.X - full.ActualWidth / 2) > 1 || Math.Abs(center.Y - full.ActualHeight / 2) > 1)
                throw new Exception($"Mode {fullscreen}: player {view.RenderSize}, window {root.RenderSize}, style={style:X}, icon={icon.RenderSize} center={center} button={full.RenderSize}");
            Console.WriteLine($"PASS fullscreen={fullscreen} {view.RenderSize} icon center={center} button={full.RenderSize}");
        }
        void KeyDown(Key key) => window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
            PresentationSource.FromVisual(window)!, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });

        CheckMode(true);
        KeyDown(Key.Escape);
        await Task.Delay(160);
        CheckMode(false);
        KeyDown(Key.F11);
        await Task.Delay(160);
        CheckMode(true);
        full.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(160);
        CheckMode(false);
        full.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(160);
        CheckMode(true);

        var sources = (Button)view.FindName("SourcesButton");
        var popup = (Popup)view.FindName("SourcesPopup");
        var list = (StackPanel)view.FindName("SourceList");
        sources.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Delay(200);
        if (!sources.IsVisible || !popup.IsOpen || list.Children.Count < 2)
            throw new Exception($"Source list not open: {sources.IsVisible} {popup.IsOpen} {list.Children.Count}");
        KeyDown(Key.Escape);
        if (popup.IsOpen || !view.IsFullscreen) throw new Exception("Escape must dismiss source menu first");
        Console.WriteLine("PASS sources, Escape closes popup without leaving fullscreen");
    }

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        if (parent is Button button) yield return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var child in Buttons(VisualTreeHelper.GetChild(parent, i))) yield return child;
    }
}
