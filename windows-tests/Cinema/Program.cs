using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LibVLCSharp.WPF;
using Microsoft.Web.WebView2.Core;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Vesper.CinemaQA;

internal static class Program
{
    private static readonly object LogGate = new();
    private static StreamWriter? _log;
    private static int _passes;
    private static int _failures;
    private static string _artifactsDir = string.Empty;
    private static Window _owner = null!;
    private static Grid _ownerRoot = null!;
    private static bool _optionsLiveOnly;
    private static bool _optionsOfflineOnly;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "options-live")
            _optionsLiveOnly = true;
        else if (args.Length > 0 && args[0] == "options-offline")
            _optionsOfflineOnly = true;
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

        string baseDir = AppContext.BaseDirectory;
        string repoRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "..", "..", ".."));
        _artifactsDir = Path.Combine(repoRoot, "windows-tests", "Cinema", "artifacts");
        Directory.CreateDirectory(_artifactsDir);
        _log = new StreamWriter(
            new FileStream(Path.Combine(_artifactsDir, "cinemaqa.log"), FileMode.Create, FileAccess.Write, FileShare.Read),
            new UTF8Encoding(false)) { AutoFlush = true };

        string isolatedRoot = Path.Combine(Path.GetTempPath(), "VesperCinemaQA-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(isolatedRoot);
        Environment.SetEnvironmentVariable("VESPER_DATA_DIR", isolatedRoot);
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", Path.Combine(isolatedRoot, "catalog"));
        Trace.Listeners.Clear();
        Trace.Listeners.Add(new QuietTraceListener());
        Log("=== Vesper CinemaPlayback QA ===");
        Log("repo_root=" + repoRoot);
        Log("isolated_root=" + isolatedRoot);
        Log("artifacts=" + _artifactsDir);

        HashSet<int> enginesBefore = SnapshotEnginePids();
        HashSet<string> torrentDirsBefore = SnapshotTorrentDirs();
        Log("engine_pids_before=" + string.Join(",", enginesBefore.OrderBy(x => x)));

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

        _ownerRoot = new Grid { Background = Brushes.Black };
        _owner = new Window
        {
            Title = "Owner QA",
            Width = 1280,
            Height = 800,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowStyle = WindowStyle.None,
            Content = _ownerRoot,
            Background = Brushes.Black,
        };
        _owner.Show();
        _owner.UpdateLayout();

        CinemaPlayback.StartMuted = true;
        CinemaPlayback.ReadyTimeout = TimeSpan.FromSeconds(30);
        CinemaPlayback.SeekAccumulationDelay = TimeSpan.FromMilliseconds(350);

        string? fatal = null;
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(new Func<Task>(async () =>
        {
            try
            {
                if (args.Length == 1 && args[0] == "--episode-playback")
                    await RunPublicEpisodesAsync();
                else
                    await RunAllAsync();
            }
            catch (Exception ex)
            {
                fatal = ex.ToString();
                Log("FATAL " + fatal);
                Fail("no-unhandled-exception", ex.Message);
            }
            finally
            {
                TryStopOwnerPlayback();
                frame.Continue = false;
            }
        }));
        Dispatcher.PushFrame(frame);

        try { _owner.Close(); } catch { }
        try { app.Shutdown(0); } catch { }

        EngineWorker.StopIdleSessionsForTests();
        var enginesAfter = SnapshotEnginePids();
        var newEngines = enginesAfter.Where(id => !enginesBefore.Contains(id)).OrderBy(x => x).ToList();
        var newTorrentDirs = SnapshotTorrentDirs().Except(torrentDirsBefore, StringComparer.OrdinalIgnoreCase).ToList();
        var ownedEngines = OwnedEnginePids();
        Check(ownedEngines.Count == 0 && newTorrentDirs.Count == 0, "no-p2p-engine-or-torrent-session",
            $"owned_engine_pids=[{string.Join(",", ownedEngines)}] external_new_engine_pids=[{string.Join(",", newEngines)}] new_torrent_dirs=[{string.Join(",", newTorrentDirs)}]");
        Check(fatal is null, "dispatcher-clean", fatal ?? "no unhandled exceptions");
        Log($"SUMMARY result={(_failures == 0 ? "PASS" : "FAIL")} checks_passed={_passes} checks_failed={_failures}");
        try { _log.Flush(); _log.Dispose(); } catch { }
        try { Directory.Delete(isolatedRoot, true); } catch { }
        int exitCode = _failures == 0 ? 0 : 1;
        Environment.Exit(exitCode);
        return exitCode;
    }

    private static async Task CheckFrameAsync(CinemaPlayerView view, string slug, bool tryPlay)
    {
        var frames = ReadField<List<CoreWebView2Frame>>(view, "_frames").ToArray();
        var origin = ReadField<string>(view, "_iframeOrigin");
        var expected = ReadField<CinemaPlayback.CinemaPreparation>(view, "_preparation");
        Log($"FRAME {slug} count={frames.Length} expectedMs={expected?.DurationMs}");
        foreach (var frame in frames)
        {
            const string probe = """
                (()=>{
                   const sel = s => document.querySelector(s);
                   const text = (document.body?.innerText || '').slice(0,500);
                   const trusted = location.origin===__ORIGIN__;
                   const v = sel('video');
                   const onScreen = n => n && n.getClientRects().length && getComputedStyle(n).visibility!=='hidden' && getComputedStyle(n).display!=='none';
                   const controls = ['.vjs-first-screen-restart-button','.vjs-first-screen-continue-button','.custom-big-play-button','.vjs-big-play-button','.vjs-play-control'];
                   const visible = controls.filter(x=>onScreen(sel(x)));
                   const play = visible.length ? sel(visible[0]) : null;
                   const message = trusted && /^[а-яА-ЯёЁa-zA-Z ,.!?()«»…–—-]{3,100}$/.test(text.trim().replace(/\s+/g,' ')) ? text.trim().replace(/\s+/g,' ') : '';
                   const captions = text.replace(/[^а-яА-ЯёЁ ]+/g,' ').replace(/\s+/g,' ').slice(0,90);
                   const denied = /доступ ограничен|недоступн|заблокирован|access denied|blocked|forbidden|captcha|требовани[юя] правообладателя/i.test(text);
                   const data = {
                     expectedOrigin:trusted, complete:document.readyState==='complete',
                     about:location.protocol==='about:', visible:!document.hidden, denied,
                     tlsError:location.protocol==='chrome-error:', bodyChars:text.length, message, captions: trusted ? captions : '', visibleButtons:visible,
                     hasAuthPrompt:/войдите|авторизуйтесь|регистрац/i.test(text),
                     frameHasPlayer:!!sel('.vjs-first-screen'),
                     count:document.querySelectorAll('video').length,child:!!sel('iframe'),
                     videojs:!!sel('.video-js'), ad:!!sel('.vjs-ad-playing,.vast-ad-playing'),
                     errorUi:!!sel('.vjs-error'), button:!!play,
                     hasTrack:!!sel('.vjs-quality-button'),
                     source:!!(v?.src||v?.currentSrc||v?.querySelector('source[src]')),
                     ready:v?.readyState, paused:v?.paused, width:v?.videoWidth, seconds:v?.currentTime,
                     duration:v?.duration, error:v?.error?.code, network:v?.networkState,
                     pick:/выберите|перевод|озвучк/i.test(text)
                   };
                   if (__TRY_PLAY__ && trusted && !denied && !data.hasAuthPrompt && !data.ad && !data.errorUi &&
                       v?.paused && !v.mediaKeys && !v.error && play && !play.disabled &&
                       !v.closest('.vjs-ad-playing,.vast-ad-playing')) {
                       play.click();
                       data.clicked=true;
                   }
                   return data;
                })()
                """;
            try
            {
                var js = probe.Replace("__ORIGIN__",JsonSerializer.Serialize(origin))
                    .Replace("__TRY_PLAY__",tryPlay ? "true" : "false");
                string raw = await frame.ExecuteScriptAsync(js).WaitAsync(TimeSpan.FromSeconds(2));
                Log($"FRAME {slug} {raw}");
            }
            catch (Exception e) { Log($"FRAME {slug} {e.GetType().Name}"); }
        }
    }


    private static async Task RunPublicEpisodesAsync()
    {
        CinemaPlayback.StartMuted = true;
        CinemaPlayback.ForceBrowserSession = true;
        CinemaPlayback.ReadyTimeout = TimeSpan.FromSeconds(25);
        string[] slugs = { "gangsterlend", "12-stulev-1976" };
        foreach(var slug in slugs)
        {
            var film = new Film("zona/tvseries/"+slug,slug,"",2020,true,false,"","","",0);
            var watch=Stopwatch.StartNew();
            using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            Log($"BEGIN {slug} S01E01");
            var t=CinemaPlayback.PlayAsync(_owner,film,1,1,0,(p,d)=>Log($"PROGRESS {slug} position={p} duration={d}"),cts.Token);
            long p0=-1, frames0=-1; bool ok=false; int rounds = 0;
            try {
                while (!cts.IsCancellationRequested && !t.IsCompleted) {
                    await Task.Delay(1000);
                    var v=CinemaPlayback.ActiveView;
                    if(v==null || t.IsCompleted) break;
                    if (v.SelectionVerified && !v.BrowserMode && v.BrowserMuted) {
                        rounds++;
                        if (rounds is 2 or 6 or 11 or 17)
                            await CheckFrameAsync(v, slug, rounds == 6);
                    }
                    long frames=-1;
                    if(v.BrowserMode && v.VideoReady && v.VideoFrame is not null) {
                        var raw=await v.VideoFrame.ExecuteScriptAsync("(()=>{const v=[...document.querySelectorAll('video')].find(v=>v.style.position==='fixed'&&v.style.zIndex==='2'&&!v.error);if(!v)return -1;const q=v.getVideoPlaybackQuality();return q.totalVideoFrames-q.droppedVideoFrames;})()").WaitAsync(TimeSpan.FromSeconds(4));
                        if (!long.TryParse(raw,out frames)) frames=-1;
                    }
                    Log($"SAMPLE {slug} ms={watch.ElapsedMilliseconds} selection={v.SelectionVerified} browser={v.BrowserMode} ready={v.VideoReady} muted={v.BrowserMuted} playing={v.IsPlaying} video={v.VideoWidth}x{v.VideoHeight} position={v.PositionMs} frames={frames}");
                    if(v.BrowserMode && !v.BrowserMuted) throw new InvalidOperationException("mute");
                    if(v.SelectionVerified && v.IsPlaying && v.BrowserMuted && frames>=0) {
                        if(p0<0){p0=v.PositionMs;frames0=frames;}
                        if(v.PositionMs>=p0+2500 && frames>frames0+1){ok=true;break;}
                    }
                    if(v.BrowserMode && watch.Elapsed.TotalSeconds>60) break;
                }
                if(t.IsCompleted) await t;
                Check(ok,slug,$"elapsed={watch.ElapsedMilliseconds} first_position={p0} first_frames={frames0}");
            } catch(Exception e) {
                string reason=e.Message;
                if(!System.Text.RegularExpressions.Regex.IsMatch(reason,@"^[\p{IsCyrillic} .,!?«»0-9–-]{1,190}$")) reason="other";
                Fail(slug,$"{e.GetType().Name} {reason} elapsed={watch.ElapsedMilliseconds}");
            } finally {
                cts.Cancel();
                try{await t.WaitAsync(TimeSpan.FromSeconds(5));}catch{}
                TryStopOwnerPlayback();
                await Task.Delay(200);
            }
        }
    }

    private static async Task RunAllAsync()
    {
        var movie = new Film("zona/movies/godzilla-minus-nol", "Годзилла: Минус ноль", "Godzilla Minus Zero", 2026, false, false, "", "", "", 0);
        var series = new Film("zona/tvseries/gangsterlend", "Гангстерленд", "MobLand", 2026, true, false, "", "", "", 0);
        if (_optionsLiveOnly)
        {
            await RunLiveOptionsDiscoveryAsync(movie);
            return;
        }
        if (_optionsOfflineOnly)
        {
            await RunOptionsOfflineSuiteAsync(movie, series);
            Check(Application.Current.Windows.OfType<Window>().Count() == 1, "single-main-window-only",
                "windows=" + Application.Current.Windows.OfType<Window>().Count());
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0, "host-clean-after-all",
                $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
            Check(CinemaPlayback.ActiveView is null, "no-active-view-after-all", "active_view=null");
            return;
        }

        Log("--- validation and 451 ---");
        await RunValidationAsync(series, movie);
        await Run451AndPrepareAsync(movie);
        Check(CinemaPlayback.PrepareCacheHits >= 1, "prepare-cache-hit-available",
            "cache_hits=" + CinemaPlayback.PrepareCacheHits);

        Log("--- options resolution validation and deterministic behavior ---");
        await RunOptionsDeterministicAsync(series, movie);
        await RunOptionsCancelCleanupAsync(movie);

        Log("--- loading exit and host stop during preparation ---");
        await RunLoadingExitScenarioAsync(movie);
        await RunLoadingStopScenarioAsync(movie);

        Log("--- native movie playback (resume from 120000 ms) ---");
        await RunNativeMovieAsync(movie);
        Log("--- native series season 2 episode 2 ---");
        await RunNativeSeriesAsync(series);

        Log("--- browser-session fallback (controls, seek, fullscreen, esc) ---");
        await RunBrowserMainAsync(movie);
        await RunBrowserCloseButtonAsync(movie);
        await RunBrowserRuntimeErrorAsync(series);

        Log("--- live options discovery ---");
        await RunLiveOptionsDiscoveryAsync(movie);

        Check(Application.Current.Windows.OfType<Window>().Count() == 1, "single-main-window-only",
            "windows=" + Application.Current.Windows.OfType<Window>().Count());
        Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0, "host-clean-after-all",
            $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
        Check(CinemaPlayback.ActiveView is null, "no-active-view-after-all", "active_view=null");
    }

    private static async Task RunValidationAsync(Film series, Film movie)
    {
        try
        {
            await CinemaPlayback.PlayAsync(_owner, series, 0, 0, 0, (_, _) => { }, CancellationToken.None);
            Fail("invalid-season-error", "expected error for series without season/episode");
        }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("сезон", StringComparison.OrdinalIgnoreCase), "invalid-season-error",
                "message='" + ex.Message + "'");
        }

        var anime = new Film("anime-lib-10283", "Аниме QA", "", 2026, true, true, "", "", "", 0);
        try
        {
            await CinemaPlayback.PlayAsync(_owner, anime, 1, 1, 0, (_, _) => { }, CancellationToken.None);
            Fail("anime-rejected", "expected error for anime film");
        }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("только для фильмов", StringComparison.OrdinalIgnoreCase), "anime-rejected",
                "message='" + ex.Message + "'");
        }

        var missing = new Film("num-movie-qa-missing-000", "Несуществующий фильм QA 000", "", 2026, false, false, "", "", "", 0);
        try
        {
            await CinemaPlayback.PlayAsync(_owner, missing, 0, 0, 0, (_, _) => { }, CancellationToken.None);
            Fail("strict-search-miss-error", "expected lookup error for unknown non-zona id");
        }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("подтвердить страницу", StringComparison.OrdinalIgnoreCase), "strict-search-miss-error",
                "message='" + ex.Message + "'");
        }
        Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0, "validation-leaves-no-view",
            $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");

        var movieProbe = new Film("zona/movies/qa-legal-451", "QA 451", "", 2026, false, false, "", "", "", 0);
        CinemaPlayback.ResetPrepareCacheForTests();
        int before = CinemaPlayback.PageFetchCount;
        CinemaPlayback.PageFetchOverride = (_, _) =>
            Task.FromResult(new CinemaPlayback.CinemaPageResponse(451, string.Empty));
        try
        {
            Exception? playError = null;
            try
            {
                await CinemaPlayback.PlayAsync(_owner, movieProbe, 0, 0, 0, (_, _) => { }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                playError = ex;
            }
            Check(playError is InvalidOperationException &&
                  playError.Message.Contains("недоступен", StringComparison.OrdinalIgnoreCase),
                "451-play-gives-clear-legal-error", playError is null ? "no error" : playError.GetType().Name + ": " + playError.Message);

            await CinemaPlayback.PrepareAsync(movieProbe, 0, 0, CancellationToken.None);
            await CinemaPlayback.PrepareAsync(movieProbe, 0, 0, CancellationToken.None);
            Check(CinemaPlayback.PageFetchCount - before == 3, "451-and-failures-not-cached",
                $"page_fetches={CinemaPlayback.PageFetchCount - before} expected=3 (play, prepare, prepare)");
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "451-leaves-no-view", $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
        }
        finally
        {
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.ResetPrepareCacheForTests();
        }
    }

    private static async Task Run451AndPrepareAsync(Film movie)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        bool mediaProbeCalled = false;
        CinemaPlayback.MediaProbeOverride = (_, _) =>
        {
            mediaProbeCalled = true;
            return Task.FromResult(CinemaPlayback.CinemaMediaStatus.Ok);
        };
        try
        {
            var watch = Stopwatch.StartNew();
            await CinemaPlayback.PrepareAsync(movie, 0, 0, CancellationToken.None);
            watch.Stop();
            int afterFirst = CinemaPlayback.PageFetchCount;
            Check(afterFirst == 1, "prepare-fetches-page-once", $"page_fetches={afterFirst} prepare_ms={watch.ElapsedMilliseconds}");
            Check(CinemaPlayback.ActiveView is null && !PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0,
                "prepare-launches-no-view-or-player",
                $"active_view={CinemaPlayback.ActiveView is not null} host_active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
            Check(!mediaProbeCalled, "prepare-does-not-probe-or-load-video", "media_probe_called=" + mediaProbeCalled);
            Check(Application.Current.Windows.OfType<Window>().Count() == 1, "prepare-creates-no-window",
                "windows=" + Application.Current.Windows.OfType<Window>().Count());

            await CinemaPlayback.PrepareAsync(movie, 0, 0, CancellationToken.None);
            Check(CinemaPlayback.PageFetchCount == afterFirst && CinemaPlayback.PrepareCacheHits == 1,
                "prepare-second-call-uses-ram-cache",
                $"page_fetches={CinemaPlayback.PageFetchCount} cache_hits={CinemaPlayback.PrepareCacheHits}");
        }
        finally
        {
            CinemaPlayback.MediaProbeOverride = null;
            CinemaPlayback.PageFetchOverride = null;
        }
    }

    private static void LogPlaybackTaskEnd(string label, Task task)
    {
        if (!task.IsCompleted) return;
        Exception? error = task.Exception?.GetBaseException();
        Log($"PLAY_TASK_END {label} status={task.Status} error={(error is null ? "none" : error.GetType().Name + ": " + error.Message)}");
    }

    private static async Task WaitForLoadingViewAsync(string label, int timeoutMs = 8000)
    {
        bool seen = await WaitUntilAsync(
            () => CinemaPlayback.ActiveView is { LoadingVisible: true, IsLoaded: true } view &&
                  ReferenceEquals(FindDescendant<CinemaPlayerView>(_ownerRoot), view),
            timeoutMs, label + "-loading-visible");
        Check(seen, label + "-loading-view-attached", "loading_view=" + (CinemaPlayback.ActiveView is not null));
    }

    private static async Task RunLoadingExitScenarioAsync(Film movie)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        CinemaPlayback.PageFetchOverride = async (_, ct) =>
        {
            await Task.Delay(2500, ct).ConfigureAwait(false);
            return new CinemaPlayback.CinemaPageResponse(200, string.Empty);
        };
        using var cts = new CancellationTokenSource();
        Task playTask = CinemaPlayback.PlayAsync(_owner, movie, 0, 0, 0, (_, _) => { }, cts.Token);
        try
        {
            await WaitForLoadingViewAsync("loading-exit");
            CinemaPlayerView? view = CinemaPlayback.ActiveView;
            bool loadingShot = CaptureWpf(_ownerRoot, Path.Combine(_artifactsDir, "loading.png"));
            Check(loadingShot && File.Exists(Path.Combine(_artifactsDir, "loading.png")) &&
                  new FileInfo(Path.Combine(_artifactsDir, "loading.png")).Length > 3000,
                "loading-dark-vesper-screenshot", "path='loading.png' bytes=" +
                (File.Exists(Path.Combine(_artifactsDir, "loading.png")) ? new FileInfo(Path.Combine(_artifactsDir, "loading.png")).Length : 0));
            Check(!PlaybackHost.IsFullscreen(_owner), "loading-starts-embedded", "fullscreen=" + PlaybackHost.IsFullscreen(_owner));
            Check(view is not null && FindButtons(view).Any(b => string.Equals(b.Content?.ToString(), "Выход", StringComparison.Ordinal)),
                "loading-has-exit-button", "exit_button=" + (view is not null && FindButtons(view).Any(b => string.Equals(b.Content?.ToString(), "Выход", StringComparison.Ordinal))));
            bool handled = RaiseKey(_owner, Key.Escape);
            await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            Check(handled, "loading-escape-handled", "handled=" + handled);
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "loading-exit-returns-cleanly", $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
            Check(FindDescendant<PlayerWindow>(_ownerRoot) is null, "loading-exit-does-not-launch-native", "player_window=null");
        }
        finally
        {
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.ResetPrepareCacheForTests();
            cts.Cancel();
        }
    }

    private static async Task RunLoadingStopScenarioAsync(Film movie)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        CinemaPlayback.PageFetchOverride = async (_, ct) =>
        {
            await Task.Delay(300, ct).ConfigureAwait(false);
            return new CinemaPlayback.CinemaPageResponse(200, string.Empty);
        };
        bool playerAppeared = false;
        using var cts = new CancellationTokenSource();
        Task playTask = CinemaPlayback.PlayAsync(_owner, movie, 0, 0, 0, (_, _) => { }, cts.Token);
        try
        {
            await WaitForLoadingViewAsync("loading-stop", 4000);
            Check(FindDescendant<PlayerWindow>(_ownerRoot) is null, "loading-stop-no-native-yet", "player_window=null");
            PlaybackHost.Stop(_owner);
            await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            for (int i = 0; i < 40; i++)
            {
                if (FindDescendant<PlayerWindow>(_ownerRoot) is not null) playerAppeared = true;
                await Task.Delay(100);
            }
            Check(!playerAppeared, "host-stop-during-preparation-never-launches-native", "player_appeared=" + playerAppeared);
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "host-stop-during-preparation-cleans-view", $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
        }
        finally
        {
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.ResetPrepareCacheForTests();
            cts.Cancel();
        }
    }

    private static async Task RunNativeMovieAsync(Film movie)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        await CinemaPlayback.PrepareAsync(movie, 0, 0, CancellationToken.None);
        int pageFetchesBefore = CinemaPlayback.PageFetchCount;
        int cacheHitsBefore = CinemaPlayback.PrepareCacheHits;
        var progress = new ProgressLog();
        using var cts = new CancellationTokenSource();
        const long startMs = 120_000;
        Task playTask = CinemaPlayback.PlayAsync(_owner, movie, 0, 0, startMs, progress.Add, cts.Token);
        try
        {
            bool gotPlayer = await WaitUntilAsync(() => playTask.IsCompleted || FindDescendant<PlayerWindow>(_ownerRoot) is { IsLoaded: true }, 40_000,
                "movie-native-player-attached");
            if (playTask.IsCompleted) LogPlaybackTaskEnd("movie-native", playTask);
            PlayerWindow? player = FindDescendant<PlayerWindow>(_ownerRoot);
            Check(gotPlayer && player is not null, "movie-native-path-selected",
                "player_window=" + (player is not null) + " page_fetches=" + CinemaPlayback.PageFetchCount);
            if (player is null) return;
            Check(CinemaPlayback.PageFetchCount == pageFetchesBefore && CinemaPlayback.PrepareCacheHits > cacheHitsBefore,
                "play-reuses-prepared-page-without-extra-fetch",
                $"page_fetches_before={pageFetchesBefore} after={CinemaPlayback.PageFetchCount} cache_hits={CinemaPlayback.PrepareCacheHits}");
            string movieTitle = ReadField<string>(player, "_title") ?? string.Empty;
            Check(movieTitle.Contains("Годзилла", StringComparison.Ordinal) && !movieTitle.Contains("zona", StringComparison.OrdinalIgnoreCase),
                "movie-native-title", "title='" + movieTitle + "'");
            Check(!PlaybackHost.IsFullscreen(_owner) && !player.IsFullscreen && PlaybackHost.IsActive(_owner),
                "movie-native-starts-embedded", $"host_fs={PlaybackHost.IsFullscreen(_owner)} player_fs={player.IsFullscreen}");

            bool ready = await WaitUntilAsync(
                () => ReadField<bool>(player, "_isPlaying") && ReadField<long>(player, "_durationMs") > 0 &&
                      ReadField<long>(player, "_positionMs") > startMs + 300 && progress.Count > 0,
                30_000, "movie-native-playing");
            Check(ready, "movie-native-starts-playing", $"playing={ReadField<bool>(player, "_isPlaying")} pos={ReadField<long>(player, "_positionMs")} progress={progress.Summary()}");
            if (!ready) return;
            await Task.Delay(600);

            VideoView? videoView = player.FindName("PlayerView") as VideoView;
            VlcMediaPlayer? media = videoView?.MediaPlayer;
            Check(media is not null && media.Mute, "movie-native-app-audio-muted", "vlc_mute=" + (media?.Mute.ToString() ?? "null"));
            Check(progress.UiThreadOnly, "movie-native-progress-on-ui-thread", "ui_only=" + progress.UiThreadOnly);

            long firstPos;
            long duration;
            lock (progress.Gate)
            {
                firstPos = progress.Entries.Count > 0 ? progress.Entries[0].Position : 0;
                duration = progress.Entries.Count > 0 ? progress.Entries[0].Duration : 0;
            }
            long minReported;
            lock (progress.Gate) minReported = progress.Entries.Count == 0 ? 0 : progress.Entries.Min(p => p.Position);
            bool resumed = Math.Abs(firstPos - startMs) <= 3500 && minReported >= startMs - 3000 && minReported <= startMs + 7000;
            Check(resumed, "movie-native-exact-resume",
                $"requested_start_ms={startMs} first_progress_ms={firstPos} min_progress_ms={minReported}");
            Check(duration > 7_000_000 && duration < 8_500_000, "movie-native-duration", "duration_ms=" + duration);

            string movieSnapshot = Path.Combine(_artifactsDir, "movie-native.png");
            bool shot = await TakeNativeSnapshotAsync(videoView!, movieSnapshot, 8000);
            Check(shot && File.Exists(movieSnapshot) && new FileInfo(movieSnapshot).Length > 5000,
                "movie-native-frame-snapshot", "path='movie-native.png' bytes=" + (File.Exists(movieSnapshot) ? new FileInfo(movieSnapshot).Length : 0));

            long p1 = ReadField<long>(player, "_positionMs");
            RaiseKey(_owner, Key.Space);
            bool paused = await WaitUntilAsync(() => ReadField<bool>(player, "_wantPaused"), 2000, "movie-native-paused-flag");
            await Task.Delay(500);
            long pa = ReadField<long>(player, "_positionMs");
            await Task.Delay(700);
            long pb = ReadField<long>(player, "_positionMs");
            bool frozen = Math.Abs(pb - pa) <= 900;
            Check(paused && frozen, "movie-native-space-pause", $"paused={paused} pos_a={pa} pos_b={pb} p1={p1}");
            RaiseKey(_owner, Key.Space);
            bool resumedPlay = await WaitUntilAsync(
                () => !ReadField<bool>(player, "_wantPaused") && ReadField<long>(player, "_positionMs") > pb + 400,
                4000, "movie-native-resumed");
            Check(resumedPlay, "movie-native-space-resume",
                $"paused={ReadField<bool>(player, "_wantPaused")} pos={ReadField<long>(player, "_positionMs")} from={pb}");

            long seekBase = ReadField<long>(player, "_positionMs");
            RaiseKey(_owner, Key.Right);
            RaiseKey(_owner, Key.Right);
            RaiseKey(_owner, Key.Right);
            bool rightSeek = await WaitUntilAsync(() =>
            {
                long d = ReadField<long>(player, "_positionMs") - seekBase;
                return d >= 24_000 && d <= 36_000;
            }, 5000, "movie-native-seek-right");
            long afterRight = ReadField<long>(player, "_positionMs");
            Check(rightSeek, "movie-native-arrows-right-accumulate-30s", $"base={seekBase} pos={afterRight} delta={afterRight - seekBase}");
            RaiseKey(_owner, Key.Left);
            RaiseKey(_owner, Key.Left);
            bool leftSeek = await WaitUntilAsync(() =>
            {
                long d = ReadField<long>(player, "_positionMs") - seekBase;
                return d >= 4_000 && d <= 18_000;
            }, 5000, "movie-native-seek-left");
            long afterLeft = ReadField<long>(player, "_positionMs");
            Check(leftSeek, "movie-native-arrows-left-net-10s", $"base={seekBase} pos={afterLeft} delta={afterLeft - seekBase}");

            RaiseKey(_owner, Key.F);
            bool fullscreenOn = await WaitUntilAsync(() => PlaybackHost.IsFullscreen(_owner) && player.IsFullscreen, 2500, "movie-native-fullscreen-on");
            Check(fullscreenOn, "movie-native-f-fullscreen-on", $"host_fs={PlaybackHost.IsFullscreen(_owner)} player_fs={player.IsFullscreen}");
            RaiseKey(_owner, Key.Escape);
            bool fullscreenOff = await WaitUntilAsync(() => !PlaybackHost.IsFullscreen(_owner) && !player.IsFullscreen, 2500, "movie-native-fullscreen-off");
            Check(fullscreenOff && !playTask.IsCompleted, "movie-native-esc-first-exits-fullscreen",
                $"host_fs={PlaybackHost.IsFullscreen(_owner)} player_fs={player.IsFullscreen} active={PlaybackHost.IsActive(_owner)}");
            await Task.Delay(300);
            RaiseKey(_owner, Key.Escape);
            await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "movie-native-esc-embedded-closes", $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
            Check(progress.Count >= 1, "movie-native-progress-observed", progress.Summary());
            Log("SCENARIO_RESULT movie-native " + progress.Summary());
        }
        finally
        {
            if (!playTask.IsCompleted) cts.Cancel();
            try { await playTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private static async Task RunNativeSeriesAsync(Film series)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        await CinemaPlayback.PrepareAsync(series, 2, 2, CancellationToken.None);
        CinemaPlayback.CinemaPreparation prepared = await CinemaPlayback.PrepareCoreAsync(series, 2, 2, CancellationToken.None);
        Check(prepared.Path == "/tvseries/gangsterlend/season-2/episode-2" &&
              prepared.Season == 2 && prepared.Episode == 2 &&
              !string.IsNullOrWhiteSpace(prepared.EpisodeTitle),
            "series-prepare-page-and-episode-metadata",
            $"page_path='{prepared.Path}' season={prepared.Season} episode={prepared.Episode} episode_title='{prepared.EpisodeTitle}'");
        int pageFetchesBefore = CinemaPlayback.PageFetchCount;
        var progress = new ProgressLog();
        using var cts = new CancellationTokenSource();
        Task playTask = CinemaPlayback.PlayAsync(_owner, series, 2, 2, 0, progress.Add, cts.Token);
        try
        {
            bool gotPlayer = await WaitUntilAsync(() => playTask.IsCompleted || FindDescendant<PlayerWindow>(_ownerRoot) is { IsLoaded: true }, 40_000,
                "series-native-player-attached");
            if (playTask.IsCompleted) LogPlaybackTaskEnd("series-native", playTask);
            PlayerWindow? player = FindDescendant<PlayerWindow>(_ownerRoot);
            Check(gotPlayer && player is not null, "series-native-path-selected", "player_window=" + (player is not null));
            if (player is null) return;
            Check(CinemaPlayback.PageFetchCount == pageFetchesBefore, "series-play-reuses-prepared-page",
                $"page_fetches_before={pageFetchesBefore} after={CinemaPlayback.PageFetchCount}");
            string seriesTitle = ReadField<string>(player, "_title") ?? string.Empty;
            Check(seriesTitle.Contains("Гангстерленд", StringComparison.Ordinal) &&
                  seriesTitle.Contains("сезон 2", StringComparison.Ordinal) &&
                  seriesTitle.Contains("серия 2", StringComparison.Ordinal),
                "series-native-title-s2e2", "title='" + seriesTitle + "'");
            bool ready = await WaitUntilAsync(
                () => ReadField<bool>(player, "_isPlaying") && ReadField<long>(player, "_durationMs") > 0 &&
                      ReadField<long>(player, "_positionMs") > 300 && progress.Count > 0,
                30_000, "series-native-playing");
            Check(ready, "series-native-starts-playing",
                $"playing={ReadField<bool>(player, "_isPlaying")} pos={ReadField<long>(player, "_positionMs")} progress={progress.Summary()}");
            if (!ready) return;
            await Task.Delay(800);
            long duration = ReadField<long>(player, "_durationMs");
            bool durationMatches = duration > 2_600_000 && duration < 2_850_000;
            Check(durationMatches, "series-native-s2e2-duration", "duration_ms=" + duration);
            VideoView? videoView = player.FindName("PlayerView") as VideoView;
            VlcMediaPlayer? media = videoView?.MediaPlayer;
            Check(media is not null && media.Mute, "series-native-app-audio-muted", "vlc_mute=" + (media?.Mute.ToString() ?? "null"));
            string seriesSnapshot = Path.Combine(_artifactsDir, "series-s2e2-native.png");
            bool shot = await TakeNativeSnapshotAsync(videoView!, seriesSnapshot, 8000);
            Check(shot && File.Exists(seriesSnapshot) && new FileInfo(seriesSnapshot).Length > 5000,
                "series-native-frame-snapshot", "path='series-s2e2-native.png' bytes=" + (File.Exists(seriesSnapshot) ? new FileInfo(seriesSnapshot).Length : 0));

            long basePos = ReadField<long>(player, "_positionMs");
            RaiseKey(_owner, Key.Right);
            bool seeked = await WaitUntilAsync(() =>
            {
                long d = ReadField<long>(player, "_positionMs") - basePos;
                return d >= 6_000 && d <= 14_000;
            }, 5000, "series-native-seek-right");
            Check(seeked, "series-native-seek-right-10s", $"base={basePos} pos={ReadField<long>(player, "_positionMs")}");
            RaiseKey(_owner, Key.Escape);
            await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0, "series-native-esc-embedded-closes",
                $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
            Log("SCENARIO_RESULT series-native " + progress.Summary());
        }
        finally
        {
            if (!playTask.IsCompleted) cts.Cancel();
            try { await playTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private static async Task<(CinemaPlayerView? View, Task PlayTask)> WaitForBrowserReadyAsync(
        string label, Film film, int season, int episode, long startMs, ProgressLog progress, CancellationToken ct)
    {
        Task task = CinemaPlayback.PlayAsync(_owner, film, season, episode, startMs, progress.Add, ct);
        bool ready = await WaitUntilAsync(() =>
        {
            if (task.IsCompleted)
            {
                LogPlaybackTaskEnd(label, task);
                return true;
            }
            CinemaPlayerView? v = CinemaPlayback.ActiveView;
            return v is { BrowserMode: true, LoadingVisible: false, VideoReady: true } && progress.Count > 0;
        }, 45_000, label + "-browser-ready");
        if (task.IsCompleted) ready = false;
        CinemaPlayerView? view = CinemaPlayback.ActiveView;
        Check(ready && view is not null, label + "-browser-ready",
            $"ready={ready} browser={view?.BrowserMode} loading={view?.LoadingVisible} video={view?.VideoWidth}x{view?.VideoHeight} pos={view?.PositionMs} progress={progress.Summary()}");
        return (ready ? view : null, task);
    }

    private static async Task RunBrowserMainAsync(Film movie)
    {
        CinemaPlayback.ForceBrowserSession = true;
        var progress = new ProgressLog();
        using var cts = new CancellationTokenSource();
        try
        {
            (CinemaPlayerView? view, Task playTask) = await WaitForBrowserReadyAsync("browser-main", movie, 0, 0, 120_000, progress, cts.Token);
            if (view is null) { cts.Cancel(); return; }
            Check(view.BrowserMuted, "browser-main-app-muted", "core_muted=" + view.BrowserMuted);
            Check(!PlaybackHost.IsFullscreen(_owner), "browser-main-starts-embedded", "fullscreen=" + PlaybackHost.IsFullscreen(_owner));
            Check(!view.LoadingVisible && ReferenceEquals(FindDescendant<CinemaPlayerView>(_ownerRoot), view),
                "browser-video-is-embedded-in-main-window", "loading=" + view.LoadingVisible);

            long firstPos;
            lock (progress.Gate) firstPos = progress.Entries.Count > 0 ? progress.Entries[0].Position : 0;
            bool resumed = Math.Abs(firstPos - 120_000) <= 3500 || Math.Abs(view.PositionMs - 120_000) <= 9000;
            Check(resumed, "browser-main-resume-near-120000", $"first_progress_ms={firstPos} position_ms={view.PositionMs}");

            string hiddenInfo = await EvalFrameAsync(view,
                "(function(){var out={close:!!(window.__vesper&&window.__vesper.closeVisible&&window.__vesper.closeVisible()),controls:!!window.__vesper,videoControls:null,siteControls:null,siteBodyHidden:null};" +
                "var v=document.querySelector('video');out.videoControls=v?v.controls:null;" +
                "var bar=document.querySelector('.vjs-control-bar,.vjs-control');out.siteControls=bar?getComputedStyle(bar).visibility:null;" +
                "out.siteBodyHidden=getComputedStyle(document.body).visibility;out.bodyChildren=getComputedStyle(document.querySelector('body > *')||document.body).visibility;" +
                "out.ownUi=!!document.getElementById('vesper-ui');out.closeRect=(function(){var b=document.getElementById('vesper-close');if(!b)return null;var r=b.getBoundingClientRect();return r.width+'x'+r.height;})();return JSON.stringify(out);})()");
            using (JsonDocument? info = ParseJson(hiddenInfo))
            {
                bool hiddenOk = info is not null &&
                                info.RootElement.TryGetProperty("controls", out JsonElement controls) && controls.GetBoolean() &&
                                info.RootElement.TryGetProperty("ownUi", out JsonElement ownUi) && ownUi.GetBoolean() &&
                                info.RootElement.TryGetProperty("videoControls", out JsonElement vc) && vc.ValueKind == JsonValueKind.False &&
                                info.RootElement.TryGetProperty("siteControls", out JsonElement sc) &&
                                (sc.ValueKind == JsonValueKind.Null || string.Equals(sc.GetString(), "hidden", StringComparison.OrdinalIgnoreCase));
                Check(hiddenOk, "browser-site-chrome-hidden-own-ui-only", hiddenInfo);
            }
            Check(await FrameBoolAsync(view, "window.__vesper&&window.__vesper.closeVisible()"), "browser-close-visible-initially", "close_visible");

            string browserShot = Path.Combine(_artifactsDir, "movie-browser.png");
            bool shot = await CaptureWebViewAsync(view, browserShot);
            Check(shot && File.Exists(browserShot) && new FileInfo(browserShot).Length > 5000, "browser-main-frame-screenshot",
                "path='movie-browser.png' bytes=" + (File.Exists(browserShot) ? new FileInfo(browserShot).Length : 0));

            long pauseBase = view.PositionMs;
            await DispatchFrameKeyAsync(view, " ");
            bool paused = await WaitUntilAsync(() => !view.IsPlaying, 2500, "browser-paused");
            await Task.Delay(700);
            long pauseAfter = view.PositionMs;
            Check(paused && Math.Abs(pauseAfter - pauseBase) < 1800 && !view.IsPlaying, "browser-space-pause",
                $"base={pauseBase} after={pauseAfter} playing={view.IsPlaying}");
            await DispatchFrameKeyAsync(view, " ");
            bool resumedPlay = await WaitUntilAsync(() => view.IsPlaying && view.PositionMs > pauseAfter + 400, 3500, "browser-resumed");
            Check(resumedPlay, "browser-space-resume", $"playing={view.IsPlaying} pos={view.PositionMs} from={pauseAfter}");

            long seekBase = view.PositionMs;
            await DispatchFrameKeyAsync(view, "ArrowRight");
            await DispatchFrameKeyAsync(view, "ArrowRight");
            await DispatchFrameKeyAsync(view, "ArrowRight");
            bool rightSeek = await WaitUntilAsync(() =>
            {
                long d = view.PositionMs - seekBase;
                return d >= 24_000 && d <= 36_000;
            }, 5000, "browser-seek-right");
            long afterRight = view.PositionMs;
            Check(rightSeek, "browser-arrows-right-accumulate-30s", $"base={seekBase} pos={afterRight} delta={afterRight - seekBase}");
            await DispatchFrameKeyAsync(view, "ArrowLeft");
            await DispatchFrameKeyAsync(view, "ArrowLeft");
            bool leftSeek = await WaitUntilAsync(() =>
            {
                long d = view.PositionMs - seekBase;
                return d >= 4_000 && d <= 18_000;
            }, 5000, "browser-seek-left");
            Check(leftSeek, "browser-arrows-left-net-10s", $"base={seekBase} pos={view.PositionMs} delta={view.PositionMs - seekBase}");

            await EvalFrameAsync(view, "(function(){var v=document.querySelector('video');if(v)v.dispatchEvent(new Event('waiting'));})()");
            await Task.Delay(3400);
            bool closeDuringLoading = await FrameBoolAsync(view, "window.__vesper&&window.__vesper.closeVisible()");
            Check(closeDuringLoading, "browser-close-visible-during-loading", "close_visible=" + closeDuringLoading);
            await EvalFrameAsync(view, "(function(){var v=document.querySelector('video');if(v)v.dispatchEvent(new Event('playing'));document.dispatchEvent(new MouseEvent('mousemove',{bubbles:true}));})()");
            await Task.Delay(200);
            Check(await FrameBoolAsync(view, "window.__vesper&&window.__vesper.closeVisible()"), "browser-close-visible-on-motion", "after_mousemove");
            await EvalFrameAsync(view, "(function(){if(window.__vesper&&window.__vesper.setError)window.__vesper.setError('Ошибка воспроизведения');})()");
            await Task.Delay(300);
            Check(await FrameBoolAsync(view, "window.__vesper&&window.__vesper.closeVisible()"), "browser-close-visible-on-error", "error_overlay");
            await EvalFrameAsync(view, "(function(){if(window.__vesper&&window.__vesper.setError)window.__vesper.setError('');document.dispatchEvent(new MouseEvent('mousemove',{bubbles:true}));})()");

            await DispatchFrameKeyAsync(view, "f");
            bool fullscreenOn = await WaitUntilAsync(() => PlaybackHost.IsFullscreen(_owner), 2500, "browser-f-fullscreen-on");
            Check(fullscreenOn && PlaybackHost.IsActive(_owner) && Application.Current.Windows.OfType<Window>().Count() == 1,
                "browser-f-fullscreen-in-same-window",
                $"fullscreen={PlaybackHost.IsFullscreen(_owner)} active={PlaybackHost.IsActive(_owner)} windows={Application.Current.Windows.OfType<Window>().Count()}");
            await DispatchFrameKeyAsync(view, "Escape");
            bool fullscreenOff = await WaitUntilAsync(() => !PlaybackHost.IsFullscreen(_owner), 2500, "browser-esc-fullscreen-off");
            await Task.Delay(300);
            Check(fullscreenOff && PlaybackHost.IsActive(_owner) && !playTask.IsCompleted && CinemaPlayback.ActiveView is not null,
                "browser-esc-from-fullscreen-returns-embedded",
                $"fullscreen={PlaybackHost.IsFullscreen(_owner)} active={PlaybackHost.IsActive(_owner)} completed={playTask.IsCompleted}");

            await EvalFrameAsync(view, "(function(){var v=document.querySelector('video');if(v)v.dispatchEvent(new MouseEvent('dblclick',{bubbles:true,cancelable:true}));})()");
            bool dblOn = await WaitUntilAsync(() => PlaybackHost.IsFullscreen(_owner), 2500, "browser-dblclick-fullscreen-on");
            await EvalFrameAsync(view, "(function(){var v=document.querySelector('video');if(v)v.dispatchEvent(new MouseEvent('dblclick',{bubbles:true,cancelable:true}));})()");
            bool dblOff = await WaitUntilAsync(() => !PlaybackHost.IsFullscreen(_owner), 2500, "browser-dblclick-fullscreen-off");
            Check(dblOn && dblOff, "browser-double-click-toggles-fullscreen", $"on={dblOn} off={dblOff}");

            await DispatchFrameKeyAsync(view, "Escape");
            await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "browser-esc-embedded-closes-first-press",
                $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
            Log("SCENARIO_RESULT browser-main " + progress.Summary());
        }
        finally
        {
            CinemaPlayback.ForceBrowserSession = false;
            if (PlaybackHost.IsActive(_owner)) PlaybackHost.Stop(_owner);
            await Task.Delay(200);
        }
    }

    private static async Task RunBrowserCloseButtonAsync(Film movie)
    {
        CinemaPlayback.ForceBrowserSession = true;
        var progress = new ProgressLog();
        using var cts = new CancellationTokenSource();
        try
        {
            (CinemaPlayerView? view, Task playTask) = await WaitForBrowserReadyAsync("browser-close-button", movie, 0, 0, 0, progress, cts.Token);
            if (view is null) { cts.Cancel(); return; }
            await EvalFrameAsync(view, "(function(){document.dispatchEvent(new MouseEvent('mousemove',{bubbles:true}));})()");
            await Task.Delay(150);
            bool visible = await FrameBoolAsync(view, "window.__vesper&&window.__vesper.closeVisible()");
            Check(visible, "browser-close-button-visible", "visible=" + visible);
            string shot = Path.Combine(_artifactsDir, "browser-controls.png");
            bool captured = await CaptureWebViewAsync(view, shot);
            Check(captured && File.Exists(shot) && new FileInfo(shot).Length > 5000, "browser-controls-screenshot",
                "path='browser-controls.png' bytes=" + (File.Exists(shot) ? new FileInfo(shot).Length : 0));
            await EvalFrameAsync(view, "(function(){var b=document.getElementById('vesper-close');if(b)b.click();})()");
            await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "browser-close-button-ends-playback", $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
        }
        finally
        {
            CinemaPlayback.ForceBrowserSession = false;
            if (PlaybackHost.IsActive(_owner)) PlaybackHost.Stop(_owner);
            await Task.Delay(200);
        }
    }

    private static async Task RunBrowserRuntimeErrorAsync(Film film)
    {
        CinemaPlayback.ForceBrowserSession = true;
        var progress = new ProgressLog();
        using var cts = new CancellationTokenSource();
        try
        {
            (CinemaPlayerView? view, Task playTask) = await WaitForBrowserReadyAsync("browser-error", film, 2, 2, 0, progress, cts.Token);
            if (view is null) { cts.Cancel(); return; }
            if (view.Core is { } core)
            {
                await core.ExecuteScriptAsync(
                    "(function(){var f=document.getElementById('z-iframe');if(f)f.remove();return 'removed';})()");
            }
            bool errorPanel = await WaitUntilAsync(() =>
                CinemaPlayback.ActiveView is { LoadingVisible: true, BrowserMode: false } v && FindButtons(v).Any(b => string.Equals(b.Content?.ToString(), "Закрыть", StringComparison.Ordinal)),
                8000, "browser-error-panel");
            CinemaPlayerView? errorView = CinemaPlayback.ActiveView;
            Check(errorPanel && errorView is not null && PlaybackHost.IsActive(_owner),
                "browser-runtime-error-shows-close-panel", $"panel={errorPanel} host_active={PlaybackHost.IsActive(_owner)}");
            if (!errorPanel || errorView is null) return;
            Button? close = FindButtons(errorView).FirstOrDefault(b => string.Equals(b.Content?.ToString(), "Закрыть", StringComparison.Ordinal));
            Check(close is not null && close.IsVisible && close.ActualWidth > 0, "browser-error-close-button-visible",
                $"visible={close?.IsVisible} width={close?.ActualWidth:0}");
            close?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Exception? error = null;
            try
            {
                await playTask.WaitAsync(TimeSpan.FromSeconds(6));
            }
            catch (Exception ex)
            {
                error = ex;
            }
            Check(error is InvalidOperationException && !string.IsNullOrWhiteSpace(error.Message),
                "browser-runtime-error-reports-after-close", error is null ? "no error" : error.GetType().Name + ": " + error.Message);
            Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null,
                "browser-runtime-error-cleans-view", $"active={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count}");
        }
        finally
        {
            CinemaPlayback.ForceBrowserSession = false;
            if (PlaybackHost.IsActive(_owner)) PlaybackHost.Stop(_owner);
            await Task.Delay(200);
        }
    }

    private static string BuildMovieFixtureHtml(string slug, long durationMs) =>
        "{\"slug\":\"" + slug + "\",\"is_trailer\":false,\"kp_id\":123456,\"duration_ms\":" +
        durationMs.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}";

    private static string BuildSeriesFixtureHtml(string slug, int season, int episode, long durationMs) =>
        "{\"slug\":\"" + slug + "\",\"is_trailer\":false,\"kp_id\":654321,\"duration_ms\":" +
        durationMs.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        ",\"currentSeasonSlug\":\"" + season.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        "\",\"currentEpisodeSlug\":\"" + episode.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        "\",\"slug\":\"" + episode.ToString(System.Globalization.CultureInfo.InvariantCulture) +
        "\",\"title\":\"Серия QA\"}";

    private static async Task RunOptionsDeterministicAsync(Film series, Film movie)
    {
        TimeSpan oldTimeout = CinemaPlayback.OptionsTimeout;
        TimeSpan oldSwitchTimeout = CinemaPlayback.OptionSwitchTimeout;
        int oldMaxCandidates = CinemaPlayback.MaxOptionCandidates;
        int oldMaxResolved = CinemaPlayback.MaxResolvedOptions;
        try
        {
            var anime = new Film("anime-lib-10283", "Аниме QA", "", 2026, true, true, "", "", "", 0);
            Exception? error = null;
            try { await CinemaPlayback.ResolveOptionsAsync(_owner, anime, 1, 1, CancellationToken.None); }
            catch (Exception ex) { error = ex; }
            Check(error is InvalidOperationException && error.Message.Contains("только для фильмов", StringComparison.OrdinalIgnoreCase),
                "options-anime-rejected", error is null ? "no error" : error.GetType().Name + ": " + error.Message);

            error = null;
            try { await CinemaPlayback.ResolveOptionsAsync(_owner, series, 0, 0, CancellationToken.None); }
            catch (Exception ex) { error = ex; }
            Check(error is InvalidOperationException && error.Message.Contains("сезон", StringComparison.OrdinalIgnoreCase),
                "options-invalid-season-rejected", error is null ? "no error" : error.GetType().Name + ": " + error.Message);

            using (var cts = new CancellationTokenSource())
            {
                cts.Cancel();
                error = null;
                try { await CinemaPlayback.ResolveOptionsAsync(_owner, movie, 0, 0, cts.Token); }
                catch (Exception ex) { error = ex; }
                Check(error is OperationCanceledException, "options-cancelled-before-start",
                    error is null ? "no error" : error.GetType().Name + ": " + error.Message);
            }

            CinemaPlayback.ResetPrepareCacheForTests();
            CinemaPlayback.PageFetchOverride = (_, _) =>
                Task.FromResult(new CinemaPlayback.CinemaPageResponse(451, string.Empty));
            try
            {
                var legalFilm = new Film("zona/movies/qa-options-451", "QA 451", "", 2026, false, false, "", "", "", 0);
                error = null;
                try { await CinemaPlayback.ResolveOptionsAsync(_owner, legalFilm, 0, 0, CancellationToken.None); }
                catch (Exception ex) { error = ex; }
                Check(error is InvalidOperationException && error.Message.Contains("недоступен", StringComparison.OrdinalIgnoreCase),
                    "options-451-legal-error", error is null ? "no error" : error.GetType().Name + ": " + error.Message);
                Check(_ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null && !PlaybackHost.IsActive(_owner),
                    "options-451-leaves-no-view",
                    $"root_children={_ownerRoot.Children.Count} active_view={CinemaPlayback.ActiveView is not null} host={PlaybackHost.IsActive(_owner)}");
            }
            finally
            {
                CinemaPlayback.PageFetchOverride = null;
                CinemaPlayback.ResetPrepareCacheForTests();
            }

            var fixtureMovie = new Film("zona/movies/qa-options-movie", "QA Options Movie", "", 2026, false, false, "", "", "", 0);
            const long movieDurationMs = 7_859_070;
            int pageFetches = 0;
            CinemaPlayback.ResetPrepareCacheForTests();
            CinemaPlayback.PageFetchOverride = (address, _) =>
            {
                Interlocked.Increment(ref pageFetches);
                string body = address.EndsWith("/movies/qa-options-movie", StringComparison.Ordinal)
                    ? BuildMovieFixtureHtml("qa-options-movie", movieDurationMs)
                    : "<html></html>";
                return Task.FromResult(new CinemaPlayback.CinemaPageResponse(200, body));
            };
            try
            {
                bool discoveryCalled = false;
                CinemaPlayback.OptionsDiscoveryOverride = (_, _) =>
                {
                    discoveryCalled = true;
                    return Task.FromResult<IReadOnlyList<StreamOption>>(Array.Empty<StreamOption>());
                };
                // Malformed page is rejected before discovery.
                error = null;
                var badFilm = new Film("zona/movies/qa-options-bad", "QA Bad", "", 2026, false, false, "", "", "", 0);
                try { await CinemaPlayback.ResolveOptionsAsync(_owner, badFilm, 0, 0, CancellationToken.None); }
                catch (Exception ex) { error = ex; }
                Check(error is InvalidOperationException && error.Message.Contains("не содержит", StringComparison.OrdinalIgnoreCase) && !discoveryCalled,
                    "options-invalid-html-rejected-before-discovery",
                    error is null ? "no error" : error.GetType().Name + ": " + error.Message);
                CinemaPlayback.ResetPrepareCacheForTests();
                pageFetches = 0;

                await CinemaPlayback.PrepareAsync(fixtureMovie, 0, 0, CancellationToken.None);
                int afterPrepare = pageFetches;
                CinemaPlayback.CinemaPreparation? seenPreparation = null;
                List<Uri> probed = new();
                bool afterLegalProbed = false;
                CinemaPlayback.MediaProbeOverride = (uri, _) =>
                {
                    lock (probed) probed.Add(uri);
                    if (uri.AbsolutePath.EndsWith("/legal/index.m3u8", StringComparison.Ordinal))
                        return Task.FromResult(CinemaPlayback.CinemaMediaStatus.LegalBlocked);
                    if (uri.AbsolutePath.EndsWith("/after-legal/index.m3u8", StringComparison.Ordinal))
                    {
                        afterLegalProbed = true;
                        return Task.FromResult(CinemaPlayback.CinemaMediaStatus.Ok);
                    }
                    if (uri.AbsolutePath.EndsWith("/session/index.m3u8", StringComparison.Ordinal))
                        return Task.FromResult(CinemaPlayback.CinemaMediaStatus.SessionRequired);
                    if (uri.AbsolutePath.EndsWith("/gone/index.m3u8", StringComparison.Ordinal))
                        return Task.FromResult(CinemaPlayback.CinemaMediaStatus.Unavailable);
                    return Task.FromResult(CinemaPlayback.CinemaMediaStatus.Ok);
                };

                StreamOption[] rawOptions =
                {
                    new("1080p", "https://cdn.example.test/dup/index.m3u8", 480, "  Дубляж  "),
                    new("", "blob:https://player.example.test/123", 720, "Blob"),
                    new("", "http://cdn.example.test/plain.mp4", 480, "Http"),
                    new("", "https://user:pass@cdn.example.test/auth/index.m3u8", 720, "Auth"),
                    new("", "https://cdn.example.test/dup/index.m3u8", 1080, "Источник"),
                    new("", "https://cdn.example.test/session/index.m3u8", 720, "Сессия"),
                    new("", "https://cdn.example.test/gone/index.m3u8", 480, "Удалено"),
                    new("720p", "https://cdn.example.test/voice/index.m3u8", 720, "Dragon Money Studio"),
                };
                CinemaPlayback.OptionsDiscoveryOverride = (prep, _) =>
                {
                    seenPreparation = prep;
                    return Task.FromResult<IReadOnlyList<StreamOption>>(rawOptions);
                };
                var resolved = await CinemaPlayback.ResolveOptionsAsync(_owner, fixtureMovie, 0, 0, CancellationToken.None);
                Check(pageFetches == 1 && afterPrepare == 1, "options-reuses-prepared-page",
                    $"page_fetches={pageFetches} after_prepare={afterPrepare}");
                Check(seenPreparation is not null &&
                      seenPreparation.Address == "https://w1.zona.im/movies/qa-options-movie" &&
                      seenPreparation.Path == "/movies/qa-options-movie" &&
                      seenPreparation.DurationMs == movieDurationMs,
                    "options-receives-validated-preparation",
                    seenPreparation is null ? "null" : $"path='{seenPreparation.Path}' duration={seenPreparation.DurationMs}");
                Check(resolved.Count == 2 &&
                      resolved[0].Height == 1080 &&
                      resolved[0].Label == "1080p" &&
                      resolved[0].Studio == "Источник" &&
                      resolved[0].Url == "https://cdn.example.test/dup/index.m3u8" &&
                      resolved[1].Height == 720 &&
                      resolved[1].Label == "720p" &&
                      resolved[1].Studio == "Dragon Money Studio" &&
                      resolved[1].Url == "https://cdn.example.test/voice/index.m3u8",
                    "options-filter-dedup-order-and-height",
                    string.Join(" | ", resolved.Select(o => $"{o.Label}/{o.Height}/{o.Studio}")));
                int dupProbes;
                lock (probed) dupProbes = probed.Count(u => u.AbsolutePath == "/dup/index.m3u8");
                bool probedInvalid;
                lock (probed)
                {
                    probedInvalid = probed.Any(u =>
                        u.AbsolutePath == "/plain.mp4" ||
                        u.AbsolutePath == "/auth/index.m3u8" ||
                        u.Host == "player.example.test");
                }
                Check(dupProbes == 1, "options-probe-deduped-url-once", "dup_probes=" + dupProbes);
                Check(!probedInvalid, "options-never-probes-invalid-or-blob-urls", "invalid_probed=" + probedInvalid);
                int probedTotal;
                lock (probed) probedTotal = probed.Count;
                Check(probedTotal == 4, "options-probes-unique-https-candidates-only", "probed_total=" + probedTotal);

                CinemaPlayback.OptionsDiscoveryOverride = (_, _) =>
                    Task.FromResult<IReadOnlyList<StreamOption>>(new[]
                    {
                        new StreamOption("720p", "https://cdn.example.test/legal/index.m3u8", 720, "Legal"),
                        new StreamOption("480p", "https://cdn.example.test/after-legal/index.m3u8", 480, "After"),
                    });
                error = null;
                try { await CinemaPlayback.ResolveOptionsAsync(_owner, fixtureMovie, 0, 0, CancellationToken.None); }
                catch (Exception ex) { error = ex; }
                Check(error is InvalidOperationException && error.Message.Contains("недоступен", StringComparison.OrdinalIgnoreCase) &&
                      !afterLegalProbed,
                    "options-media-451-stops-with-legal-error",
                    error is null ? "no error" : error.GetType().Name + ": " + error.Message);

                CinemaPlayback.OptionsDiscoveryOverride = async (_, ct) =>
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    return Array.Empty<StreamOption>();
                };
                using (var cts = new CancellationTokenSource())
                {
                    var cancelWatch = Stopwatch.StartNew();
                    Task<IReadOnlyList<StreamOption>> task = CinemaPlayback.ResolveOptionsAsync(_owner, fixtureMovie, 0, 0, cts.Token);
                    await Task.Delay(120);
                    cts.Cancel();
                    error = null;
                    try { await task.WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (Exception ex) { error = ex; }
                    cancelWatch.Stop();
                    Check(error is OperationCanceledException && cancelWatch.ElapsedMilliseconds < 2500,
                        "options-cancellation-propagates-promptly",
                        $"error={error?.GetType().Name ?? "none"} ms={cancelWatch.ElapsedMilliseconds}");
                }

                CinemaPlayback.OptionsTimeout = TimeSpan.FromMilliseconds(180);
                CinemaPlayback.OptionsDiscoveryOverride = async (_, ct) =>
                {
                    await Task.Delay(5000, ct).ConfigureAwait(false);
                    return Array.Empty<StreamOption>();
                };
                var timeoutWatch = Stopwatch.StartNew();
                var timedOut = await CinemaPlayback.ResolveOptionsAsync(_owner, fixtureMovie, 0, 0, CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                timeoutWatch.Stop();
                Check(timedOut.Count == 0 && timeoutWatch.ElapsedMilliseconds < 2500,
                    "options-timeout-bounded-returns-empty",
                    $"count={timedOut.Count} ms={timeoutWatch.ElapsedMilliseconds}");
                CinemaPlayback.OptionsTimeout = oldTimeout;

                // Series selection reaches discovery with validated season/episode metadata.
                var fixtureSeries = new Film("zona/tvseries/qa-options-series", "QA Options Series", "", 2026, true, false, "", "", "", 0);
                CinemaPlayback.ResetPrepareCacheForTests();
                CinemaPlayback.PageFetchOverride = (_, _) =>
                    Task.FromResult(new CinemaPlayback.CinemaPageResponse(200,
                        BuildSeriesFixtureHtml("qa-options-series", 2, 3, 2_738_547)));
                CinemaPlayback.CinemaPreparation? seenSeriesPreparation = null;
                CinemaPlayback.OptionsDiscoveryOverride = (prep, _) =>
                {
                    seenSeriesPreparation = prep;
                    return Task.FromResult<IReadOnlyList<StreamOption>>(new[]
                    {
                        new StreamOption("720p", "https://cdn.example.test/series/index.m3u8", 720, "Серия"),
                    });
                };
                var seriesResolved = await CinemaPlayback.ResolveOptionsAsync(_owner, fixtureSeries, 2, 3, CancellationToken.None);
                Check(seriesResolved.Count == 1 &&
                      seenSeriesPreparation is not null &&
                      seenSeriesPreparation.Path == "/tvseries/qa-options-series/season-2/episode-3" &&
                      seenSeriesPreparation.Season == 2 &&
                      seenSeriesPreparation.Episode == 3 &&
                      seenSeriesPreparation.EpisodeTitle == "Серия QA",
                    "options-series-season-episode-validated",
                    seenSeriesPreparation is null
                        ? "null"
                        : $"path='{seenSeriesPreparation.Path}' s={seenSeriesPreparation.Season} e={seenSeriesPreparation.Episode} title='{seenSeriesPreparation.EpisodeTitle}'");

                CinemaPlayback.MaxResolvedOptions = 1;
                CinemaPlayback.ResetPrepareCacheForTests();
                CinemaPlayback.PageFetchOverride = (_, _) =>
                    Task.FromResult(new CinemaPlayback.CinemaPageResponse(200,
                        BuildMovieFixtureHtml("qa-options-movie", movieDurationMs)));
                CinemaPlayback.OptionsDiscoveryOverride = (_, _) =>
                    Task.FromResult<IReadOnlyList<StreamOption>>(new[]
                    {
                        new StreamOption("1080p", "https://cdn.example.test/a/index.m3u8", 1080, "A"),
                        new StreamOption("720p", "https://cdn.example.test/b/index.m3u8", 720, "B"),
                    });
                var capped = await CinemaPlayback.ResolveOptionsAsync(_owner, fixtureMovie, 0, 0, CancellationToken.None);
                Check(capped.Count == 1 && capped[0].Label == "1080p", "options-result-limit-enforced",
                    $"count={capped.Count} first={capped.FirstOrDefault()?.Label}");
            }
            finally
            {
                CinemaPlayback.OptionsDiscoveryOverride = null;
                CinemaPlayback.MediaProbeOverride = null;
                CinemaPlayback.PageFetchOverride = null;
                CinemaPlayback.OptionsTimeout = oldTimeout;
                CinemaPlayback.OptionSwitchTimeout = oldSwitchTimeout;
                CinemaPlayback.MaxOptionCandidates = oldMaxCandidates;
                CinemaPlayback.MaxResolvedOptions = oldMaxResolved;
                CinemaPlayback.ResetPrepareCacheForTests();
            }

            Check(_ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null && !PlaybackHost.IsActive(_owner) &&
                  Application.Current.Windows.OfType<Window>().Count() == 1,
                "options-deterministic-leaves-no-view-or-window",
                $"root_children={_ownerRoot.Children.Count} active={PlaybackHost.IsActive(_owner)} windows={Application.Current.Windows.OfType<Window>().Count()}");

            // Pure parser and stream selection behavior.
            Check(CinemaOptionDiscovery.ParseQualityHeight("1080", "FullHD") == 1080 &&
                  CinemaOptionDiscovery.ParseQualityHeight("360", "Low SD") == 360 &&
                  CinemaOptionDiscovery.ParseQualityHeight("LQ", "") == 0 &&
                  CinemaOptionDiscovery.InferHeight("LQ", "", 360) == 360 &&
                  CinemaOptionDiscovery.BuildLabel(1080, "1080") == "1080p" &&
                  CinemaOptionDiscovery.BuildLabel(360, "LQ") == "LQ" &&
                  CinemaOptionDiscovery.BuildLabel(0, "") == "Онлайн",
                "options-quality-label-height-helpers",
                "1080/360/LQ mappings");

            const string popupJson = """
                {"good":true,"title":"Качество и озвучка",
                 "quality":[
                   {"text":"1080","sub":"FullHD","active":false,"disabled":false},
                   {"text":"LQ","sub":"","active":true,"disabled":false}
                 ],
                 "audio":[
                   {"text":"  Дубляж   [1080, ru] ","sub":"3 mp4","cls":"vjs-audio-option vjs-audio-option-active","disabled":false},
                   {"text":"Disabled","sub":"1 HLS","disabled":true}
                 ]}
                """;
            CinemaPopupState? popup = CinemaOptionDiscovery.ParsePopupJson(popupJson);
            Check(popup is not null &&
                  popup.Title == "Качество и озвучка" &&
                  popup.Qualities.Count == 2 &&
                  popup.Qualities[1].Active &&
                  popup.Audios.Count == 2 &&
                  popup.Audios[0].Text == "Дубляж [1080, ru]" &&
                  popup.Audios[0].SubText == "3 mp4" &&
                  popup.Audios[0].Active &&
                  popup.Audios[1].Disabled &&
                  CinemaOptionDiscovery.ParsePopupJson("{\"good\":false,\"title\":\"\",\"quality\":[],\"audio\":[]}") is null &&
                  CinemaOptionDiscovery.ParsePopupJson("{broken") is null,
                "options-popup-parser-fixtures", popup is null ? "null" : $"q={popup.Qualities.Count} a={popup.Audios.Count}");

            CinemaSelectedMedia? pickedDirect = CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                "https://old.example.test/v.mp4", "https://new.example.test/v.mp4",
                Array.Empty<CinemaMediaEvent>(), Array.Empty<string>(), false);
            Check(pickedDirect is { IsManifest: false } && pickedDirect.Url == "https://new.example.test/v.mp4",
                "options-switch-selects-changed-direct-mp4", "changed-direct-mp4");
            Check(CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                      "https://old.example.test/v.mp4", "https://old.example.test/v.mp4",
                      Array.Empty<CinemaMediaEvent>(), Array.Empty<string>(), false) is null,
                "options-switch-waits-for-source-change", "unchanged-direct-rejected");
            CinemaSelectedMedia? pickedUnchanged = CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                "https://old.example.test/v.mp4", "https://old.example.test/v.mp4",
                Array.Empty<CinemaMediaEvent>(), Array.Empty<string>(), true);
            Check(pickedUnchanged is { IsManifest: false } && pickedUnchanged.Url == "https://old.example.test/v.mp4",
                "options-switch-allows-unchanged-direct-noop", "unchanged-direct-noop");

            CinemaMediaEvent[] manifestEvents =
            {
                new("https://redirect.example.test/index.m3u8", 307, ""),
                new("https://cdn.example.test/stream/1080/index.m3u8", 200, "application/vnd.apple.mpegurl"),
                new("https://cdn.example.test/seg-1-v1-a1.ts", 200, "video/mp2t"),
            };
            CinemaSelectedMedia? pickedManifest = CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                "https://old.example.test/v.mp4", "blob:https://sci-fi-online.vip/x",
                manifestEvents, Array.Empty<string>(), false);
            Check(pickedManifest is { IsManifest: true } &&
                  pickedManifest.Url == "https://cdn.example.test/stream/1080/index.m3u8",
                "options-switch-plays-hls-manifest-not-segments", "hls-manifest-selected");
            CinemaSelectedMedia? pickedContentType = CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                null, "blob:https://sci-fi-online.vip/y",
                new[] { new CinemaMediaEvent("https://cdn.example.test/play?id=1", 200, "application/x-mpegURL") },
                Array.Empty<string>(), false);
            Check(pickedContentType is { IsManifest: true } &&
                  pickedContentType.Url == "https://cdn.example.test/play?id=1",
                "options-switch-detects-manifest-by-content-type", "manifest-by-content-type");
            CinemaSelectedMedia? pickedPerf = CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                null, "blob:https://sci-fi-online.vip/z",
                Array.Empty<CinemaMediaEvent>(),
                new[] { "https://cdn.example.test/perf/seg-2.ts", "https://cdn.example.test/perf/master.m3u8" }, false);
            Check(pickedPerf is { IsManifest: true } && pickedPerf.Url == "https://cdn.example.test/perf/master.m3u8",
                "options-switch-uses-performance-manifest", "perf-manifest-selected");
            CinemaSelectedMedia? pickedPerfVideo = CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                null, "blob:https://sci-fi-online.vip/z",
                Array.Empty<CinemaMediaEvent>(),
                new[] { "https://cdn.example.test/v/stream.mp4" }, false);
            Check(pickedPerfVideo is { IsManifest: false } && pickedPerfVideo.Url == "https://cdn.example.test/v/stream.mp4",
                "options-switch-uses-performance-video", "perf-video-selected");
            Check(CinemaOptionDiscovery.SelectSwitchedMediaUrl(
                      null, "blob:https://sci-fi-online.vip/z",
                      new[] { new CinemaMediaEvent("https://cdn.example.test/seg-1.ts", 200, "video/mp2t") },
                      Array.Empty<string>(), false) is null,
                "options-switch-skips-segments-only", "segments-only-null");

            Check(CinemaOptionDiscovery.IsInterestingMediaResponse("https://cdn.example.test/v.mp4", 206, "video/mp4") &&
                  CinemaOptionDiscovery.IsInterestingMediaResponse("https://cdn.example.test/index.m3u8", 200, "") &&
                  CinemaOptionDiscovery.IsInterestingMediaResponse("https://cdn.example.test/index.m3u8", 307, "") &&
                  !CinemaOptionDiscovery.IsInterestingMediaResponse("https://cdn.example.test/seg-1.ts", 200, "video/mp2t") &&
                  !CinemaOptionDiscovery.IsInterestingMediaResponse("http://cdn.example.test/v.mp4", 200, "video/mp4") &&
                  !CinemaOptionDiscovery.IsInterestingMediaResponse("https://cdn.example.test/app.js", 200, "text/javascript") &&
                  !CinemaOptionDiscovery.IsInterestingMediaResponse("https://cdn.example.test/v.mp4", 404, "video/mp4"),
                "options-media-response-filter", "extensions/content-types/statuses");

            Check(CinemaPlayback.IsLikelyContentDuration(7_755_123, 7_859_070) &&
                  CinemaPlayback.IsLikelyContentDuration(60_000, 0) &&
                  !CinemaPlayback.IsLikelyContentDuration(59_000, 0) &&
                  !CinemaPlayback.IsLikelyContentDuration(3_000_000, 7_859_070),
                "options-content-duration-check", "content-vs-ad-duration");
        }
        finally
        {
            CinemaPlayback.OptionsDiscoveryOverride = null;
            CinemaPlayback.MediaProbeOverride = null;
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.OptionsTimeout = oldTimeout;
            CinemaPlayback.OptionSwitchTimeout = oldSwitchTimeout;
            CinemaPlayback.MaxOptionCandidates = oldMaxCandidates;
            CinemaPlayback.MaxResolvedOptions = oldMaxResolved;
            CinemaPlayback.ResetPrepareCacheForTests();
        }
    }

    private static async Task RunOptionsCancelCleanupAsync(Film movie)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        CinemaPlayback.PageFetchOverride = (_, _) =>
            Task.FromResult(new CinemaPlayback.CinemaPageResponse(200,
                BuildMovieFixtureHtml("godzilla-minus-nol", 7_859_070)));
        try
        {
            using var cts = new CancellationTokenSource();
            Task<IReadOnlyList<StreamOption>> task = CinemaPlayback.ResolveOptionsAsync(_owner, movie, 0, 0, cts.Token);
            bool hiddenWebOffscreen = false;
            bool attached = await WaitUntilAsync(() =>
            {
                if (_ownerRoot.Children.Count == 0) return false;
                var hiddenWeb = FindDescendant<Microsoft.Web.WebView2.Wpf.WebView2>(_ownerRoot);
                hiddenWebOffscreen = hiddenWeb is not null && Canvas.GetLeft(hiddenWeb) <= -10000;
                return true;
            }, 6000, "options-cancel-stage-attached");
            cts.Cancel();
            Exception? error = null;
            try { await task.WaitAsync(TimeSpan.FromSeconds(8)); }
            catch (Exception ex) { error = ex; }
            Check(attached && error is OperationCanceledException,
                "options-cancel-during-webview-start-cancels",
                $"attached={attached} error={error?.GetType().Name ?? "none"}");
            Check(attached && hiddenWebOffscreen, "options-cancel-hidden-webview-offscreen",
                "hidden_web_offscreen=" + hiddenWebOffscreen);
            Check(_ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null && !PlaybackHost.IsActive(_owner) &&
                  Application.Current.Windows.OfType<Window>().Count() == 1,
                "options-cancel-removes-hidden-webview",
                $"root_children={_ownerRoot.Children.Count} active_view={CinemaPlayback.ActiveView is not null} host={PlaybackHost.IsActive(_owner)} windows={Application.Current.Windows.OfType<Window>().Count()}");
        }
        finally
        {
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.ResetPrepareCacheForTests();
        }
    }

    private static async Task RunPageFailuresAsync()
    {
        var movie = new Film("zona/movies/qa-retry", "QA Retry", "", 2026, false, false, "", "", "", 0);
        CinemaPlayback.ResetPrepareCacheForTests();
        int calls = 0;
        var oldTimeout = CinemaPlayback.ReadyTimeout;
        var stalled = new TaskCompletionSource<CinemaPlayback.CinemaPageResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            CinemaPlayback.PageFetchOverride = (_, _) =>
            {
                calls++;
                throw new TaskCanceledException("internal-address", new TimeoutException());
            };
            await CinemaPlayback.PrepareAsync(movie, 0, 0, CancellationToken.None);
            Check(calls == 1, "prefetch-no-retry", $"calls={calls}");

            calls = 0;
            Exception? failure = null;
            try { await CinemaPlayback.PlayAsync(_owner, movie, 0, 0, 0, (_, _) => { }, CancellationToken.None); }
            catch (Exception ex) { failure = ex; }
            Check(calls == 2 && failure is InvalidOperationException &&
                  failure.Message.Contains("не ответил") && !failure.Message.Contains("internal-address")
                  && !failure.Message.Contains("интернет") && CinemaPlayback.ActiveView is null
                  && !PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0,
                "play-page-timeout-retry-and-cleanup", $"calls={calls} error={failure?.GetType().Name}");

            foreach (var (kind, expected) in new[] {
                (HttpRequestError.NameResolutionError, "адрес"),
                (HttpRequestError.SecureConnectionError, "защищённое"),
            })
            {
                calls = 0;
                CinemaPlayback.PageFetchOverride = (_, _) =>
                {
                    calls++;
                    throw new HttpRequestException(kind, "internal-address");
                };
                failure = null;
                try { await CinemaPlayback.ResolveOptionsAsync(_owner, movie, 0, 0, CancellationToken.None); }
                catch (Exception ex) { failure = ex; }
                Check(calls == 1 && failure is InvalidOperationException && failure.Message.Contains(expected)
                      && !failure.Message.Contains("internal-address"), $"page-error-{kind}", $"calls={calls}");
            }

            using var cancel = new CancellationTokenSource();
            calls = 0;
            CinemaPlayback.PageFetchOverride = (_, token) =>
            {
                calls++;
                cancel.Cancel();
                throw new OperationCanceledException(token);
            };
            failure = null;
            try { await CinemaPlayback.PrepareCoreAsync(movie, 0, 0, cancel.Token); }
            catch (Exception ex) { failure = ex; }
            Check(failure is OperationCanceledException && calls == 1, "cancel-does-not-retry", $"calls={calls}");

            calls = 0;
            CinemaPlayback.PageFetchOverride = (_, _) =>
            {
                if (++calls == 1) throw new HttpRequestException(HttpRequestError.ConnectionError);
                return Task.FromResult(new CinemaPlayback.CinemaPageResponse(200, BuildMovieFixtureHtml("qa-retry", 7200000)));
            };
            var prepared = await CinemaPlayback.PrepareCoreAsync(movie, 0, 0, CancellationToken.None);
            await CinemaPlayback.PrepareCoreAsync(movie, 0, 0, CancellationToken.None);
            Check(calls == 2 && prepared.Path == "/movies/qa-retry", "recovered-page-validated-and-cached", $"calls={calls}");

            CinemaPlayback.ResetPrepareCacheForTests();
            calls = 0;
            CinemaPlayback.PageFetchOverride = async (_, token) =>
            {
                if (++calls == 1) await Task.Delay(Timeout.Infinite, token);
                token.ThrowIfCancellationRequested();
                return new CinemaPlayback.CinemaPageResponse(200, BuildMovieFixtureHtml("qa-retry", 7200000));
            };
            prepared = await CinemaPlayback.PrepareCoreAsync(movie, 0, 0, CancellationToken.None);
            Check(calls == 2 && prepared.Path == "/movies/qa-retry", "timeout-retry-has-fresh-deadline", $"calls={calls}");

            CinemaPlayback.ResetPrepareCacheForTests();
            CinemaPlayback.ReadyTimeout = TimeSpan.FromSeconds(2);
            CinemaPlayback.PageFetchOverride = (_, _) => stalled.Task;
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            failure = null;
            try { await CinemaPlayback.PlayAsync(_owner, movie, 0, 0, 0, (_, _) => { }, guard.Token); }
            catch (Exception ex) { failure = ex; }
            Check(failure is TimeoutException && !guard.IsCancellationRequested && CinemaPlayback.ActiveView is null
                  && !PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0,
                "stalled-site-open-times-out-and-cleans-host", $"error={failure?.GetType().Name}");
        }
        finally
        {
            stalled.TrySetCanceled();
            CinemaPlayback.ReadyTimeout = oldTimeout;
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.ResetPrepareCacheForTests();
        }
    }

    private static async Task RunOptionsOfflineSuiteAsync(Film movie, Film series)
    {
        await RunPageFailuresAsync();
        Log("--- offline deterministic options checks ---");
        await RunOptionsDeterministicAsync(series, movie);

        Log("--- offline cancel and hidden WebView cleanup (intercepted, no network) ---");
        CinemaOptionDiscovery.QaInterceptRequest = OfflineOptionsFixture.BlockAllRequests;
        try
        {
            await RunOptionsCancelCleanupAsync(movie);
        }
        finally
        {
            CinemaOptionDiscovery.QaInterceptRequest = null;
            CinemaOptionDiscovery.QaCoreConfigured = null;
            CinemaPlayback.OptionsDiscoveryOverride = null;
        }

        Log("--- offline WebView2 movie options e2e ---");
        const string movieSlug = "qa-offline-movie";
        const long movieDurationMs = 7_859_070;
        var offlineMovie = new Film("zona/movies/" + movieSlug, "QA Offline Movie", "", 2026, false, false, "", "", "", 0);
        var movieFixture = new OfflineOptionsFixture(
            "movie",
            "/movies/" + movieSlug,
            movieDurationMs,
            isSeries: false,
            season: 0,
            episode: 0,
            BuildMovieFixtureHtml(movieSlug, movieDurationMs));
        await RunOfflineOptionsScenarioAsync(
            offlineMovie, movieFixture, "offline-movie-options", 0, 0, "/movies/" + movieSlug);

        Log("--- offline WebView2 episode options e2e ---");
        const string seriesSlug = "qa-offline-series";
        const long episodeDurationMs = 2_738_547;
        var offlineSeries = new Film("zona/tvseries/" + seriesSlug, "QA Offline Series", "", 2026, true, false, "", "", "", 0);
        var seriesFixture = new OfflineOptionsFixture(
            "series",
            "/tvseries/" + seriesSlug + "/season-2/episode-2",
            episodeDurationMs,
            isSeries: true,
            season: 2,
            episode: 2,
            BuildSeriesFixtureHtml(seriesSlug, 2, 2, episodeDurationMs),
            includeEpisodeLink: true, resumeDelayMs: 6000);
        await RunOfflineOptionsScenarioAsync(
            offlineSeries, seriesFixture, "offline-episode-options", 2, 2,
            "/tvseries/" + seriesSlug + "/season-2/episode-2");

        Log("--- offline episode validation rejection ---");
        var rejectFixture = new OfflineOptionsFixture(
            "series-reject",
            "/tvseries/" + seriesSlug + "/season-2/episode-2",
            episodeDurationMs,
            isSeries: true,
            season: 2,
            episode: 2,
            BuildSeriesFixtureHtml(seriesSlug, 2, 2, episodeDurationMs),
            includeEpisodeLink: false);
        await RunOfflineEpisodeRejectionAsync(offlineSeries, rejectFixture);
    }

    private static async Task RunOfflineOptionsScenarioAsync(
        Film film,
        OfflineOptionsFixture fixture,
        string label,
        int season,
        int episode,
        string expectedPreparedPath)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        var probed = new List<string>();
        string? seenPageAddress = null;
        string? unexpectedPageError = null;
        bool coreMutedSeen = false;
        bool settingsHardened = false;

        CinemaPlayback.PageFetchOverride = (address, _) =>
        {
            seenPageAddress = address;
            if (!string.Equals(address, fixture.MainAddress, StringComparison.Ordinal))
            {
                unexpectedPageError = "unexpected_page_address";
                return Task.FromResult(new CinemaPlayback.CinemaPageResponse(404, string.Empty));
            }
            return Task.FromResult(new CinemaPlayback.CinemaPageResponse(200, fixture.PageFixtureBody));
        };
        CinemaPlayback.MediaProbeOverride = (uri, _) =>
        {
            lock (probed) probed.Add(uri.AbsoluteUri);
            return Task.FromResult(fixture.IsExpectedUrl(uri.AbsoluteUri)
                ? CinemaPlayback.CinemaMediaStatus.Ok
                : CinemaPlayback.CinemaMediaStatus.Unavailable);
        };
        CinemaOptionDiscovery.QaCoreConfigured = (core, _) =>
        {
            coreMutedSeen = core.IsMuted;
            settingsHardened = !core.Settings.AreDevToolsEnabled &&
                               !core.Settings.AreHostObjectsAllowed &&
                               !core.Settings.IsWebMessageEnabled;
            core.AddWebResourceRequestedFilter(
                "*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
        };
        CinemaOptionDiscovery.QaInterceptRequest = fixture.HandleRequest;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            IReadOnlyList<StreamOption> options = Array.Empty<StreamOption>();
            Exception? error = null;
            var watch = Stopwatch.StartNew();
            try
            {
                options = await CinemaPlayback.ResolveOptionsAsync(_owner, film, season, episode, cts.Token);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            watch.Stop();
            Log($"OFFLINE_OPTIONS {label} count={options.Count} ms={watch.ElapsedMilliseconds} error={(error is null ? "none" : error.GetType().Name + ": " + error.Message)}");
            Check(error is null, label + "-resolves",
                error is null ? $"count={options.Count} ms={watch.ElapsedMilliseconds}" : error.GetType().Name + ": " + error.Message);
            if (error is not null) return;

            Check(CinemaPlayback.OptionsDiscoveryOverride is null, label + "-uses-real-discovery", "override=null");
            Check(unexpectedPageError is null && seenPageAddress == fixture.MainAddress,
                label + "-prepared-expected-page",
                $"error={unexpectedPageError ?? "none"} path='{expectedPreparedPath}'");
            Check(coreMutedSeen && settingsHardened, label + "-hidden-webview-muted-hardened",
                $"core_muted={coreMutedSeen} settings_hardened={settingsHardened}");

            OfflineExpectedOption[] expected = fixture.ExpectedOptions.ToArray();
            int matchedExact = 0;
            foreach (OfflineExpectedOption expectedOption in expected)
            {
                int matches = options.Count(o =>
                    string.Equals(o.Label, expectedOption.Label, StringComparison.Ordinal) &&
                    o.Height == expectedOption.Height &&
                    string.Equals(o.Studio, expectedOption.Studio, StringComparison.Ordinal) &&
                    string.Equals(o.Url, expectedOption.Url, StringComparison.Ordinal));
                if (matches == 1) matchedExact++;
            }
            bool exactPairs = options.Count == expected.Length && matchedExact == expected.Length;
            Check(exactPairs, label + "-quality-voice-direct-url-pairs",
                $"count={options.Count} expected={expected.Length} matched={matchedExact} pairs=[" +
                string.Join(",", options.Select(o => $"{o.Label}/{o.Studio}/{o.Height}")) + "]");
            Check(options.Select(o => o.Url).Distinct(StringComparer.Ordinal).Count() == options.Count &&
                  options.All(o => CinemaOptionDiscovery.TryDirectMediaUrl(o.Url, out _)),
                label + "-unique-direct-https-only",
                $"count={options.Count} unique={options.Select(o => o.Url).Distinct(StringComparer.Ordinal).Count()} " +
                $"direct={options.All(o => CinemaOptionDiscovery.TryDirectMediaUrl(o.Url, out _))}");
            Check(options.Count(o => o.Height == 1080) == 3 && options.Count(o => o.Height == 720) == 3 &&
                  options.Select(o => o.Studio).Distinct(StringComparer.Ordinal).Count() == 3,
                label + "-distinct-1080-720-and-voices",
                $"h1080={options.Count(o => o.Height == 1080)} h720={options.Count(o => o.Height == 720)} " +
                $"voices={options.Select(o => o.Studio).Distinct(StringComparer.Ordinal).Count()}");

            string[] probedUrls;
            lock (probed) probedUrls = probed.ToArray();
            HashSet<string> expectedUrlSet = new(expected.Select(o => o.Url), StringComparer.Ordinal);
            bool probesExact = probedUrls.Length == expected.Length &&
                                probedUrls.All(expectedUrlSet.Contains) &&
                                expectedUrlSet.All(probedUrls.Contains);
            Check(probesExact, label + "-probes-only-matched-direct-urls",
                $"probed={probedUrls.Length} expected={expected.Length} " +
                $"unexpected={probedUrls.Count(u => !expectedUrlSet.Contains(u))}");

            int expectedManifests = expected.Count(o => o.Url.EndsWith(".m3u8", StringComparison.Ordinal));
            Check(fixture.MainPageRequests == 1 && fixture.PlayerDocumentRequests >= 1 &&
                  fixture.ManifestRequests == expectedManifests && fixture.ExternalRequests == 0 &&
                  fixture.BlockedRequests == 0,
                label + "-synthetic-requests-only-no-external",
                $"main={fixture.MainPageRequests} player={fixture.PlayerDocumentRequests} " +
                $"manifests={fixture.ManifestRequests}/{expectedManifests} external={fixture.ExternalRequests} " +
                $"blocked={fixture.BlockedRequests} other={fixture.OtherSyntheticRequests}");
            Check(_ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null && !PlaybackHost.IsActive(_owner) &&
                  Application.Current.Windows.OfType<Window>().Count() == 1,
                label + "-cleans-hidden-webview",
                $"root_children={_ownerRoot.Children.Count} active_view={CinemaPlayback.ActiveView is not null} " +
                $"host={PlaybackHost.IsActive(_owner)} windows={Application.Current.Windows.OfType<Window>().Count()}");
            fixture.DeferPreload = film.Series;
            await CheckSiteMenuAsync(film, season, episode, label, fixture);
        }
        finally
        {
            CinemaPlayback.MediaProbeOverride = null;
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.OptionsDiscoveryOverride = null;
            CinemaOptionDiscovery.QaInterceptRequest = null;
            CinemaOptionDiscovery.QaCoreConfigured = null;
            CinemaPlayback.ResetPrepareCacheForTests();
        }
    }

    private static async Task RunOfflineEpisodeRejectionAsync(Film series, OfflineOptionsFixture fixture)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        int probeCalls = 0;
        bool coreMutedSeen = false;
        string? seenPageAddress = null;
        CinemaPlayback.PageFetchOverride = (address, _) =>
        {
            seenPageAddress = address;
            return Task.FromResult(new CinemaPlayback.CinemaPageResponse(200, fixture.PageFixtureBody));
        };
        CinemaPlayback.MediaProbeOverride = (_, _) =>
        {
            Interlocked.Increment(ref probeCalls);
            return Task.FromResult(CinemaPlayback.CinemaMediaStatus.Ok);
        };
        CinemaOptionDiscovery.QaCoreConfigured = (core, _) =>
        {
            coreMutedSeen = core.IsMuted;
            core.AddWebResourceRequestedFilter(
                "*",
                CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
        };
        CinemaOptionDiscovery.QaInterceptRequest = fixture.HandleRequest;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            Exception? error = null;
            try
            {
                await CinemaPlayback.ResolveOptionsAsync(_owner, series, 2, 2, cts.Token);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            Check(error is InvalidOperationException &&
                  (error.Message.Contains("сезон", StringComparison.OrdinalIgnoreCase) ||
                   error.Message.Contains("серия", StringComparison.OrdinalIgnoreCase)),
                "offline-episode-mismatch-rejected",
                error is null ? "no error" : error.GetType().Name + ": " + error.Message);
            Check(probeCalls == 0, "offline-episode-mismatch-no-media-probes", "probe_calls=" + probeCalls);
            Check(seenPageAddress == fixture.MainAddress && fixture.MainPageRequests == 1,
                "offline-episode-mismatch-loaded-expected-page",
                $"page_fetched={seenPageAddress == fixture.MainAddress} main={fixture.MainPageRequests}");
            Check(coreMutedSeen && fixture.ExternalRequests == 0 && fixture.BlockedRequests == 0,
                "offline-episode-mismatch-synthetic-muted",
                $"core_muted={coreMutedSeen} external={fixture.ExternalRequests} blocked={fixture.BlockedRequests}");
            Check(_ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null && !PlaybackHost.IsActive(_owner) &&
                  Application.Current.Windows.OfType<Window>().Count() == 1,
                "offline-episode-mismatch-cleans-hidden-webview",
                $"root_children={_ownerRoot.Children.Count} active_view={CinemaPlayback.ActiveView is not null} " +
                $"host={PlaybackHost.IsActive(_owner)} windows={Application.Current.Windows.OfType<Window>().Count()}");
        }
        finally
        {
            CinemaPlayback.MediaProbeOverride = null;
            CinemaPlayback.PageFetchOverride = null;
            CinemaPlayback.OptionsDiscoveryOverride = null;
            CinemaOptionDiscovery.QaInterceptRequest = null;
            CinemaOptionDiscovery.QaCoreConfigured = null;
            CinemaPlayback.ResetPrepareCacheForTests();
        }
    }

    private static async Task RunLiveOptionsDiscoveryAsync(Film movie)
    {
        CinemaPlayback.ResetPrepareCacheForTests();
        using var cts = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();
        IReadOnlyList<StreamOption> options = Array.Empty<StreamOption>();
        Exception? error = null;
        try
        {
            options = await CinemaPlayback.ResolveOptionsAsync(_owner, movie, 0, 0, cts.Token);
        }
        catch (Exception ex)
        {
            error = ex;
        }
        watch.Stop();
        Log($"OPTIONS_LIVE count={options.Count} ms={watch.ElapsedMilliseconds} error={(error is null ? "none" : error.GetType().Name + ": " + error.Message)}");
        Check(error is null, "options-live-resolves",
            error is null ? $"count={options.Count} ms={watch.ElapsedMilliseconds}" : error.GetType().Name + ": " + error.Message);
        if (error is not null) return;

        bool allDirect = options.All(o => CinemaOptionDiscovery.TryDirectMediaUrl(o.Url, out _));
        bool noBlob = options.All(o => !o.Url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase));
        int unique = options
            .Select(o => Uri.TryCreate(o.Url, UriKind.Absolute, out Uri? uri) ? uri.AbsoluteUri : o.Url)
            .Distinct(StringComparer.Ordinal)
            .Count();
        Check(options.Count > 0, "options-live-nonempty", "count=" + options.Count);
        Check(allDirect && noBlob, "options-live-direct-https-only", $"all_direct={allDirect} no_blob={noBlob}");
        Check(unique == options.Count, "options-live-deduped", $"count={options.Count} unique={unique}");
        Check(options.All(o => !string.IsNullOrWhiteSpace(o.Label)), "options-live-labels",
            string.Join(",", options.Select(o => o.Label)));
        Check(options.Any(o => !string.IsNullOrWhiteSpace(o.Studio)), "options-live-studios",
            "studio_count=" + options.Count(o => !string.IsNullOrWhiteSpace(o.Studio)));
        Check(options.Any(o => o.Height > 0), "options-live-heights",
            string.Join(",", options.Select(o => o.Height)));
        Check(!PlaybackHost.IsActive(_owner) && _ownerRoot.Children.Count == 0 && CinemaPlayback.ActiveView is null &&
              Application.Current.Windows.OfType<Window>().Count() == 1,
            "options-live-cleans-hidden-webview",
            $"host={PlaybackHost.IsActive(_owner)} root_children={_ownerRoot.Children.Count} active_view={CinemaPlayback.ActiveView is not null} windows={Application.Current.Windows.OfType<Window>().Count()}");
        Log("OPTIONS_LIVE_RESULT heights=[" + string.Join(",", options.Select(o => o.Height)) + "] labels=[" +
            string.Join(",", options.Select(o => o.Label)) + "] studios=[" +
            string.Join(",", options.Select(o => o.Studio).Distinct()) + "]");
    }

    private sealed class QuietTraceListener : TraceListener
    {
        public override void Write(string? message) { }
        public override void WriteLine(string? message) { }
        public override void Fail(string? message) => Log("TRACE_ASSERT " + message + " | " + Environment.StackTrace);
        public override void Fail(string? message, string? detail) => Log("TRACE_ASSERT " + message + " | " + detail + " | " + Environment.StackTrace);
    }

    private sealed class ProgressLog
    {
        public readonly object Gate = new();
        public readonly List<(long Position, long Duration)> Entries = new();
        private readonly int _uiThreadId = Environment.CurrentManagedThreadId;
        public bool UiThreadOnly = true;

        public void Add(long position, long duration)
        {
            if (Environment.CurrentManagedThreadId != _uiThreadId) UiThreadOnly = false;
            lock (Gate) Entries.Add((position, duration));
        }

        public int Count { get { lock (Gate) return Entries.Count; } }

        public string Summary()
        {
            lock (Gate)
            {
                if (Entries.Count == 0) return "count=0";
                var first = Entries[0];
                var last = Entries[^1];
                return $"count={Entries.Count} first={first.Position}/{first.Duration} last={last.Position}/{last.Duration}";
            }
        }
    }

    private static bool RaiseKey(Window window, Key key)
    {
        try
        {
            UIElement target = window;
            if (Keyboard.FocusedElement is UIElement focused && PresentationSource.FromVisual(focused) is { } focusedSource)
            {
                target = focused;
            }
            var source = PresentationSource.FromVisual(target);
            if (source is null) return false;
            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            target.RaiseEvent(args);
            return args.Handled;
        }
        catch (Exception ex)
        {
            Log($"KEY_ERROR {key}: {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs, string what)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return true;
            await Task.Delay(70);
        }
        Log($"TIMEOUT {what} after {timeoutMs}ms");
        return predicate();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        var seen = new HashSet<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            DependencyObject current = queue.Dequeue();
            if (!seen.Add(current)) continue;
            if (current is T match) return match;
            if (current is Visual)
            {
                int count = VisualTreeHelper.GetChildrenCount(current);
                for (int i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
            }
            try
            {
                foreach (object child in LogicalTreeHelper.GetChildren(current))
                    if (child is DependencyObject dependency) queue.Enqueue(dependency);
            }
            catch
            {
            }
        }
        return null;
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            DependencyObject current = stack.Pop();
            if (current is Button button) yield return button;
            int count = current is Visual ? VisualTreeHelper.GetChildrenCount(current) : 0;
            for (int i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(current, i));
            try
            {
                foreach (object child in LogicalTreeHelper.GetChildren(current))
                    if (child is DependencyObject dependency) stack.Push(dependency);
            }
            catch
            {
            }
        }
    }

    private static T ReadField<T>(object target, string name)
    {
        Type? type = target.GetType();
        while (type is not null)
        {
            FieldInfo? field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (field is not null && field.GetValue(target) is T value) return value;
            type = type.BaseType;
        }
        return default!;
    }

    private static async Task<bool> TakeNativeSnapshotAsync(VideoView videoView, string path, int timeoutMs)
    {
        try
        {
            VlcMediaPlayer? media = videoView.MediaPlayer;
            if (media is null) return false;
            if (File.Exists(path)) File.Delete(path);
            var watch = Stopwatch.StartNew();
            while (watch.ElapsedMilliseconds < timeoutMs)
            {
                media.TakeSnapshot(0, path, 0, 0);
                for (int i = 0; i < 6; i++)
                {
                    await Task.Delay(120);
                    if (File.Exists(path) && new FileInfo(path).Length > 5000) return true;
                }
            }
            return File.Exists(path) && new FileInfo(path).Length > 5000;
        }
        catch (Exception ex)
        {
            Log("SNAPSHOT_ERROR " + ex.Message);
            return false;
        }
    }

    private static bool CaptureWpf(FrameworkElement element, string path)
    {
        try
        {
            int width = Math.Max(1, (int)Math.Round(element.ActualWidth));
            int height = Math.Max(1, (int)Math.Round(element.ActualHeight));
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            encoder.Save(stream);
            return true;
        }
        catch (Exception ex)
        {
            Log("CAPTURE_WPF_ERROR " + ex.Message);
            return false;
        }
    }

    private static async Task<bool> CaptureWebViewAsync(CinemaPlayerView view, string path)
    {
        try
        {
            CoreWebView2? core = view.Core;
            if (core is null) return false;
            await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
            await stream.FlushAsync();
            return File.Exists(path) && new FileInfo(path).Length > 5000;
        }
        catch (Exception ex)
        {
            Log("CAPTURE_ERROR " + ex.Message);
            return false;
        }
    }

    private static async Task CheckSiteMenuAsync(Film film, int season, int episode, string label,
        OfflineOptionsFixture fixture)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        CinemaPlayback.ForceBrowserSession = true;
        var oldTimeout = CinemaPlayback.ReadyTimeout;
        long startMs = film.Series ? 1_800_000 : 0;
        if (film.Series) CinemaPlayback.ReadyTimeout = TimeSpan.FromSeconds(5);
        Task playback = Task.CompletedTask;
        try
        {
            CinemaPlayerView? view;
            (view, playback) = await WaitForBrowserReadyAsync(label + "-site", film, season, episode, startMs,
                new ProgressLog(), cts.Token);
            if (view == null) return;
            if (film.Series)
                Check(view.PositionMs == startMs && await FrameBoolAsync(view, "__qaState.resumed && !__qaState.seeking"),
                    label + "-slow-resume", $"resumed at {view.PositionMs} ms after a seek longer than the startup timeout");
            const string open = "document.querySelector('#vesper-options').click()";
            Check(await FrameBoolAsync(view, """
                (()=>{
                  const s=document.getElementById('vesper-seek'),v=document.querySelector('video');
                  const r=s.getBoundingClientRect();
                  if(s.disabled || r.width<innerWidth*.85 || document.elementFromPoint(r.x+r.width/2,r.y+r.height/2)!==s)return false;
                  const before=v.currentTime;
                  s.value=123; s.dispatchEvent(new Event('input'));
                  const preview=v.currentTime===before && document.getElementById('vesper-tip').textContent==='2:03';
                  s.dispatchEvent(new Event('change'));
                  return preview && v.currentTime===123 && document.getElementById('vesper-tip').hidden;
                })()
                """), label + "-site-seek", "preview and commit on release");
            Check(await FrameBoolAsync(view, """
                (()=>{
                  const s=document.getElementById('vesper-volume'),v=document.querySelector('video');
                  const mute=document.getElementById('vesper-mute');
                  s.value=37; s.dispatchEvent(new Event('input'));
                  if(v.muted || v.volume!==0.37)return false;
                  mute.click();
                  if(!v.muted || s.value!=='0')return false;
                  mute.click();
                  return !v.muted && s.value==='37';
                })()
                """), label + "-site-volume", "volume, mute, restore");
            Check(await FrameBoolAsync(view, """
                (()=>{const b=document.querySelector('#vesper-options'),r=b.getBoundingClientRect();
                  return r.width>b.scrollWidth-2 && b.contains(document.elementFromPoint(r.x+r.width/2,r.y+r.height/2));})()
                """), label + "-site-button", "visible and clickable");
            await EvalFrameAsync(view, open);
            Check(await FrameBoolAsync(view, """
                document.querySelectorAll('#vesper-choices [data-kind=quality]').length===2 &&
                document.querySelectorAll('#vesper-choices [data-kind=audio]').length===3 &&
                (()=>{const b=document.querySelector('#vesper-choices button'),r=b.getBoundingClientRect();
                  return b.contains(document.elementFromPoint(r.x+r.width/2,r.y+r.height/2));})()
                """), label + "-site-menu", "2 qualities, 3 voices");
            await EvalFrameAsync(view, "document.querySelector('#vesper-choices [data-kind=quality]').click()");
            Check(await FrameBoolAsync(view, """
                __qaState.qualityId==='q1080' && document.querySelector('#vesper-choices [data-kind=quality]').ariaPressed==='true'
                """), label + "-site-quality", "720 to 1080");
            await EvalFrameAsync(view, "document.querySelector('#vesper-choices [data-kind=audio]').click()");
            await Task.Delay(1300);
            Check(await FrameBoolAsync(view, """
                __qaState.audioId==='M' && __qaState.currentSrc.endsWith('/1080/M.mp4') &&
                document.querySelector('#vesper-choices').hidden
                """), label + "-site-voice", "reordered audio after quality switch");
            await EvalFrameAsync(view, open);
            await EvalFrameAsync(view, "window.dispatchEvent(new KeyboardEvent('keydown',{key:'Escape'}))");
            Check(await FrameBoolAsync(view, "document.querySelector('#vesper-choices').hidden && !__qaState.popupOpen")
                && !playback.IsCompleted && fixture.ExternalRequests == 0, label + "-site-escape", "only menu closed");
        }
        finally
        {
            CinemaPlayback.ReadyTimeout = oldTimeout;
            CinemaPlayback.ForceBrowserSession = false;
            cts.Cancel();
            try { await playback.WaitAsync(TimeSpan.FromSeconds(5)); } catch (OperationCanceledException) { }
        }
    }

    private static async Task<string> EvalFrameAsync(CinemaPlayerView view, string js)
    {
        try
        {
            CoreWebView2Frame? frame = view.VideoFrame;
            if (frame is null) return string.Empty;
            string raw = await frame.ExecuteScriptAsync(js);
            return Unquote(raw);
        }
        catch (Exception ex)
        {
            Log("FRAME_EVAL_ERROR " + ex.Message);
            return string.Empty;
        }
    }

    private static async Task<bool> FrameBoolAsync(CinemaPlayerView view, string js)
    {
        string value = await EvalFrameAsync(view, "(function(){return String(!!(" + js + "));})()");
        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task DispatchFrameKeyAsync(CinemaPlayerView view, string key)
    {
        string quoted = JsonSerializer.Serialize(key);
        await EvalFrameAsync(view,
            "(function(){document.body.dispatchEvent(new KeyboardEvent('keydown',{key:" + quoted + ",bubbles:true,cancelable:true}));return 'ok';})()");
    }

    private static JsonDocument? ParseJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return JsonDocument.Parse(raw); } catch { return null; }
    }

    private static string Unquote(string raw)
    {
        if (raw.Length > 0 && raw[0] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(raw) ?? raw; } catch { }
        }
        return raw;
    }

    private static void TryStopOwnerPlayback()
    {
        try
        {
            if (PlaybackHost.IsActive(_owner)) PlaybackHost.Stop(_owner);
        }
        catch
        {
        }
    }

    private static HashSet<int> SnapshotEnginePids()
    {
        var set = new HashSet<int>();
        try
        {
            foreach (var p in Process.GetProcessesByName("vesper-engine"))
            {
                try { set.Add(p.Id); } finally { p.Dispose(); }
            }
        }
        catch { }
        return set;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32W
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static HashSet<int> OwnedEnginePids()
    {
        var set = new HashSet<int>();
        IntPtr snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1)) return set;
        try
        {
            int self = Environment.ProcessId;
            var entry = new ProcessEntry32W { Size = (uint)Marshal.SizeOf<ProcessEntry32W>() };
            if (!Process32FirstW(snapshot, ref entry)) return set;
            do
            {
                if (entry.ParentProcessId == self &&
                    string.Equals(entry.ExeFile, "vesper-engine.exe", StringComparison.OrdinalIgnoreCase))
                    set.Add((int)entry.ProcessId);
            } while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return set;
    }

    private static HashSet<string> SnapshotTorrentDirs()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string temp = Path.Combine(Path.GetTempPath(), "Vesper");
            if (Directory.Exists(temp))
                foreach (string dir in Directory.GetDirectories(temp, "torrent-*"))
                    set.Add(dir);
        }
        catch { }
        return set;
    }

    private static void Check(bool condition, string name, string detail)
    {
        if (condition) Interlocked.Increment(ref _passes);
        else Interlocked.Increment(ref _failures);
        Log((condition ? "PASS " : "FAIL ") + name + " | " + detail);
    }

    private static void Fail(string name, string detail) => Check(false, name, detail);

    private static void Log(string line)
    {
        string stamped = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
        lock (LogGate)
        {
            try { Console.WriteLine(stamped); } catch { }
            try { _log?.WriteLine(stamped); } catch { }
        }
    }
}
