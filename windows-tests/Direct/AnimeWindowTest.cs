using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Vesper;

internal static class AnimeWindowTest
{
    internal static async Task RunAsync(MainWindow window, Film film)
    {
        object? Invoke(string method, params object?[] args) =>
            typeof(MainWindow).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args);
        var chips = window.ProviderPanel.Children.OfType<RadioButton>().ToDictionary(c => (string)c.Tag);
        var pending = new Dictionary<string, TaskCompletionSource<IReadOnlyList<StreamOption>>>();
        var tokens = new Dictionary<string, CancellationToken>();
        var failures = new List<string>();
        window.AnimeProbeFailed += failures.Add;
        int requests = 0;
        window.ResolveAnime = (_, episode, provider, ct) =>
        {
            requests++;
            var result = new TaskCompletionSource<IReadOnlyList<StreamOption>>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Add(provider, result);
            tokens[provider] = ct;
            return result.Task;
        };

        static void Check(bool ok, string description)
        {
            if (!ok) throw new Exception(description);
            Console.WriteLine("PASS " + description);
        }

        bool Visible(params string[] expected) =>
            chips.Where(kv => kv.Value.IsVisible).Select(kv => kv.Key).ToHashSet().SetEquals(expected);
        static async Task Until(Func<bool> ready)
        {
            for (int i = 0; i < 150 && !ready(); i++) await Task.Delay(20);
            if (!ready()) throw new TimeoutException("Provider UI did not settle");
        }
        void Episode(int number)
        {
            pending.Clear();
            Invoke("EpisodeChip_Checked", new RadioButton { Tag = number }, new RoutedEventArgs());
        }
        void Reply(string provider, int height) =>
            pending[provider].SetResult([new StreamOption(provider, $"https://example.org/{height}.m3u8", height, provider)]);
        int Height() => window.OnlineOptionsList.Items.OfType<OnlineOptionRow>().SingleOrDefault()?.Option.Height ?? 0;

        bool AllSeriesButtons() => Visible("animego", "aniliberty", "animevost", "tsm", "animedia", "sameband", "anidub")
            && chips.Values.All(c => c.IsEnabled);

        Invoke("OpenDetailForFilm", film, null);
        await Until(() => window.ProviderSection.IsVisible);
        Check(pending.Count == chips.Count && requests == chips.Count && AllSeriesButtons(),
            "all provider buttons are visible and usable before any reply");
        var watch = (Task)Invoke("EnsureOnlineLoadedAsync")!;
        pending["animevost"].SetResult([]);
        pending["animedia"].SetException(new IOException("unavailable"));
        pending["sameband"].SetResult([new StreamOption("bad", " ")]);
        Reply("tsm", 720);
        await watch.WaitAsync(TimeSpan.FromSeconds(4));
        Check(AllSeriesButtons() && chips["tsm"].IsChecked == true && Height() == 720 && !window.OnlineLoadingPanel.IsVisible,
            "first available provider is selected while the rest stay visible");
        chips["animevost"].IsChecked = true;
        await Until(() => window.OnlineEmptyPanel.IsVisible);
        Check(AllSeriesButtons() && Height() == 0 && !window.OnlineErrorPanel.IsVisible,
            "an empty provider clears the previous qualities without hiding buttons");
        chips["animedia"].IsChecked = true;
        await Until(() => window.OnlineErrorPanel.IsVisible);
        Check(AllSeriesButtons() && !window.OnlineEmptyPanel.IsVisible, "failed provider stays selectable");
        Check(failures.Count == 1 && failures[0].StartsWith("anime provider=animedia reason=IOException elapsedMs=")
            && !failures[0].Contains("unavailable"), "provider trace excludes exception details");
        chips["aniliberty"].IsChecked = true;
        Check(window.OnlineLoadingPanel.IsVisible && !window.OnlineErrorPanel.IsVisible,
            "a provider can be selected before its reply");
        var chosen = (Task)Invoke("EnsureOnlineLoadedAsync")!;
        Reply("aniliberty", 1080);
        await chosen.WaitAsync(TimeSpan.FromSeconds(4));
        Check(Height() == 1080 && requests == chips.Count, "switching reuses pending requests");
        chips["tsm"].IsChecked = true;
        Check(Height() == 720 && requests == chips.Count, "switching to a ready provider is immediate");

        var old = pending["anidub"];
        var oldToken = tokens["anidub"];
        Episode(2);
        Check(oldToken.IsCancellationRequested && requests == 2 * chips.Count && AllSeriesButtons() && Height() == 0,
            "episode switch cancels older requests and clears the previous options");
        old.SetResult([new StreamOption("late", "https://example.org/stale.m3u8")]);
        Reply("aniliberty", 1080);
        pending["tsm"].SetResult([]);
        await Until(() => window.OnlineEmptyPanel.IsVisible);
        Check(AllSeriesButtons() && chips["tsm"].IsChecked == true && Height() == 0,
            "manual selection survives an episode change even when empty");
        pending.Clear();
        window.OnlineEmptyRetryButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(pending.Count == chips.Count && AllSeriesButtons(), "retry does not hide any provider");
        foreach (var reply in pending.Values) reply.SetException(new IOException("offline"));
        await Until(() => window.OnlineErrorPanel.IsVisible);
        Check(AllSeriesButtons() && !window.OnlineEmptyPanel.IsVisible, "all buttons remain visible after network errors");

        Episode(3);
        chips["anidub"].IsChecked = true;
        chips["sameband"].IsChecked = true;
        Reply("anidub", 480);
        Reply("tsm", 720);
        Reply("sameband", 1080);
        await Until(() => Height() == 1080);
        Check(chips["sameband"].IsChecked == true && AllSeriesButtons(), "latest click wins over late replies");
        Invoke("CloseDetail");
        await Until(() => window.DetailOverlay.Visibility != Visibility.Visible);
        Check(tokens["animedia"].IsCancellationRequested, "closing the card cancels pending providers");
        pending.Clear();
        Invoke("OpenDetailForFilm", film with { Id = "movie-qa", Series = false, Episodes = 0 }, null);
        await Until(() => window.ProviderSection.IsVisible);
        Check(pending.Keys.ToHashSet().SetEquals(["animego", "aniliberty", "animevost", "anidub"]) &&
            Visible("animego", "aniliberty", "animevost", "anidub"), "movie providers appear immediately");
        chips["anidub"].IsChecked = true;
        Reply("aniliberty", 720);
        await window.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        Check(chips["anidub"].IsChecked == true && Height() == 0 && window.OnlineLoadingPanel.IsVisible,
            "a faster response cannot override a pending manual selection");
        Reply("anidub", 480);
        await Until(() => Height() == 480);
        Check(Visible("animego", "aniliberty", "animevost", "anidub"), "other movie providers remain visible");
    }
}
