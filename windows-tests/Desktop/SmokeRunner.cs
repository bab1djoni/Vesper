using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Vesper.DesktopSmoke;

internal sealed partial class SmokeRunner : IDisposable
{
    private readonly SmokeOptions _opt;
    private readonly string _isolatedDir;
    private readonly string _ownerDataDir;
    private readonly OwnerSnapshot _ownerBefore;
    private readonly List<string> _trace = new();
    private readonly object _traceGate = new();
    private readonly List<Exception> _dispatcherExceptions = new();
    private readonly List<Exception> _taskExceptions = new();
    private readonly List<TraceListener> _traceListeners = new();

    private int _passes;
    private int _failures;
    private int _warnings;
    private bool _cleaned;

    private readonly record struct OwnerSnapshot(
        bool DirExists,
        DateTime DirWriteUtc,
        bool StateExists,
        long StateLength,
        DateTime StateWriteUtc);

    public SmokeRunner(SmokeOptions options)
    {
        _opt = options;

        var configured = Environment.GetEnvironmentVariable("VESPER_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            _ownerDataDir = Path.GetFullPath(configured);
            Log.Line("owner_data_dir_source=existing VESPER_DATA_DIR env");
        }
        else
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local))
                local = Path.GetTempPath();
            _ownerDataDir = Path.Combine(local, "Vesper");
        }

        _ownerBefore = SnapshotOwner(_ownerDataDir);

        _isolatedDir = Path.Combine(
            Path.GetTempPath(),
            $"vesper-smoke-data-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_isolatedDir);

        // Must be set before ANY Vesper type/StateStore code runs in this process.
        Environment.SetEnvironmentVariable("VESPER_DATA_DIR", _isolatedDir);
        Environment.SetEnvironmentVariable("VESPER_CATALOG_CACHE", Path.Combine(_isolatedDir, "catalog"));
    }

    public int Run()
    {
        Log.Line("=== Vesper Desktop smoke ===");
        Log.Line($"host={RuntimeInformation.FrameworkDescription}; os={RuntimeInformation.OSDescription}; pid={Environment.ProcessId}; apartment={Thread.CurrentThread.GetApartmentState()}");
        Log.Line("base_dir=" + AppContext.BaseDirectory);
        Log.Line("output_dir=" + _opt.OutputDir);
        Log.Line("owner_data_dir=" + _ownerDataDir + " (snapshot only; VESPER_DATA_DIR redirected)");
        Log.Line("isolated_data_dir=" + _isolatedDir);

        Check("sta-apartment", Thread.CurrentThread.GetApartmentState() == ApartmentState.STA,
            "apartment=" + Thread.CurrentThread.GetApartmentState());

        AttachWpfTrace();

        var vesper = LoadVesperAssembly();
        if (vesper == null)
            return Finish();

        CheckIsolation(vesper, "isolation-data-dir-env");
        RunPlayerSourceChecks(vesper);

        Application? app = null;
        try
        {
            app = CreateVesperApplication(vesper);
            if (app != null)
                CheckApplication(app);
        }
        catch (Exception ex)
        {
            Fail("app-init", Describe(ex));
        }

        if (app != null)
        {
            // This harness pumps frames without Application.Run. Async WPF continuations
            // still need the dispatcher context used by the real application.
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
            if (_opt.VariantMedia || _opt.VariantMediaLive)
            {
                RunVariantMedia(vesper, _opt.VariantMediaLive);
            }
            else
            {
                if (!_opt.SkipWindow)
                    RunMainWindow(vesper);
                else
                    Log.Line("SKIP main window (--skip-window)");

                if (!_opt.SkipPlayer && _failures == 0)
                    RunPlayer(vesper);
                else if (_opt.SkipPlayer)
                    Log.Line("SKIP player window (--skip-player)");
                else
                    Log.Line("SKIP player window because earlier checks failed (use --skip-window to isolate)");
            }
        }

        return Finish();
    }

    public void Dispose()
    {
        DetachWpfTrace();
        if (!_cleaned && !_opt.KeepData)
            TryDeleteDirectory(_isolatedDir);
        _cleaned = true;
    }

    // ---------------------------------------------------------------------
    // Setup / isolation / diagnostics plumbing
    // ---------------------------------------------------------------------

    private void AttachWpfTrace()
    {
        try
        {
            PresentationTraceSources.Refresh();

            var binding = PresentationTraceSources.DataBindingSource;
            binding.Switch.Level = SourceLevels.Warning;
            var bindingListener = new WpfTraceListener("DataBinding", _trace, _traceGate);
            binding.Listeners.Add(bindingListener);
            _traceListeners.Add(bindingListener);

            var markup = PresentationTraceSources.MarkupSource;
            markup.Switch.Level = SourceLevels.Warning;
            var markupListener = new WpfTraceListener("Markup", _trace, _traceGate);
            markup.Listeners.Add(markupListener);
            _traceListeners.Add(markupListener);
        }
        catch (Exception ex)
        {
            Warn("wpf-trace-setup", ex.Message);
        }
    }

    private void DetachWpfTrace()
    {
        try
        {
            if (_traceListeners.Count == 0)
                return;
            foreach (var listener in _traceListeners)
            {
                if (listener is WpfTraceListener)
                {
                    PresentationTraceSources.DataBindingSource.Listeners.Remove(listener);
                    PresentationTraceSources.MarkupSource.Listeners.Remove(listener);
                }
            }
            _traceListeners.Clear();
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private Assembly? LoadVesperAssembly()
    {
        try
        {
            var asm = Assembly.Load("Vesper");
            Log.Line($"assembly={asm.FullName}; location={asm.Location}");
            return asm;
        }
        catch (Exception first)
        {
            var local = Path.Combine(AppContext.BaseDirectory, "Vesper.dll");
            if (File.Exists(local))
            {
                try
                {
                    var asm = Assembly.LoadFrom(local);
                    Log.Line($"assembly={asm.FullName}; location={asm.Location}");
                    return asm;
                }
                catch (Exception second)
                {
                    Log.Line("assembly load fallback failed: " + Describe(second));
                }
            }

            Fail("load-assembly", "Vesper.dll is not loadable from the DesktopSmoke output: " + Describe(first));
            return null;
        }
    }

    private void CheckIsolation(Assembly vesper, string label)
    {
        var stateStore = vesper.GetType("Vesper.StateStore", false);
        if (stateStore == null)
        {
            Warn(label, "Vesper.StateStore not found; only VESPER_DATA_DIR env is verified");
            return;
        }

        try
        {
            var dirProp = stateStore.GetProperty("DataDirectory",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var actualDir = dirProp?.GetValue(null) as string;
            Check(label, actualDir != null && PathsEqual(actualDir, _isolatedDir),
                $"StateStore.DataDirectory={actualDir ?? "<null>"}; isolated={_isolatedDir}");

            var fileProp = stateStore.GetProperty("StateFile",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            var stateFile = fileProp?.GetValue(null) as string;
            if (stateFile != null)
            {
                Check("isolation-state-file", IsUnder(stateFile, _isolatedDir) && !IsUnder(stateFile, _ownerDataDir),
                    "StateFile=" + stateFile);
            }
        }
        catch (Exception ex)
        {
            Fail(label, Describe(ex));
        }
    }

    private Application? CreateVesperApplication(Assembly vesper)
    {
        var appType = vesper.GetType("Vesper.App", false);
        if (appType == null)
        {
            Fail("app-type", "Vesper.App not found");
            return null;
        }

        if (!typeof(Application).IsAssignableFrom(appType))
        {
            Fail("app-type", appType.FullName + " is not a WPF Application");
            return null;
        }

        var app = (Application?)Activator.CreateInstance(appType);
        if (app == null)
        {
            Fail("app-create", "Activator.CreateInstance returned null");
            return null;
        }

        var init = appType.GetMethod("InitializeComponent",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
        if (init == null)
            throw new MissingMethodException("Vesper.App.InitializeComponent()");

        // Loads App.xaml resources only; deliberately does NOT call App.Run(), so Vesper's own
        // OnStartup (which opens a hidden MainWindow and shows MessageBox on errors) is not used.
        init.Invoke(app, null);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // Defensive: App.OnStartup attaches a DispatcherUnhandledException handler that blocks in
        // MessageBox.Show. This harness never calls App.Run(), but make sure that handler can never
        // block automation if it was attached by any code path.
        DetachVesperErrorDialog(app, appType);

        app.DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        LoadFonts(app);
        Log.Line($"app_windows_after_init={app.Windows.Count} main_window={(app.MainWindow?.GetType().FullName ?? "<null>")}");
        return app;
    }

    private static void DetachVesperErrorDialog(Application app, Type appType)
    {
        try
        {
            var method = appType.GetMethod("OnDispatcherUnhandledException",
                BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(object), typeof(DispatcherUnhandledExceptionEventArgs) }, null);
            if (method == null)
                return;

            var handler = Delegate.CreateDelegate(typeof(DispatcherUnhandledExceptionEventHandler), app, method);
            if (handler is DispatcherUnhandledExceptionEventHandler typed)
                app.DispatcherUnhandledException -= typed;
        }
        catch (Exception ex)
        {
            Log.Line("detach_error_dialog_warning: " + Describe(ex));
        }
    }

    private void LoadFonts(Application app)
    {
        try
        {
            var directory = AppContext.BaseDirectory;
            if (!directory.EndsWith(Path.DirectorySeparatorChar))
                directory += Path.DirectorySeparatorChar;
            var baseUri = new Uri(directory, UriKind.Absolute);

            int loaded = 0;
            foreach (var (file, key, family) in new[]
                     {
                         ("Onest.ttf", "OnestFont", "Onest"),
                         ("Unbounded.ttf", "UnboundedFont", "Unbounded"),
                     })
            {
                var path = Path.Combine(directory, file);
                if (File.Exists(path))
                {
                    app.Resources[key] = new FontFamily(baseUri, "./#" + family);
                    loaded++;
                }
                else
                {
                    Warn("font-missing", path);
                }
            }

            Check("fonts-loaded", loaded == 2, $"{loaded}/2 font files present in {directory}");
        }
        catch (Exception ex)
        {
            Fail("fonts-load", Describe(ex));
        }
    }

    private void CheckApplication(Application app)
    {
        var resourceCount = 0;
        try { resourceCount = app.Resources.Count; } catch { }
        Check("app-resources", resourceCount > 0, $"count={resourceCount}; merged={app.Resources.MergedDictionaries.Count}");

        bool hasBrush = false;
        try { hasBrush = app.TryFindResource("InkBrush") is SolidColorBrush; } catch { }
        Check("app-resources-inkbrush", hasBrush, "App.xaml resource InkBrush resolved through Application.Current");

        Log.Line($"app_info resources={resourceCount} onest={app.TryFindResource("OnestFont")?.GetType().Name ?? "<null>"}");
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        lock (_traceGate)
            _dispatcherExceptions.Add(e.Exception);
        Log.Line("WPF_DISPATCHER_EXCEPTION " + e.Exception);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        Log.Line("DOMAIN_UNHANDLED_EXCEPTION " + (e.ExceptionObject?.ToString() ?? "<null>"));
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        lock (_traceGate)
            _taskExceptions.Add(e.Exception);
        e.SetObserved();
    }

    private int DispatcherExceptionCount()
    {
        lock (_traceGate)
            return _dispatcherExceptions.Count;
    }

    private int TaskExceptionCount()
    {
        lock (_traceGate)
            return _taskExceptions.Count;
    }

    // ---------------------------------------------------------------------
    // Player source validation
    // ---------------------------------------------------------------------

    private void RunPlayerSourceChecks(Assembly vesper)
    {
        Log.Line("--- player source validation (no local paths or file URIs) ---");
        var mediaType = vesper.GetType("Vesper.PlayerMedia", false);
        if (mediaType == null)
        {
            Fail("source-media-type", "Vesper.PlayerMedia not found");
            return;
        }

        var kindType = vesper.GetType("Vesper.PlayerSourceKind", false);
        if (kindType != null)
        {
            string[] names = Enum.GetNames(kindType);
            Check("source-kind-no-localfile", !names.Contains("LocalFile"),
                "kinds=" + string.Join(",", names));
        }

        Check("source-resolve-no-localfile-helper",
            mediaType.GetMethod("ResolveLocalFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) == null,
            "PlayerMedia.ResolveLocalFile must not exist");

        var resolve = mediaType.GetMethod("Resolve",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(string) },
            null);
        if (resolve == null)
        {
            Fail("source-resolve-method", "PlayerMedia.Resolve(string) not found");
            return;
        }

        (bool Valid, string Kind, string Error) Resolve(string url)
        {
            object? info = resolve.Invoke(null, new object?[] { url });
            if (info == null)
                return (false, "null", string.Empty);
            Type type = info.GetType();
            bool valid = (bool)(type.GetProperty("IsValid")?.GetValue(info) ?? false);
            string kind = type.GetProperty("Kind")?.GetValue(info)?.ToString() ?? string.Empty;
            string error = (string?)type.GetProperty("ErrorMessage")?.GetValue(info) ?? string.Empty;
            return (valid, kind, error);
        }

        string localPath = Path.Combine(_isolatedDir, "local-source.wav");
        try { File.WriteAllBytes(localPath, new byte[16]); } catch { }

        foreach ((string name, string value) in new[]
                 {
                     ("local-absolute-path", localPath),
                     ("local-relative-path", "media\\film.mp4"),
                     ("local-rooted-path", "/tmp/film.mp4"),
                     ("local-unc-path", "\\\\server\\share\\film.mp4"),
                     ("local-quoted-path", "\"" + localPath + "\""),
                 })
        {
            var result = Resolve(value);
            Check("source-reject-" + name, !result.Valid && result.Kind == "Invalid" && result.Error.Length > 0,
                $"value=\"{value}\" valid={result.Valid} kind={result.Kind} error=\"{result.Error}\"");
        }

        foreach ((string name, string value) in new[]
                 {
                     ("file-uri-existing", new Uri(localPath).AbsoluteUri),
                     ("file-uri-win-path", "file:///C:/Movies/film.mp4"),
                     ("file-uri-localhost", "file://localhost/C:/Movies/film.mp4"),
                     ("file-uri-unc", "file://server/share/film.mp4"),
                     ("file-uri-quoted", "\"file:///C:/Movies/film.mp4\""),
                 })
        {
            var result = Resolve(value);
            Check("source-reject-" + name, !result.Valid && result.Kind == "Invalid" && result.Error.Length > 0,
                $"value=\"{value}\" valid={result.Valid} kind={result.Kind} error=\"{result.Error}\"");
        }

        foreach ((string name, string value) in new[]
                 {
                     ("http-public", "http://example.org/film.mp4"),
                     ("ftp-uri", "ftp://example.org/film.mp4"),
                     ("invalid-uri", "https://?nohost"),
                     ("empty", "   "),
                 })
        {
            var result = Resolve(value);
            Check("source-reject-" + name, !result.Valid && result.Kind == "Invalid" && result.Error.Length > 0,
                $"value=\"{value}\" valid={result.Valid} kind={result.Kind} error=\"{result.Error}\"");
        }

        var httpsMp4 = Resolve("https://cdn.example.org/film.mp4");
        Check("source-accept-https-mp4", httpsMp4.Valid && httpsMp4.Kind == "Http",
            $"valid={httpsMp4.Valid} kind={httpsMp4.Kind}");

        var httpsHls = Resolve("https://cdn.example.org/master.m3u8?token=1");
        Check("source-accept-https-hls", httpsHls.Valid && httpsHls.Kind == "Hls",
            $"valid={httpsHls.Valid} kind={httpsHls.Kind}");

        var loopback = Resolve("http://127.0.0.1:45678/secret/stream.mp4");
        Check("source-accept-loopback-bridge", loopback.Valid && loopback.Kind == "LocalGateway",
            $"valid={loopback.Valid} kind={loopback.Kind}");
    }

    // ---------------------------------------------------------------------
    // MainWindow
    // ---------------------------------------------------------------------

    private void RunMainWindow(Assembly vesper)
    {
        Log.Line("--- main window ---");
        var windowType = vesper.GetType("Vesper.MainWindow", false);
        if (windowType == null)
        {
            Fail("mainwindow-type", "Vesper.MainWindow not found");
            return;
        }
        if (!typeof(Window).IsAssignableFrom(windowType))
        {
            Fail("mainwindow-type", windowType.FullName + " is not a Window");
            return;
        }

        Window? window;
        var createWatch = Stopwatch.StartNew();
        try
        {
            window = (Window?)Activator.CreateInstance(windowType);
        }
        catch (Exception ex)
        {
            Fail("mainwindow-create", Describe(ex));
            return;
        }
        createWatch.Stop();
        if (window == null)
        {
            Fail("mainwindow-create", "Activator.CreateInstance returned null");
            return;
        }
        Check("mainwindow-create", true, $"{windowType.FullName} in {createWatch.ElapsedMilliseconds}ms");

        bool loaded = false;
        bool closed = false;
        var loadWatch = new Stopwatch();
        window.Loaded += (_, _) =>
        {
            loaded = true;
            loadWatch.Stop();
        };
        window.Closed += (_, _) => closed = true;

        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.WindowState = WindowState.Normal;
        window.Left = -32000;
        window.Top = -32000;
        window.Width = 1280;
        window.Height = 800;

        try
        {
            loadWatch.Start();
            window.Show();
            Log.Line($"mainwindow_show windows_in_app={Application.Current?.Windows.Count} main_window_is_this={ReferenceEquals(Application.Current?.MainWindow, window)}");
            if (Application.Current != null)
                DetachVesperErrorDialog(Application.Current, Application.Current.GetType());
        }
        catch (Exception ex)
        {
            Fail("mainwindow-show", Describe(ex));
            return;
        }

        bool gotLoaded = PumpUntil(() => loaded || closed, TimeSpan.FromMilliseconds(12000));
        Check("mainwindow-loaded", gotLoaded && loaded,
            gotLoaded ? $"Loaded fired after {loadWatch.ElapsedMilliseconds}ms" : "Loaded event timeout (12s)");
        if (!gotLoaded || closed)
        {
            if (!loaded && closed)
                Fail("mainwindow-closed-early", "window closed before Loaded");
            return;
        }

        // Let async startup work begin, then wait for the loading overlay to settle (bounded).
        PumpFor(TimeSpan.FromMilliseconds(250));
        var loadingPanel = FindNamed<UIElement>(window, "LoadingPanel");
        if (loadingPanel != null)
        {
            var waitWatch = Stopwatch.StartNew();
            bool settled = PumpUntil(() => closed || loadingPanel.Visibility != Visibility.Visible,
                TimeSpan.FromMilliseconds(_opt.LoadWaitMs));
            if (settled && !closed)
            {
                Check("mainwindow-loading-settled", true,
                    $"LoadingPanel hidden after {waitWatch.ElapsedMilliseconds}ms");
            }
            else
            {
                var loadingText = FindNamed<TextBlock>(window, "LoadingText")?.Text ?? string.Empty;
                Warn("mainwindow-loading-settled",
                    $"LoadingPanel still visible after {waitWatch.ElapsedMilliseconds}ms; text=\"{loadingText}\"");
            }
        }
        else
        {
            Log.Line("mainwindow_loading_panel=not-found");
        }

        // Allow pending layout/render/poster work to run.
        PumpFor(TimeSpan.FromMilliseconds(700));
        try { window.UpdateLayout(); } catch (Exception ex) { Log.Line("mainwindow_update_layout_warning: " + ex.Message); }

        var homeGrid = FindNamed<ItemsControl>(window, "HomeGrid");
        int homeCards = homeGrid?.Items.Count ?? 0;
        var homeErrorPanel = FindNamed<UIElement>(window, "ErrorPanel");
        bool homeErrorVisible = homeErrorPanel != null && homeErrorPanel.Visibility == Visibility.Visible;
        string homeErrorTitle = FindNamed<TextBlock>(window, "ErrorTitle")?.Text ?? string.Empty;
        string homeErrorDetail = FindNamed<TextBlock>(window, "ErrorDetail")?.Text ?? string.Empty;
        string homeErrorState = homeErrorPanel?.Visibility.ToString() ?? "missing";
        Log.Line($"mainwindow_catalog cards={homeCards} error_panel={homeErrorState}" +
                 (homeErrorVisible ? $" error_title=\"{homeErrorTitle}\" error_detail=\"{homeErrorDetail}\"" : string.Empty));
        if (_opt.Strict)
        {
            Check("mainwindow-cold-catalog-strict", !closed && homeCards > 0 && !homeErrorVisible,
                $"cards={homeCards}; error_panel={homeErrorState}; loading_panel={loadingPanel?.Visibility.ToString() ?? "missing"}; error_title=\"{homeErrorTitle}\"");
        }

        string dataContextType = "<null>";
        try { dataContextType = window.DataContext?.GetType().FullName ?? "<null>"; } catch { }
        bool hasSource = false;
        try { hasSource = PresentationSource.FromVisual(window) != null; } catch { }
        int childCount = 0;
        try { childCount = VisualTreeHelper.GetChildrenCount(window); } catch { }
        Log.Line($"mainwindow_info type={window.GetType().FullName} title=\"{window.Title}\" visible={window.IsVisible} loaded={window.IsLoaded} presentation_source={hasSource} visual_children={childCount} data_context={dataContextType} min={window.MinWidth}x{window.MinHeight}");
        Check("mainwindow-visible", window.IsVisible && hasSource, $"IsVisible={window.IsVisible}; PresentationSource={hasSource}");

        CheckIsolation(vesper, "isolation-data-dir-after-load");
        LogStateStoreSummary(vesper);

        foreach (var (w, h) in new[] { (1280, 800), (1024, 680) })
        {
            if (closed)
            {
                Fail($"render-main-{w}x{h}", "window closed before rendering");
                break;
            }

            try
            {
                window.WindowState = WindowState.Normal;
                window.Width = w;
                window.Height = h;
                window.UpdateLayout();
                PumpFor(TimeSpan.FromMilliseconds(500));
                window.UpdateLayout();

                double actualW = window.ActualWidth;
                double actualH = window.ActualHeight;
                var areaBefore = PngRenderer.GetClientArea(window);
                string sizeDetail = $"requested={w}x{h}; window_actual={actualW:0.##}x{actualH:0.##}; {areaBefore.Describe()}";
                Log.Line($"CLIENT requested={w}x{h} window_actual={actualW:0.##}x{actualH:0.##} {areaBefore.Describe()}");

                if (Math.Abs(actualW - w) <= 1.0 && Math.Abs(actualH - h) <= 1.0)
                {
                    Check($"mainwindow-size-{w}x{h}", true, sizeDetail);
                }
                else
                {
                    var work = SystemParameters.WorkArea;
                    Warn($"mainwindow-size-{w}x{h}",
                        $"window was clamped/resized by OS or layout: {sizeDetail}; work_area={work.Width:0.##}x{work.Height:0.##}; rendering actual visible client area");
                }

                var pngPath = Path.Combine(_opt.OutputDir, $"main-{w}x{h}.png");
                var renderWatch = Stopwatch.StartNew();
                var stats = PngRenderer.RenderWindow(window, pngPath, out var area);
                renderWatch.Stop();

                Log.Line($"RENDER name=main-{w}x{h} path={stats.Path} size={stats.Width}x{stats.Height} bytes={stats.Bytes} colors={stats.Colors} luma_std={stats.LumaStd} luma=[{stats.LumaMin}..{stats.LumaMax}] transparent_pct={stats.TransparentPct} edge_transparent_pct={stats.EdgeTransparentPct} blank={stats.Blank} ms={renderWatch.ElapsedMilliseconds} {area.Describe()}");

                bool opaque = stats.TransparentPct <= 0.1 && stats.EdgeTransparentPct <= 0.1;
                bool pngOk = !stats.Blank && opaque &&
                             stats.Width == area.PixelWidth && stats.Height == area.PixelHeight &&
                             stats.Bytes > 4096 && File.Exists(pngPath);
                Check($"render-main-{w}x{h}", pngOk,
                    pngOk
                        ? $"{pngPath} ({stats.Width}x{stats.Height} client pixels, {stats.Bytes} bytes, opaque)"
                        : $"blank={stats.Blank}; colors={stats.Colors}; luma_std={stats.LumaStd}; transparent={stats.TransparentPct}%; edge_transparent={stats.EdgeTransparentPct}%; bitmap={stats.Width}x{stats.Height}; client={area.PixelWidth}x{area.PixelHeight} ({area.Source})");
            }
            catch (Exception ex)
            {
                Fail($"render-main-{w}x{h}", Describe(ex));
            }
        }

        RunFocusedDesktopChecks(vesper, window);

        int dispBeforeClose = DispatcherExceptionCount();
        Check("mainwindow-dispatcher-clean", dispBeforeClose == 0,
            $"{dispBeforeClose} unhandled dispatcher exception(s)");

        try
        {
            window.Close();
            bool didClose = PumpUntil(() => closed || !window.IsVisible, TimeSpan.FromMilliseconds(8000));
            PumpFor(TimeSpan.FromMilliseconds(400));
            Check("mainwindow-close", didClose && closed,
                didClose ? "Closed event fired" : "window did not close within 8s");
            Log.Line($"mainwindow_close closed_event={closed} visible={window.IsVisible}");
        }
        catch (Exception ex)
        {
            Fail("mainwindow-close", Describe(ex));
        }
    }

    // ---------------------------------------------------------------------
    // Focused desktop checks: torrent filter, download entry points, layout, stale state
    // ---------------------------------------------------------------------

    private void RunFocusedDesktopChecks(Assembly vesper, Window window)
    {
        Log.Line("--- focused checks: filter / downloads / layout / stale state ---");
        try
        {
            RunTorrentFilterChecks(vesper, window);
        }
        catch (Exception ex)
        {
            Fail("filter-checks", Describe(ex));
        }

        try
        {
            RunTorrentDialogDownloadChecks(vesper);
        }
        catch (Exception ex)
        {
            Fail("torrent-dialog-checks", Describe(ex));
        }

        try
        {
            RunStaleSelectionChecks(vesper, window);
        }
        catch (Exception ex)
        {
            Fail("stale-checks", Describe(ex));
        }

        try
        {
            RunCinemaResolveChecks(vesper, window);
        }
        catch (Exception ex)
        {
            Fail("cinema-resolve-checks", Describe(ex));
        }

        try
        {
            RunDownloadAndLayoutChecks(vesper, window);
        }
        catch (Exception ex)
        {
            Fail("layout-checks", Describe(ex));
        }
    }

    private void RunTorrentFilterChecks(Assembly vesper, Window window)
    {
        var checkBox = FindNamed<CheckBox>(window, "HideZeroSeedersCheckBox");
        var countText = FindNamed<TextBlock>(window, "TorrentCountText");
        var resultsPanel = FindNamed<UIElement>(window, "TorrentResultsPanel");
        var filteredPanel = FindNamed<UIElement>(window, "TorrentFilteredEmptyPanel");
        var listScroll = FindNamed<UIElement>(window, "TorrentListScroll");
        var showAllButton = FindNamed<Button>(window, "ShowAllTorrentsButton");
        if (checkBox == null || countText == null || resultsPanel == null || filteredPanel == null || listScroll == null || showAllButton == null)
        {
            Fail("torrent-filter-controls", "HideZeroSeedersCheckBox / TorrentCountText / TorrentFilteredEmptyPanel / TorrentListScroll / ShowAllTorrentsButton missing");
            return;
        }

        Check("torrent-filter-default-checked",
            checkBox.IsChecked == true && checkBox.IsEnabled && checkBox.Visibility == Visibility.Visible,
            $"IsChecked={checkBox.IsChecked}; Content=\"{checkBox.Content}\"; Checked default expected");
        Check("torrent-filter-accessible",
            (checkBox.Content as string) == "Скрыть без сидов"
            && AutomationProperties.GetName(checkBox) == "Скрыть без сидов",
            $"Content=\"{checkBox.Content}\"; Name=\"{AutomationProperties.GetName(checkBox)}\"");

        var resultsField = FindField(window.GetType(), "_torrentResults");
        var rowsField = FindField(window.GetType(), "_torrentRows");
        var detailFilmField = FindField(window.GetType(), "_detailFilm");
        var sourceTabField = FindField(window.GetType(), "_currentSourceTab");
        var engagedField = FindField(window.GetType(), "_torrentsEngaged");
        var searchGenField = FindField(window.GetType(), "_torrentSearchGeneration");
        var hideField = FindField(window.GetType(), "_hideZeroSeeders");
        if (resultsField == null || rowsField == null || detailFilmField == null)
        {
            Fail("torrent-filter-fields", "_torrentResults/_torrentRows/_detailFilm not found");
            return;
        }

        object? oldFilm = detailFilmField.GetValue(window);
        object? oldTab = sourceTabField?.GetValue(window);
        object? oldEngaged = engagedField?.GetValue(window);
        object? oldHide = hideField?.GetValue(window);
        object? oldResultsVisibility = resultsPanel.Visibility;
        object? oldCheck = checkBox.IsChecked;

        try
        {
            var film = CreateVesper(vesper, "Film", "test-filter-film", "Фильтр", "", 2024, true, false, "", "", "", 7.1, 2, 1, 0, 0);
            detailFilmField.SetValue(window, film);
            sourceTabField?.SetValue(window, "torrents");
            engagedField?.SetValue(window, true);
            resultsPanel.Visibility = Visibility.Visible;

            var results = (IList)resultsField.GetValue(window)!;
            var rows = (IList)rowsField.GetValue(window)!;

            void Fill(params int[] seeds)
            {
                results.Clear();
                rows.Clear();
                for (int i = 0; i < seeds.Length; i++)
                {
                    var choice = CreateVesper(vesper, "TorrentChoice", "t" + i, $"Раздача {seeds[i]}", "Студия", 1080, seeds[i]);
                    var row = CreateVesper(vesper, "TorrentRowVm", choice);
                    results.Add(row);
                }
            }

            int[] RowSeeds()
            {
                var values = new List<int>();
                foreach (var row in rows)
                {
                    var choice = row!.GetType().GetProperty("Choice")!.GetValue(row);
                    values.Add((int)choice!.GetType().GetProperty("Seeds")!.GetValue(choice)!);
                }
                return values.ToArray();
            }

            int searchGenBefore = searchGenField == null ? 0 : (int)searchGenField.GetValue(window)!;

            Fill(0, 12, -1);
            InvokePrivate(window, "ApplyTorrentFilter");
            var filteredSeeds = RowSeeds();
            Check("torrent-filter-excludes-only-zero",
                filteredSeeds.Length == 2 && filteredSeeds.Contains(12) && filteredSeeds.Contains(-1) && !filteredSeeds.Contains(0),
                "filtered=" + string.Join(",", filteredSeeds));
            Check("torrent-filter-count-filtered",
                countText.Text.Contains("2") && countText.Text.Contains("3"),
                $"count=\"{countText.Text}\"");

            checkBox.IsChecked = false;
            DoEvents();
            var allSeeds = RowSeeds();
            Check("torrent-filter-toggle-off-shows-all",
                allSeeds.Length == 3 && allSeeds.Contains(0) && allSeeds.Contains(12) && allSeeds.Contains(-1) && countText.Text.Contains("3"),
                "rows=" + string.Join(",", allSeeds) + $"; count=\"{countText.Text}\"");
            int searchGenAfter = searchGenField == null ? 0 : (int)searchGenField.GetValue(window)!;
            Check("torrent-filter-refilter-without-requery",
                searchGenAfter == searchGenBefore,
                $"searchGeneration={searchGenBefore}->{searchGenAfter}");

            checkBox.IsChecked = true;
            DoEvents();
            Check("torrent-filter-toggle-on-refilters", RowSeeds().Length == 2, "rows=" + string.Join(",", RowSeeds()));

            Fill(0, 0);
            InvokePrivate(window, "ApplyTorrentFilter");
            Check("torrent-filter-all-hidden-keeps-toggle",
                rows.Count == 0
                && resultsPanel.Visibility == Visibility.Visible
                && filteredPanel.Visibility == Visibility.Visible
                && listScroll.Visibility == Visibility.Collapsed
                && checkBox.Visibility == Visibility.Visible
                && checkBox.IsEnabled
                && countText.Text.Contains("0") && countText.Text.Contains("2"),
                $"rows={rows.Count}; results={resultsPanel.Visibility}; empty={filteredPanel.Visibility}; toggle={checkBox.Visibility}/{checkBox.IsEnabled}; count=\"{countText.Text}\"");

            showAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DoEvents();
            Check("torrent-filter-show-all-button",
                checkBox.IsChecked == false && RowSeeds().Length == 2 && filteredPanel.Visibility == Visibility.Collapsed,
                $"checked={checkBox.IsChecked}; rows={RowSeeds().Length}; empty={filteredPanel.Visibility}");

            checkBox.IsChecked = true;
            DoEvents();
            Fill(0, 7);
            InvokePrivate(window, "ApplyTorrentFilter");
            checkBox.IsChecked = false;
            DoEvents();
            Fill(0, 4);
            InvokePrivate(window, "ApplyTorrentFilter");
            Check("torrent-filter-setting-persists-new-search",
                checkBox.IsChecked == false && RowSeeds().Length == 2,
                $"checked={checkBox.IsChecked}; rows={string.Join(",", RowSeeds())}");
            checkBox.IsChecked = true;
            DoEvents();
            Check("torrent-filter-returns-on-new-search",
                RowSeeds().Length == 1 && RowSeeds()[0] == 4,
                "rows=" + string.Join(",", RowSeeds()));
        }
        finally
        {
            checkBox.IsChecked = oldCheck is bool b ? b : true;
            if (hideField != null && oldHide != null)
                hideField.SetValue(window, oldHide);
            resultsPanel.Visibility = oldResultsVisibility is Visibility v ? v : Visibility.Collapsed;
            filteredPanel.Visibility = Visibility.Collapsed;
            listScroll.Visibility = Visibility.Visible;
            InvokePrivate(window, "ClearTorrentResults");
            detailFilmField.SetValue(window, oldFilm);
            if (sourceTabField != null)
                sourceTabField.SetValue(window, oldTab);
            if (engagedField != null)
                engagedField.SetValue(window, oldEngaged);
        }
    }

    private void RunTorrentDialogDownloadChecks(Assembly vesper)
    {
        var dialogType = vesper.GetType("Vesper.TorrentVideoDialog", false);
        var choiceType = vesper.GetType("Vesper.TorrentVideoChoice", false);
        if (dialogType == null || choiceType == null)
        {
            Fail("torrent-dialog-types", "TorrentVideoDialog or TorrentVideoChoice not found");
            return;
        }

        var ctor = dialogType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(c =>
            {
                var p = c.GetParameters();
                return p.Length == 5
                    && p[0].ParameterType == typeof(string)
                    && p[1].ParameterType == typeof(string)
                    && p[2].ParameterType.IsGenericType
                    && p[3].ParameterType == typeof(CancellationToken)
                    && p[4].ParameterType == typeof(bool);
            });
        Check("torrent-dialog-optional-for-download",
            ctor != null && ctor.GetParameters()[4].HasDefaultValue && Equals(ctor.GetParameters()[4].DefaultValue, false),
            ctor == null ? "constructor (title, episode, files, ct, bool forDownload=false) not found" : "last bool parameter defaults to false");
        if (ctor == null)
            return;

        var listType = typeof(List<>).MakeGenericType(choiceType);
        var files = (IList)Activator.CreateInstance(listType)!;
        files.Add(CreateVesper(vesper, "TorrentVideoChoice", 0, "Film.2020.1080p.mkv", 123456789L));
        files.Add(CreateVesper(vesper, "TorrentVideoChoice", 1, "Sample.mkv", 1024L));

        object? playDialog = null;
        object? downloadDialog = null;
        try
        {
            playDialog = ctor.Invoke(new object?[] { "Фильм", "Фильм", files, CancellationToken.None, false });
            downloadDialog = ctor.Invoke(new object?[] { "Фильм", "Фильм", files, CancellationToken.None, true });

            var playConfirm = FindNamed<Button>((FrameworkElement)playDialog, "ConfirmButton");
            var playHint = FindNamed<TextBlock>((FrameworkElement)playDialog, "ShortcutHintText");
            var downloadConfirm = FindNamed<Button>((FrameworkElement)downloadDialog, "ConfirmButton");
            var downloadHint = FindNamed<TextBlock>((FrameworkElement)downloadDialog, "ShortcutHintText");
            var forDownloadProp = dialogType.GetProperty("ForDownload", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

            Check("torrent-dialog-play-label-kept",
                (playConfirm?.Content as string) == "Смотреть"
                && (playHint?.Text ?? string.Empty).Contains("смотреть")
                && Equals(forDownloadProp?.GetValue(playDialog), false),
                $"confirm=\"{playConfirm?.Content}\"; hint=\"{playHint?.Text}\"");
            Check("torrent-dialog-download-label",
                (downloadConfirm?.Content as string) == "Скачать"
                && AutomationProperties.GetName(downloadConfirm) == "Скачать"
                && (downloadHint?.Text ?? string.Empty).Contains("скачать")
                && Equals(forDownloadProp?.GetValue(downloadDialog), true),
                $"confirm=\"{downloadConfirm?.Content}\"; name=\"{AutomationProperties.GetName(downloadConfirm)}\"; hint=\"{downloadHint?.Text}\"");
        }
        finally
        {
            foreach (var dialog in new[] { playDialog, downloadDialog })
            {
                if (dialog is Window w)
                {
                    try { w.Close(); } catch { }
                }
            }
        }
    }

    private void RunStaleSelectionChecks(Assembly vesper, Window window)
    {
        var film = CreateVesper(vesper, "Film", "test-stale-film", "Сериал", "", 2023, true, false, "", "", "", 8.0, 4, 1, 0, 0);
        var otherFilm = CreateVesper(vesper, "Film", "test-other-film", "Другой", "", 2023, true, false, "", "", "", 8.0, 4, 1, 0, 0);
        var movie = CreateVesper(vesper, "Film", "test-movie", "Фильм", "", 2023, false, false, "", "", "", 8.0, 0, 1, 0, 0);

        var names = new[]
        {
            "_detailFilm", "_detailClosing", "_isClosing", "_currentSourceTab", "_selectedSeason",
            "_selectedEpisode", "_detailOpenVersion", "_sourceTabVersion", "_selectionRevision",
            "_resolveGeneration", "_resolveCts",
        };
        var saved = new Dictionary<string, object?>();
        foreach (var name in names)
        {
            var field = FindField(window.GetType(), name);
            if (field == null)
            {
                Fail("stale-field-" + name, "field not found");
                return;
            }
            saved[name] = field.GetValue(window);
        }

        object? Set(string name, object? value)
        {
            var field = FindField(window.GetType(), name)!;
            var previous = field.GetValue(window);
            field.SetValue(window, value);
            return previous;
        }

        try
        {
            using var cts = new CancellationTokenSource();
            Set("_detailFilm", film);
            Set("_detailClosing", false);
            Set("_isClosing", false);
            Set("_currentSourceTab", "online");
            Set("_selectedSeason", 2);
            Set("_selectedEpisode", 5);
            Set("_detailOpenVersion", 7);
            Set("_sourceTabVersion", 3);
            Set("_selectionRevision", 4);
            Set("_resolveGeneration", 11);
            Set("_resolveCts", cts);

            var currentMethod = window.GetType().GetMethod("IsCinemaOnlineCurrent",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Check("stale-validator-method", currentMethod != null, currentMethod == null ? "IsCinemaOnlineCurrent not found" : "found");
            if (currentMethod == null)
                return;

            bool Current() => (bool)(currentMethod.Invoke(window,
                new object?[] { film, 2, 5, 7, 4, 11, cts }) ?? false);

            Check("stale-current-valid", Current(), "matching film/season/episode/versions accepted");

            Set("_selectedSeason", 3);
            Check("stale-season-rejected", !Current(), "season change rejected");
            Set("_selectedSeason", 2);

            Set("_selectedEpisode", 6);
            Check("stale-episode-rejected", !Current(), "episode change rejected");
            Set("_selectedEpisode", 5);

            Set("_currentSourceTab", "torrents");
            Check("provider-load-across-tabs", Current(), "the same episode can load behind another tab");
            Set("_currentSourceTab", "online");

            Set("_detailOpenVersion", 8);
            Check("stale-reopen-navigation-rejected", !Current(), "detail reopen rejected");
            Set("_detailOpenVersion", 7);

            Set("_sourceTabVersion", 4);
            Check("provider-load-return-to-tab", Current(), "returning to providers reuses the pending request");
            Set("_sourceTabVersion", 3);

            Set("_selectionRevision", 5);
            Check("stale-selection-revision-rejected", !Current(), "selection revision change rejected");
            Set("_selectionRevision", 4);

            Set("_resolveGeneration", 12);
            Check("stale-resolve-generation-rejected", !Current(), "resolve generation change rejected");
            Set("_resolveGeneration", 11);

            Set("_detailFilm", otherFilm);
            Check("stale-other-film-rejected", !Current(), "another film rejected");
            Set("_detailFilm", film);

            using (var otherCts = new CancellationTokenSource())
            {
                Set("_resolveCts", otherCts);
                Check("stale-replaced-request-rejected", !Current(), "replaced cancellation source rejected");
                Set("_resolveCts", cts);
            }

            cts.Cancel();
            Check("stale-cancelled-request-rejected", !Current(), "cancelled token rejected");
            Set("_resolveCts", cts);

            var selectionMethod = window.GetType().GetMethod("IsCurrentSelection", BindingFlags.Instance | BindingFlags.NonPublic);
            bool Selection(object f, int s, int e) =>
                selectionMethod != null && (bool)(selectionMethod.Invoke(window, new object?[] { f, s, e }) ?? false);
            Set("_detailFilm", film);
            Set("_selectedSeason", 2);
            Set("_selectedEpisode", 5);
            Check("stale-series-selection-matches",
                Selection(film, 2, 5) && !Selection(film, 3, 5) && !Selection(film, 2, 4) && !Selection(otherFilm, 2, 5),
                "series season/episode/identity checked");
            Set("_detailFilm", movie);
            Set("_selectedSeason", 0);
            Set("_selectedEpisode", 0);
            Check("stale-movie-selection-matches",
                Selection(movie, 0, 0) && !Selection(movie, 1, 0) && !Selection(movie, 0, 1),
                "movie selection must stay 0/0");

            // A stale option click/download must not start playback or pass validation.
            var stream = CreateStreamOption(vesper.GetType("Vesper.StreamOption", true)!, "Старая озвучка", "https://media.example.org/old.mp4");
            Set("_detailFilm", movie);
            Set("_selectedSeason", 0);
            Set("_selectedEpisode", 0);
            Set("_detailClosing", false);
            Set("_isClosing", false);
            var onlineField = FindField(window.GetType(), "_onlineOptions");
            if (onlineField?.GetValue(window) is IList options)
                options.Clear();
            var playTask = window.GetType().GetMethod("PlayOnlineAsync", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.Invoke(window, new object?[] { movie, stream }) as Task;
            DoEvents();
            Check("stale-online-option-not-played",
                playTask != null && playTask.IsCompleted,
                playTask == null ? "PlayOnlineAsync not found" : $"task status={playTask.Status}");
        }
        finally
        {
            foreach (var name in names)
            {
                if (saved.TryGetValue(name, out var value))
                    FindField(window.GetType(), name)?.SetValue(window, value);
            }
        }
    }

    private static object? _pageOverrideValue;
    private static object? _probeOverrideValue;
    private static object? _discoveryOverrideValue;
    private static Task? _pageOverrideTask;
    private static Task? _discoveryOverrideTask;

    private static Task<T> OverrideStringValue<T>(string _ , CancellationToken __)
        => Task.FromResult((T)_pageOverrideValue!);

    private static Task<T> TimedOutPage<T>(string _, CancellationToken __)
        => Task.FromException<T>(new TaskCanceledException("private-address", new TimeoutException()));

    private static Task<T> PendingStringValue<T>(string _, CancellationToken ct)
        => ((Task<T>)_pageOverrideTask!).WaitAsync(ct);

    private static Task<T> OverrideUriValue<T>(Uri _, CancellationToken __)
        => Task.FromResult((T)_probeOverrideValue!);

    private static Task<TResult> OverrideDiscoveryValue<TResult, TArg>(TArg _, CancellationToken __)
        => Task.FromResult((TResult)_discoveryOverrideValue!);

    private static Task<TResult> PendingDiscoveryValue<TResult, TArg>(TArg _, CancellationToken ct)
        => ((Task<TResult>)_discoveryOverrideTask!).WaitAsync(ct);

    private static object CreateTaskCompletionSource(Type resultType, out Task task)
    {
        var tcsType = typeof(TaskCompletionSource<>).MakeGenericType(resultType);
        var tcs = Activator.CreateInstance(tcsType, new object[] { TaskCreationOptions.RunContinuationsAsynchronously })!;
        task = (Task)tcsType.GetProperty("Task")!.GetValue(tcs)!;
        return tcs;
    }

    private static void SetTaskCompletionSourceResult(object tcs, object? result)
    {
        tcs.GetType().GetMethod("SetResult")!.Invoke(tcs, new[] { result });
    }

    private static Delegate CreateOverrideDelegate(PropertyInfo property, string methodName, params Type[] genericArguments)
    {
        var method = typeof(SmokeRunner)
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(genericArguments);
        return Delegate.CreateDelegate(property.PropertyType, method);
    }

    private void RunCinemaResolveChecks(Assembly vesper, Window window)
    {
        var cinemaType = vesper.GetType("Vesper.CinemaPlayback", false);
        if (cinemaType == null)
        {
            Fail("cinema-resolve-type", "Vesper.CinemaPlayback not found");
            return;
        }

        var pageProp = cinemaType.GetProperty("PageFetchOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var probeProp = cinemaType.GetProperty("MediaProbeOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var discoveryProp = cinemaType.GetProperty("OptionsDiscoveryOverride", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var legalField = cinemaType.GetField("LegalUnavailableMessage", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var resetCache = cinemaType.GetMethod("ResetPrepareCacheForTests", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var streamType = vesper.GetType("Vesper.StreamOption", true);
        if (pageProp == null || probeProp == null || discoveryProp == null || streamType == null)
        {
            Fail("cinema-resolve-hooks", "ResolveOptionsAsync test overrides not found");
            return;
        }

        var pageResponseType = pageProp.PropertyType.GetGenericArguments()[2].GetGenericArguments()[0];
        var probeTaskType = probeProp.PropertyType.GetGenericArguments()[2];
        var probeStatusType = probeTaskType.GetGenericArguments()[0];
        var discoveryTaskType = discoveryProp.PropertyType.GetGenericArguments()[2];
        var discoveryResultType = discoveryTaskType.GetGenericArguments()[0];
        var preparationType = discoveryProp.PropertyType.GetGenericArguments()[0];
        const string pageHtml = "{\"is_trailer\":false,\"kp_id\":424242,\"slug\":\"qa-series\",\"currentSeasonSlug\":\"1\",\"currentEpisodeSlug\":\"1\",\"duration_ms\":2700000}";

        object PageResponse(int status, string body) => CreateVesper(vesper, "CinemaPlayback+CinemaPageResponse", status, body);
        Delegate pageDelegate(string method) => CreateOverrideDelegate(pageProp, method, pageResponseType);
        Delegate probeDelegate() => CreateOverrideDelegate(probeProp, nameof(OverrideUriValue), probeStatusType);
        Delegate discoveryDelegate(string method) => CreateOverrideDelegate(discoveryProp, method, discoveryResultType, preparationType);

        var saved = new Dictionary<string, object?>();
        var names = new[]
        {
            "_detailFilm", "_detailClosing", "_isClosing", "_currentSourceTab", "_selectedSeason",
            "_selectedEpisode", "_detailOpenVersion", "_sourceTabVersion", "_selectionRevision",
        };
        foreach (var name in names)
        {
            var field = FindField(window.GetType(), name);
            if (field == null)
            {
                Fail("cinema-resolve-field-" + name, "field not found");
                return;
            }
            saved[name] = field.GetValue(window);
        }

        var detailFilmField = FindField(window.GetType(), "_detailFilm")!;
        var selectedSeasonField = FindField(window.GetType(), "_selectedSeason")!;
        var selectedEpisodeField = FindField(window.GetType(), "_selectedEpisode")!;
        var sourceTabField = FindField(window.GetType(), "_currentSourceTab")!;
        var onlineOptionsField = FindField(window.GetType(), "_onlineOptions")!;
        var onlineRowsField = FindField(window.GetType(), "_onlineRows")!;
        var detailOverlay = FindNamed<UIElement>(window, "DetailOverlay");
        var optionsCard = FindNamed<UIElement>(window, "DetailSourceOptionsCard");
        var onlinePanel = FindNamed<UIElement>(window, "OnlinePanel");
        var errorPanel = FindNamed<UIElement>(window, "OnlineErrorPanel");
        var contentPanel = FindNamed<UIElement>(window, "OnlineContentPanel");
        var loadingPanel = FindNamed<UIElement>(window, "OnlineLoadingPanel");
        var emptyPanel = FindNamed<UIElement>(window, "OnlineEmptyPanel");
        var errorTitle = FindNamed<TextBlock>(window, "OnlineErrorTitle");
        var errorHint = FindNamed<TextBlock>(window, "OnlineErrorHint");
        var qualityButton = FindNamed<Button>(window, "QualityVoiceButton");
        var voiceSection = FindNamed<UIElement>(window, "VoiceFilterSection");
        var qualitySection = FindNamed<UIElement>(window, "QualityFilterSection");

        try
        {
            var film = CreateVesper(vesper, "Film", "zona/tvseries/qa-series", "QA Сериал", "", 2024, true, false, "", "", "", 7.0, 2, 1, 0, 0);
            detailFilmField.SetValue(window, film);
            FindField(window.GetType(), "_detailClosing")?.SetValue(window, false);
            FindField(window.GetType(), "_isClosing")?.SetValue(window, false);
            sourceTabField.SetValue(window, "torrents");
            selectedSeasonField.SetValue(window, 1);
            selectedEpisodeField.SetValue(window, 1);
            var openField = FindField(window.GetType(), "_detailOpenVersion")!;
            openField.SetValue(window, (int)openField.GetValue(window)! + 1);
            InvokePrivate(window, "ResetOnlineUi");
            InvokePrivate(window, "SwitchSourcePanel", "online");
            if (detailOverlay != null) detailOverlay.Visibility = Visibility.Visible;
            if (optionsCard != null) optionsCard.Visibility = Visibility.Visible;

            var options = Array.CreateInstance(streamType, 2);
            options.SetValue(CreateVesper(vesper, "StreamOption", "Дубляж", "https://cdn.example.org/film-1080.mp4", 1080, "Кириллица"), 0);
            options.SetValue(CreateVesper(vesper, "StreamOption", "Оригинал", "https://media.vesper-cdn.net/drm/film-720.mp4?token=qa-secret-720", 720, "Original"), 1);

            // Success path: both options kept, filters built, content visible.
            _pageOverrideValue = PageResponse(200, pageHtml);
            _probeOverrideValue = Enum.Parse(probeStatusType, "Ok");
            _discoveryOverrideValue = options;
            pageProp.SetValue(null, pageDelegate(nameof(OverrideStringValue)));
            probeProp.SetValue(null, probeDelegate());
            discoveryProp.SetValue(null, discoveryDelegate(nameof(OverrideDiscoveryValue)));
            resetCache?.Invoke(null, null);

            var successTask = InvokePrivate(window, "LoadCinemaOnlineOptionsAsync") as Task;
            bool successDone = successTask != null && PumpUntil(() => successTask.IsCompleted, TimeSpan.FromSeconds(5));
            DoEvents();
            if (successTask?.IsFaulted == true) successTask.GetAwaiter().GetResult();
            var optsList = onlineOptionsField.GetValue(window) as IList;
            var optsRows = onlineRowsField.GetValue(window) as IList;
            Check("cinema-resolve-success-options",
                successDone && optsList?.Count == 2 && optsRows?.Count == 2
                && contentPanel?.Visibility == Visibility.Visible
                && errorPanel?.Visibility == Visibility.Collapsed
                && loadingPanel?.Visibility == Visibility.Collapsed
                && voiceSection?.Visibility == Visibility.Visible
                && qualitySection?.Visibility == Visibility.Visible
                && qualityButton?.IsEnabled == true,
                successDone
                    ? $"status={successTask!.Status}; options={optsList?.Count}; rows={optsRows?.Count}; content={contentPanel?.Visibility}; voice={voiceSection?.Visibility}; quality={qualitySection?.Visibility}"
                    : $"task not completed in time status={successTask?.Status.ToString() ?? "<null>"}; loading={loadingPanel?.Visibility}");

            // Selecting a non-default displayed variant uses it for the chosen action, with no
            // network requests (URLs are rejected or answered by overrides) and no persisted URL.
            var downloadManager = FindField(window.GetType(), "_downloadManager")?.GetValue(window);
            var downloadItems = downloadManager?.GetType()
                .GetProperty("Items", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(downloadManager) as IList;
            bool selectedOk = false;
            string selectedDetail = "DownloadManager.Items not readable";
            bool notPersistedOk = false;
            string notPersistedDetail = "selection not run";
            if (downloadItems != null && optsRows != null && optsRows.Count >= 2)
            {
                var chosenRow = optsRows[1]!;
                string rowLabel = chosenRow.GetType().GetProperty("Label")?.GetValue(chosenRow) as string ?? string.Empty;
                string rowSecondary = chosenRow.GetType().GetProperty("Secondary")?.GetValue(chosenRow) as string ?? string.Empty;
                int beforeCount = downloadItems.Count;
                InvokePrivate(window, "OnlineDownload_Click", new Button { DataContext = chosenRow }, new RoutedEventArgs());
                object? added = downloadItems.Count == beforeCount + 1 ? downloadItems[downloadItems.Count - 1] : null;
                CloseDownloadsWindowsForShutdown();
                bool terminal = false;
                if (added != null)
                {
                    object item = added;
                    terminal = PumpUntil(() =>
                    {
                        DoEvents();
                        bool active = (bool)(item.GetType()
                            .GetProperty("IsActive", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                            ?.GetValue(item) ?? false);
                        return !active;
                    }, TimeSpan.FromSeconds(5));
                }
                string addedTitle = added?.GetType().GetProperty("Title")?.GetValue(added) as string ?? string.Empty;
                string addedSubtitle = added?.GetType().GetProperty("Subtitle")?.GetValue(added) as string ?? string.Empty;
                string addedStatus = added?.GetType().GetProperty("StatusText")?.GetValue(added) as string ?? string.Empty;
                selectedOk = added != null && terminal
                    && rowLabel == "Оригинал"
                    && rowSecondary.Contains("720p") && rowSecondary.Contains("Original")
                    && addedTitle.Contains("QA Сериал")
                    && addedSubtitle.Contains("720p") && addedSubtitle.Contains("Original")
                    && !addedSubtitle.Contains("1080p") && !addedSubtitle.Contains("Кириллица")
                    && addedStatus.Contains("Этот источник защищён или не поддерживается для загрузки");
                selectedDetail = $"row=\"{rowLabel}\"/\"{rowSecondary}\"; title=\"{addedTitle}\"; subtitle=\"{addedSubtitle}\"; status=\"{addedStatus}\"; terminal={terminal}";

                var persistedFiles = new List<string>();
                bool choiceFileExists = File.Exists(Path.Combine(_isolatedDir, "online-choice.json"));
                try
                {
                    foreach (var file in Directory.EnumerateFiles(_isolatedDir, "*", SearchOption.AllDirectories))
                    {
                        string name = Path.GetFileName(file);
                        if (name.StartsWith("online-choice", StringComparison.OrdinalIgnoreCase))
                        {
                            persistedFiles.Add(name);
                            continue;
                        }
                        string ext = Path.GetExtension(file).ToLowerInvariant();
                        if (ext is not (".json" or ".txt" or ".log" or ".xml" or ".config")) continue;
                        string text = File.ReadAllText(file);
                        if (text.Contains("qa-secret-720", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("film-720", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("vesper-cdn", StringComparison.OrdinalIgnoreCase))
                            persistedFiles.Add(name);
                    }
                }
                catch (Exception ex)
                {
                    persistedFiles.Add("scan-error:" + ex.Message);
                }
                notPersistedOk = !choiceFileExists && persistedFiles.Count == 0;
                notPersistedDetail = $"online-choice={choiceFileExists}; matches=[{string.Join(", ", persistedFiles)}]";
            }
            Check("cinema-select-nondefault-variant", selectedOk, selectedDetail);
            Check("cinema-choice-url-not-persisted", notPersistedOk, notPersistedDetail);

            // A stale row from the previous list is ignored even when an equal option exists now.
            bool staleRowOk = false;
            string staleRowDetail = "download items not readable";
            if (downloadItems != null && optsRows != null && optsRows.Count >= 2)
            {
                var staleRow = optsRows[0]!;
                InvokePrivate(window, "ResetOnlineUi");
                var reloadTask = InvokePrivate(window, "LoadCinemaOnlineOptionsAsync") as Task;
                bool reloadDone = reloadTask != null && PumpUntil(() => reloadTask.IsCompleted, TimeSpan.FromSeconds(5));
                DoEvents();
                var freshRows = onlineRowsField.GetValue(window) as IList;
                int beforeStale = downloadItems.Count;
                InvokePrivate(window, "OnlineDownload_Click", new Button { DataContext = staleRow }, new RoutedEventArgs());
                DoEvents();
                staleRowOk = reloadDone && freshRows?.Count == 2
                    && !ReferenceEquals(freshRows[0], staleRow)
                    && downloadItems.Count == beforeStale;
                staleRowDetail = $"reload={reloadDone}; freshRows={freshRows?.Count}; before={beforeStale}; after={downloadItems.Count}";
                CloseDownloadsWindowsForShutdown();
            }
            Check("cinema-stale-displayed-row-ignored", staleRowOk, staleRowDetail);

            resetCache?.Invoke(null, null);
            pageProp.SetValue(null, pageDelegate(nameof(TimedOutPage)));
            InvokePrivate(window, "ResetOnlineUi");
            // Dispatch the click as WPF does, so the retry delay resumes on the UI thread.
            var timeoutClick = window.Dispatcher.InvokeAsync(() =>
                qualityButton!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
            bool timeoutDone = PumpUntil(() => timeoutClick.Task.IsCompletedSuccessfully
                && errorPanel?.Visibility == Visibility.Visible, TimeSpan.FromSeconds(5));
            DoEvents();
            Check("cinema-resolve-server-timeout-hint",
                timeoutDone && errorPanel?.Visibility == Visibility.Visible
                && errorHint?.Visibility == Visibility.Visible && errorHint.Text.Contains("не ответил")
                && !errorHint.Text.Contains("интернет") && !errorHint.Text.Contains("private-address")
                && qualityButton?.IsEnabled == true && loadingPanel?.Visibility == Visibility.Collapsed,
                $"done={timeoutDone}; error={errorPanel?.Visibility}; hint={errorHint?.Text}; loading={loadingPanel?.Visibility}");
            pageProp.SetValue(null, pageDelegate(nameof(OverrideStringValue)));

            // 451 legal error: clear legal message, retry stays available, no Zona/IP text.
            resetCache?.Invoke(null, null);
            _pageOverrideValue = PageResponse(451, string.Empty);
            InvokePrivate(window, "ResetOnlineUi");
            var legalTask = InvokePrivate(window, "LoadCinemaOnlineOptionsAsync") as Task;
            bool legalDone = legalTask != null && PumpUntil(() => legalTask.IsCompleted, TimeSpan.FromSeconds(5));
            DoEvents();
            string legalMessage = legalField?.GetValue(null) as string ?? string.Empty;
            string panelText = onlinePanel == null ? string.Empty : VisualText(onlinePanel);
            bool noZonaOrIp = panelText.IndexOf("zona", StringComparison.OrdinalIgnoreCase) < 0
                && !System.Text.RegularExpressions.Regex.IsMatch(panelText, @"\b\d{1,3}(?:\.\d{1,3}){3}\b");
            Check("cinema-resolve-451-legal-message",
                legalDone && errorPanel?.Visibility == Visibility.Visible
                && errorTitle?.Text == legalMessage && legalMessage.Length > 0
                && errorHint?.Visibility == Visibility.Collapsed
                && contentPanel?.Visibility == Visibility.Collapsed
                && qualityButton?.IsEnabled == true
                && (onlineRowsField.GetValue(window) as IList)?.Count == 0
                && noZonaOrIp,
                $"done={legalDone}; error={errorPanel?.Visibility}; title=\"{errorTitle?.Text}\"; hint={errorHint?.Visibility}; zonaOrIp={!noZonaOrIp}");

            // Retry after 451 succeeds without reopening the detail.
            _pageOverrideValue = PageResponse(200, pageHtml);
            InvokePrivate(window, "OnlineRetry_Click", new Button(), new RoutedEventArgs());
            bool retryDone = PumpUntil(() =>
            {
                DoEvents();
                return (onlineRowsField.GetValue(window) as IList)?.Count == 2
                    && contentPanel?.Visibility == Visibility.Visible
                    && errorPanel?.Visibility == Visibility.Collapsed;
            }, TimeSpan.FromSeconds(5));
            Check("cinema-resolve-retry-recovers", retryDone,
                $"rows={(onlineRowsField.GetValue(window) as IList)?.Count}; content={contentPanel?.Visibility}; error={errorPanel?.Visibility}");

            // Cancellation: pending resolve cancelled by reset/navigation leaves clean idle UI.
            resetCache?.Invoke(null, null);
            pageProp.SetValue(null, pageDelegate(nameof(PendingStringValue)));
            _ = CreateTaskCompletionSource(pageResponseType, out var pagePendingTask);
            _pageOverrideTask = pagePendingTask;
            discoveryProp.SetValue(null, discoveryDelegate(nameof(OverrideDiscoveryValue)));
            InvokePrivate(window, "ResetOnlineUi");
            var cancelTask = InvokePrivate(window, "LoadCinemaOnlineOptionsAsync") as Task;
            PumpFor(TimeSpan.FromMilliseconds(80));
            bool loadingDuringCancel = loadingPanel?.Visibility == Visibility.Visible && qualityButton?.IsEnabled == false;
            InvokePrivate(window, "ResetOnlineUi");
            bool cancelDone = cancelTask != null && PumpUntil(() => cancelTask.IsCompleted, TimeSpan.FromSeconds(5));
            DoEvents();
            Check("cinema-resolve-cancel-clears-loading",
                loadingDuringCancel && cancelDone
                && loadingPanel?.Visibility == Visibility.Collapsed
                && qualityButton?.IsEnabled == true
                && (onlineOptionsField.GetValue(window) as IList)?.Count == 0
                && (onlineRowsField.GetValue(window) as IList)?.Count == 0,
                $"loadingDuring={loadingDuringCancel}; done={cancelDone}; loading={loadingPanel?.Visibility}; buttonEnabled={qualityButton?.IsEnabled}");

            // Stale selection: options arriving after episode change must not populate the list.
            resetCache?.Invoke(null, null);
            pageProp.SetValue(null, pageDelegate(nameof(OverrideStringValue)));
            discoveryProp.SetValue(null, discoveryDelegate(nameof(PendingDiscoveryValue)));
            var discoveryTcs = CreateTaskCompletionSource(discoveryResultType, out var discoveryPendingTask);
            _discoveryOverrideTask = discoveryPendingTask;
            InvokePrivate(window, "ResetOnlineUi");
            var staleTask = InvokePrivate(window, "LoadCinemaOnlineOptionsAsync") as Task;
            PumpFor(TimeSpan.FromMilliseconds(80));
            bool loadingDuringStale = loadingPanel?.Visibility == Visibility.Visible;
            selectedEpisodeField.SetValue(window, 2);
            SetTaskCompletionSourceResult(discoveryTcs, options);
            bool staleDone = staleTask != null && PumpUntil(() => staleTask.IsCompleted, TimeSpan.FromSeconds(5));
            DoEvents();
            Check("cinema-resolve-stale-selection-discarded",
                loadingDuringStale && staleDone
                && (onlineOptionsField.GetValue(window) as IList)?.Count == 0
                && (onlineRowsField.GetValue(window) as IList)?.Count == 0
                && contentPanel?.Visibility != Visibility.Visible,
                $"loadingDuring={loadingDuringStale}; done={staleDone}; options={(onlineOptionsField.GetValue(window) as IList)?.Count}; rows={(onlineRowsField.GetValue(window) as IList)?.Count}; content={contentPanel?.Visibility}");

            // Stale navigation: closing/reopening (detailOpenVersion change) also discards late results.
            resetCache?.Invoke(null, null);
            selectedEpisodeField.SetValue(window, 1);
            _pageOverrideValue = PageResponse(200, pageHtml);
            discoveryProp.SetValue(null, discoveryDelegate(nameof(PendingDiscoveryValue)));
            var navTcs = CreateTaskCompletionSource(discoveryResultType, out var navPendingTask);
            _discoveryOverrideTask = navPendingTask;
            InvokePrivate(window, "ResetOnlineUi");
            var navTask = InvokePrivate(window, "LoadCinemaOnlineOptionsAsync") as Task;
            PumpFor(TimeSpan.FromMilliseconds(80));
            openField.SetValue(window, (int)openField.GetValue(window)! + 1);
            SetTaskCompletionSourceResult(navTcs, options);
            bool navDone = navTask != null && PumpUntil(() => navTask.IsCompleted, TimeSpan.FromSeconds(5));
            DoEvents();
            Check("cinema-resolve-stale-navigation-discarded",
                navDone
                && (onlineOptionsField.GetValue(window) as IList)?.Count == 0
                && (onlineRowsField.GetValue(window) as IList)?.Count == 0
                && contentPanel?.Visibility != Visibility.Visible,
                $"done={navDone}; options={(onlineOptionsField.GetValue(window) as IList)?.Count}; rows={(onlineRowsField.GetValue(window) as IList)?.Count}; content={contentPanel?.Visibility}");
        }
        finally
        {
            _pageOverrideValue = null;
            _probeOverrideValue = null;
            _discoveryOverrideValue = null;
            _pageOverrideTask = null;
            _discoveryOverrideTask = null;
            try { pageProp.SetValue(null, null); } catch { }
            try { probeProp.SetValue(null, null); } catch { }
            try { discoveryProp.SetValue(null, null); } catch { }
            try { resetCache?.Invoke(null, null); } catch { }
            try { InvokePrivate(window, "ResetOnlineUi"); } catch { }
            foreach (var name in names)
            {
                if (saved.TryGetValue(name, out var value))
                    FindField(window.GetType(), name)?.SetValue(window, value);
            }
            if (detailOverlay != null) detailOverlay.Visibility = Visibility.Collapsed;
            if (optionsCard != null) optionsCard.Visibility = Visibility.Collapsed;
            if (onlinePanel != null) onlinePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RunDownloadAndLayoutChecks(Assembly vesper, Window window)
    {
        var topButton = FindNamed<Button>(window, "TopDownloadsButton");
        Check("downloads-top-button",
            topButton != null && topButton.IsVisible && topButton.IsEnabled
            && AutomationProperties.GetName(topButton) == "Загрузки"
            && VisualText(topButton).Contains("Загрузки"),
            topButton == null ? "TopDownloadsButton missing" : $"name=\"{AutomationProperties.GetName(topButton)}\"; text=\"{VisualText(topButton)}\"; visible={topButton.IsVisible}");

        var dmType = vesper.GetType("Vesper.DownloadManager", false);
        var dmField = FindField(window.GetType(), "_downloadManager");
        var dmInstance = dmField?.GetValue(window);
        Check("download-manager-instantiated",
            dmType != null && dmInstance != null && dmType.IsInstanceOfType(dmInstance),
            dmType == null ? "Vesper.DownloadManager not found" : $"instance={(dmInstance == null ? "<null>" : dmInstance.GetType().FullName)}");
        if (dmType != null)
        {
            var filmType = vesper.GetType("Vesper.Film", true);
            var streamType = vesper.GetType("Vesper.StreamOption", true);
            var choiceType = vesper.GetType("Vesper.TorrentChoice", true);
            var show = dmType.GetMethod("Show", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            var startOnline = dmType.GetMethod("StartOnline", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var startTorrent = dmType.GetMethod("StartTorrent", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var stopAsync = dmType.GetMethod("StopAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null);
            bool startOnlineOk = startOnline != null && startOnline.ReturnType == typeof(void)
                && startOnline.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { filmType!, typeof(int), typeof(int), streamType! });
            bool startTorrentOk = startTorrent != null && startTorrent.ReturnType == typeof(void)
                && startTorrent.GetParameters().Select(p => p.ParameterType).SequenceEqual(new[] { filmType!, typeof(int), typeof(int), choiceType! });
            Check("download-manager-api",
                show != null && show.ReturnType == typeof(void) && startOnlineOk && startTorrentOk
                && stopAsync != null && typeof(Task).IsAssignableFrom(stopAsync.ReturnType),
                $"Show={show != null}; StartOnline={startOnlineOk}; StartTorrent={startTorrentOk}; StopAsync={stopAsync != null}");
        }

        var handlerNames = new[]
        {
            "DownloadsButton_Click", "OnlineDownload_Click", "TorrentDownload_Click",
            "QualityVoice_Click", "HideZeroSeeders_Changed", "ShowAllTorrents_Click",
        };
        var missingHandlers = handlerNames
            .Where(n => window.GetType().GetMethod(n, BindingFlags.Instance | BindingFlags.NonPublic) == null)
            .ToArray();
        Check("download-ui-handlers", missingHandlers.Length == 0,
            missingHandlers.Length == 0 ? "all handlers present" : "missing=" + string.Join(",", missingHandlers));

        var resolve = vesper.GetType("Vesper.CinemaPlayback", false)
            ?.GetMethod("ResolveOptionsAsync", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        if (resolve != null)
        {
            var ps = resolve.GetParameters();
            bool signatureOk = ps.Length == 5
                && ps[0].ParameterType == typeof(Window)
                && ps[1].ParameterType == vesper.GetType("Vesper.Film", true)
                && ps[2].ParameterType == typeof(int)
                && ps[3].ParameterType == typeof(int)
                && ps[4].ParameterType == typeof(CancellationToken)
                && resolve.ReturnType.IsGenericType
                && resolve.ReturnType.GetGenericTypeDefinition() == typeof(Task<>);
            Check("cinema-resolve-api", signatureOk,
                signatureOk ? "ResolveOptionsAsync(Window, Film, int, int, CancellationToken) -> Task<IReadOnlyList<StreamOption>>" : "unexpected ResolveOptionsAsync signature");
        }
        else
        {
            Fail("cinema-resolve-api", "CinemaPlayback.ResolveOptionsAsync not found");
        }

        var detailFilmField = FindField(window.GetType(), "_detailFilm");
        var sourceTabField = FindField(window.GetType(), "_currentSourceTab");
        var engagedField = FindField(window.GetType(), "_torrentsEngaged");
        var onlineOptionsField = FindField(window.GetType(), "_onlineOptions");
        var hideField = FindField(window.GetType(), "_hideZeroSeeders");
        if (detailFilmField == null || sourceTabField == null)
        {
            Fail("layout-fields", "_detailFilm/_currentSourceTab not found");
            return;
        }

        object? oldFilm = detailFilmField.GetValue(window);
        object? oldTab = sourceTabField.GetValue(window);
        object? oldEngaged = engagedField?.GetValue(window);
        object? oldHide = hideField?.GetValue(window);
        double oldWidth = window.Width;
        double oldHeight = window.Height;

        var detailOverlay = FindNamed<UIElement>(window, "DetailOverlay");
        var detailsSection = FindNamed<UIElement>(window, "DetailSourcesSection");
        var optionsCard = FindNamed<UIElement>(window, "DetailSourceOptionsCard");
        var onlinePanel = FindNamed<UIElement>(window, "OnlinePanel");
        var torrentsPanel = FindNamed<UIElement>(window, "TorrentsPanel");
        var onlineContent = FindNamed<UIElement>(window, "OnlineContentPanel");
        var onlineList = FindNamed<ItemsControl>(window, "OnlineOptionsList");
        var onlineError = FindNamed<UIElement>(window, "OnlineErrorPanel");
        var onlineEmpty = FindNamed<UIElement>(window, "OnlineEmptyPanel");
        var onlineLoading = FindNamed<UIElement>(window, "OnlineLoadingPanel");
        var onlineNoMatch = FindNamed<UIElement>(window, "OnlineNoMatchPanel");
        var voiceFilter = FindNamed<Panel>(window, "VoiceFilterPanel");
        var qualityFilter = FindNamed<Panel>(window, "QualityFilterPanel");
        var voiceSection = FindNamed<UIElement>(window, "VoiceFilterSection");
        var qualitySection = FindNamed<UIElement>(window, "QualityFilterSection");
        var qualityButton = FindNamed<Button>(window, "QualityVoiceButton");
        var torrentList = FindNamed<ItemsControl>(window, "TorrentList");
        var torrentResultsPanel = FindNamed<UIElement>(window, "TorrentResultsPanel");
        var torrentEmpty = FindNamed<UIElement>(window, "TorrentEmptyPanel");
        var torrentLoading = FindNamed<UIElement>(window, "TorrentLoadingPanel");
        var torrentError = FindNamed<UIElement>(window, "TorrentErrorPanel");
        var torrentCancelled = FindNamed<UIElement>(window, "TorrentCancelledPanel");
        var torrentOpening = FindNamed<UIElement>(window, "TorrentOpeningPanel");
        var filterCheck = FindNamed<CheckBox>(window, "HideZeroSeedersCheckBox");
        var filteredEmpty = FindNamed<UIElement>(window, "TorrentFilteredEmptyPanel");
        var showAll = FindNamed<Button>(window, "ShowAllTorrentsButton");
        var listScroll = FindNamed<UIElement>(window, "TorrentListScroll");

        if (detailOverlay == null || detailsSection == null || optionsCard == null || onlinePanel == null
            || torrentsPanel == null || onlineContent == null || onlineList == null || onlineError == null
            || onlineEmpty == null || onlineLoading == null || onlineNoMatch == null || voiceFilter == null
            || qualityFilter == null || voiceSection == null || qualitySection == null || qualityButton == null
            || torrentList == null || torrentResultsPanel == null || torrentEmpty == null || torrentLoading == null
            || torrentError == null || torrentCancelled == null || torrentOpening == null || filterCheck == null
            || filteredEmpty == null || showAll == null || listScroll == null)
        {
            Fail("layout-controls", "one or more detail/template controls were not found");
            return;
        }

        try
        {
            window.WindowState = WindowState.Normal;
            window.Width = 900;
            window.Height = 600;
            window.UpdateLayout();
            PumpFor(TimeSpan.FromMilliseconds(120));
            window.UpdateLayout();

            var topBounds = BoundsIn(topButton!, window);
            Check("downloads-top-button-small-width",
                topButton!.IsVisible && topBounds.Width > 0 && topBounds.Right <= window.ActualWidth + 0.5
                && topBounds.Left >= 0,
                $"bounds={topBounds.Left:0.#},{topBounds.Top:0.#},{topBounds.Width:0.#}x{topBounds.Height:0.#}; window={window.ActualWidth:0.#}x{window.ActualHeight:0.#}");

            var film = CreateVesper(vesper, "Film", "test-layout-film", "Сериал для вёрстки", "", 2024, true, false, "", "", "", 7.8, 3, 1, 0, 0);
            detailFilmField.SetValue(window, film);
            sourceTabField.SetValue(window, "torrents");
            engagedField?.SetValue(window, true);
            detailOverlay.Visibility = Visibility.Visible;
            detailsSection.Visibility = Visibility.Visible;

            // Online state: cinema quality/voice button + reused rows with separate play and download buttons.
            var onlineOptions = onlineOptionsField == null ? null : (IList)onlineOptionsField.GetValue(window)!;
            var onlineRows = FindField(window.GetType(), "_onlineRows")?.GetValue(window) as IList;
            if (onlineOptions == null || onlineRows == null)
            {
                Fail("layout-online-lists", "_onlineOptions/_onlineRows not found");
                return;
            }
            onlineOptions.Clear();
            onlineRows.Clear();
            onlineOptions.Add(CreateVesper(vesper, "StreamOption", "Дубляж", "http://insecure.example/film-1080.mp4", 1080, "Кириллица"));
            onlineOptions.Add(CreateVesper(vesper, "StreamOption", "Оригинал", "http://insecure.example/film-720.mp4", 720, "Original"));
            InvokePrivate(window, "SwitchSourcePanel", "online");
            InvokePrivate(window, "BuildOnlineFilterControls");
            onlineContent.Visibility = Visibility.Visible;
            onlineError.Visibility = Visibility.Collapsed;
            onlineEmpty.Visibility = Visibility.Collapsed;
            onlineLoading.Visibility = Visibility.Collapsed;
            onlineNoMatch.Visibility = Visibility.Collapsed;
            qualityButton.IsEnabled = true;
            InvokePrivate(window, "UpdateDetailSizing");
            window.UpdateLayout();
            PumpFor(TimeSpan.FromMilliseconds(80));
            window.UpdateLayout();

            var onlineButtons = CollectVisual<Button>(onlineList).ToList();
            var onlineDownloads = onlineButtons.Where(b => (b.Content as string) == "Скачать").ToList();
            var onlinePlays = onlineButtons.Where(b => (b.Content as string) != "Скачать").ToList();
            Check("online-row-download-buttons",
                onlineDownloads.Count == 2 && onlinePlays.Count == 2
                && onlineDownloads.All(b => b.IsVisible && b.ActualWidth > 0 && b.ActualHeight > 0
                    && AutomationProperties.GetName(b).StartsWith("Скачать:", StringComparison.Ordinal))
                && onlinePlays.All(b => b.IsVisible && b.ActualWidth > 0),
                $"downloads={onlineDownloads.Count}; plays={onlinePlays.Count}; names=[{string.Join("; ", onlineDownloads.Select(AutomationProperties.GetName))}]");
            var onlinePairOk = CheckRowPairs(onlineDownloads, onlinePlays, window, onlineList);
            Check("online-row-play-download-layout", onlinePairOk,
                "play and download buttons stay side by side and inside the window at 900px");
            Check("cinema-quality-voice-button",
                qualityButton.IsVisible && qualityButton.IsEnabled && qualityButton.ActualWidth > 0
                && AutomationProperties.GetName(qualityButton) == "Обновить список озвучек и качества"
                && VisualText(qualityButton).Contains("Обновить список"),
                $"visible={qualityButton.IsVisible}; enabled={qualityButton.IsEnabled}; width={qualityButton.ActualWidth:0.#}; name=\"{AutomationProperties.GetName(qualityButton)}\"");

            // Top-level "Загрузки" button calls DownloadManager.Show().
            int windowsBefore = Application.Current?.Windows.Count ?? 0;
            topButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            DoEvents();
            PumpFor(TimeSpan.FromMilliseconds(120));
            var downloadsWindow = FindWindowByTypeName("Vesper.DownloadsWindow");
            Check("downloads-show-button-opens-window",
                downloadsWindow != null && downloadsWindow.IsVisible,
                downloadsWindow == null
                    ? $"no DownloadsWindow after click (windows before={windowsBefore}, after={Application.Current?.Windows.Count ?? 0})"
                    : $"opened {downloadsWindow.GetType().FullName} {downloadsWindow.ActualWidth:0.#}x{downloadsWindow.ActualHeight:0.#}");
            CloseDownloadsWindowsForShutdown();

            var dmItemsProp = dmType?.GetProperty("Items", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            var dmItems = dmItemsProp?.GetValue(dmInstance) as IList;
            Check("download-manager-items-observable", dmItems != null, dmItems == null ? "DownloadManager.Items not readable" : $"count={dmItems.Count}");
            if (dmItems != null)
            {
                // Valid online download entry passes film/season/episode/option to DownloadManager.
                var selectedSeasonField = FindField(window.GetType(), "_selectedSeason");
                var selectedEpisodeField = FindField(window.GetType(), "_selectedEpisode");
                var oldSeason = selectedSeasonField?.GetValue(window);
                var oldEpisode = selectedEpisodeField?.GetValue(window);
                try
                {
                    selectedSeasonField?.SetValue(window, 1);
                    selectedEpisodeField?.SetValue(window, 2);
                    int before = dmItems.Count;
                    var onlineRow = onlineRows[0]!;
                    InvokePrivate(window, "OnlineDownload_Click", new Button { DataContext = onlineRow }, new RoutedEventArgs());
                    var added = dmItems.Count == before + 1 ? dmItems[dmItems.Count - 1] : null;
                    CloseDownloadsWindowsForShutdown();
                    PumpFor(TimeSpan.FromMilliseconds(150));
                    string addedTitle = added?.GetType().GetProperty("Title")?.GetValue(added) as string ?? string.Empty;
                    string addedSubtitle = added?.GetType().GetProperty("Subtitle")?.GetValue(added) as string ?? string.Empty;
                    Check("online-download-entry-adds-item",
                        added != null && addedTitle.Contains("Сериал для вёрстки") && addedSubtitle.Contains("1080p"),
                        $"count={before}->{dmItems.Count}; title=\"{addedTitle}\"; subtitle=\"{addedSubtitle}\"");

                    // Stale online option (removed from resolved list) must not start a download.
                    onlineOptions.Clear();
                    int staleBefore = dmItems.Count;
                    InvokePrivate(window, "OnlineDownload_Click", new Button { DataContext = onlineRow }, new RoutedEventArgs());
                    DoEvents();
                    Check("online-download-stale-rejected",
                        dmItems.Count == staleBefore,
                        $"count={staleBefore}->{dmItems.Count}");
                    onlineOptions.Add(onlineRow.GetType().GetProperty("Option")!.GetValue(onlineRow)!);
                }
                finally
                {
                    if (selectedSeasonField != null) selectedSeasonField.SetValue(window, oldSeason);
                    if (selectedEpisodeField != null) selectedEpisodeField.SetValue(window, oldEpisode);
                }
            }

            // Torrent state: explicit rows, separate download buttons, and filter toggle still reachable when empty.
            var torrentResults = FindField(window.GetType(), "_torrentResults")?.GetValue(window) as IList;
            var torrentRows = FindField(window.GetType(), "_torrentRows")?.GetValue(window) as IList;
            if (torrentResults == null || torrentRows == null)
            {
                Fail("layout-torrent-lists", "_torrentResults/_torrentRows not found");
                return;
            }
            torrentResults.Clear();
            torrentRows.Clear();
            torrentResults.Add(CreateVesper(vesper, "TorrentRowVm", CreateVesper(vesper, "TorrentChoice", "lt1", "Фильм 1080p", "Студия", 1080, 5)));
            torrentResults.Add(CreateVesper(vesper, "TorrentRowVm", CreateVesper(vesper, "TorrentChoice", "lt2", "Фильм 720p", "Студия", 720, -1)));
            InvokePrivate(window, "SwitchSourcePanel", "torrents");
            InvokePrivate(window, "ApplyTorrentFilter");
            torrentResultsPanel.Visibility = Visibility.Visible;
            torrentEmpty.Visibility = Visibility.Collapsed;
            torrentLoading.Visibility = Visibility.Collapsed;
            torrentError.Visibility = Visibility.Collapsed;
            torrentCancelled.Visibility = Visibility.Collapsed;
            torrentOpening.Visibility = Visibility.Collapsed;
            filterCheck.IsChecked = true;
            DoEvents();
            InvokePrivate(window, "UpdateDetailSizing");
            window.UpdateLayout();
            PumpFor(TimeSpan.FromMilliseconds(80));
            window.UpdateLayout();

            var torrentButtons = CollectVisual<Button>(torrentList).ToList();
            var torrentDownloads = torrentButtons.Where(b => (b.Content as string) == "Скачать").ToList();
            var torrentPlays = torrentButtons.Where(b => (b.Content as string) != "Скачать").ToList();
            Check("torrent-row-download-buttons",
                torrentDownloads.Count == 2 && torrentPlays.Count == 2
                && torrentDownloads.All(b => b.IsVisible && b.ActualWidth > 0 && b.ActualHeight > 0
                    && AutomationProperties.GetName(b).StartsWith("Скачать:", StringComparison.Ordinal))
                && torrentPlays.All(b => b.IsVisible && b.ActualWidth > 0),
                $"downloads={torrentDownloads.Count}; plays={torrentPlays.Count}; names=[{string.Join("; ", torrentDownloads.Select(AutomationProperties.GetName))}]");
            var torrentPairOk = CheckRowPairs(torrentDownloads, torrentPlays, window, torrentList);
            Check("torrent-row-play-download-layout", torrentPairOk,
                "torrent play and download buttons stay side by side and inside the window at 900px");

            var dmItemsProp2 = dmType?.GetProperty("Items", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (dmItemsProp2?.GetValue(dmInstance) is IList dmItems2 && torrentRows.Count > 0)
            {
                var selectedSeasonField = FindField(window.GetType(), "_selectedSeason");
                var selectedEpisodeField = FindField(window.GetType(), "_selectedEpisode");
                var oldSeason = selectedSeasonField?.GetValue(window);
                var oldEpisode = selectedEpisodeField?.GetValue(window);
                try
                {
                    selectedSeasonField?.SetValue(window, 1);
                    selectedEpisodeField?.SetValue(window, 2);
                    int before = dmItems2.Count;
                    var torrentRow = torrentRows[0]!;
                    InvokePrivate(window, "TorrentDownload_Click", new Button { DataContext = torrentRow }, new RoutedEventArgs());
                    var added = dmItems2.Count == before + 1 ? dmItems2[dmItems2.Count - 1] : null;
                    CloseDownloadsWindowsForShutdown();
                    PumpFor(TimeSpan.FromMilliseconds(150));
                    string addedTitle = added?.GetType().GetProperty("Title")?.GetValue(added) as string ?? string.Empty;
                    string addedSubtitle = added?.GetType().GetProperty("Subtitle")?.GetValue(added) as string ?? string.Empty;
                    Check("torrent-download-entry-adds-item",
                        added != null && addedTitle.Contains("Сериал для вёрстки") && addedSubtitle.Contains("1080p"),
                        $"count={before}->{dmItems2.Count}; title=\"{addedTitle}\"; subtitle=\"{addedSubtitle}\"");

                    torrentResults.Clear();
                    int staleBefore = dmItems2.Count;
                    InvokePrivate(window, "TorrentDownload_Click", new Button { DataContext = torrentRow }, new RoutedEventArgs());
                    DoEvents();
                    Check("torrent-download-stale-rejected",
                        dmItems2.Count == staleBefore,
                        $"count={staleBefore}->{dmItems2.Count}");
                }
                finally
                {
                    if (selectedSeasonField != null) selectedSeasonField.SetValue(window, oldSeason);
                    if (selectedEpisodeField != null) selectedEpisodeField.SetValue(window, oldEpisode);
                }
            }

            torrentResults.Clear();
            torrentRows.Clear();
            torrentResults.Add(CreateVesper(vesper, "TorrentRowVm", CreateVesper(vesper, "TorrentChoice", "lt3", "Фильм без сидов", "Студия", 1080, 0)));
            InvokePrivate(window, "ApplyTorrentFilter");
            window.UpdateLayout();
            var checkBounds = BoundsIn(filterCheck, window);
            Check("torrent-filter-reachable-when-all-hidden",
                torrentRows.Count == 0
                && torrentResultsPanel.Visibility == Visibility.Visible
                && filteredEmpty.Visibility == Visibility.Visible
                && filterCheck.IsVisible && filterCheck.IsEnabled
                && checkBounds.Width > 0 && checkBounds.Height > 0
                && checkBounds.Right <= window.ActualWidth + 0.5
                && showAll.IsVisible && showAll.IsEnabled,
                $"rows={torrentRows.Count}; results={torrentResultsPanel.Visibility}; empty={filteredEmpty.Visibility}; check={filterCheck.IsVisible}/{checkBounds.Left:0.#},{checkBounds.Width:0.#}x{checkBounds.Height:0.#}; showAll={showAll.IsVisible}");
        }
        finally
        {
            if (detailOverlay != null) detailOverlay.Visibility = Visibility.Collapsed;
            if (detailsSection != null) detailsSection.Visibility = Visibility.Collapsed;
            if (onlinePanel != null) onlinePanel.Visibility = Visibility.Collapsed;
            if (torrentsPanel != null) torrentsPanel.Visibility = Visibility.Collapsed;
            if (optionsCard != null) optionsCard.Visibility = Visibility.Collapsed;
            if (onlineContent != null) onlineContent.Visibility = Visibility.Collapsed;
            if (onlineList != null) onlineList.Visibility = Visibility.Collapsed;
            if (onlineError != null) onlineError.Visibility = Visibility.Collapsed;
            if (onlineEmpty != null) onlineEmpty.Visibility = Visibility.Collapsed;
            if (onlineLoading != null) onlineLoading.Visibility = Visibility.Collapsed;
            if (onlineNoMatch != null) onlineNoMatch.Visibility = Visibility.Collapsed;
            if (voiceSection != null) voiceSection.Visibility = Visibility.Collapsed;
            if (qualitySection != null) qualitySection.Visibility = Visibility.Collapsed;
            voiceFilter?.Children.Clear();
            qualityFilter?.Children.Clear();
            if (onlineOptionsField?.GetValue(window) is IList opts) opts.Clear();
            if (FindField(window.GetType(), "_onlineRows")?.GetValue(window) is IList orows) orows.Clear();
            var filteredField = FindField(window.GetType(), "_filteredOnline");
            if (filteredField != null)
            {
                var ft = filteredField.FieldType;
                var element = ft.IsArray ? ft.GetElementType() : ft.IsGenericType ? ft.GetGenericArguments()[0] : typeof(object);
                filteredField.SetValue(window, Array.CreateInstance(element!, 0));
            }
            if (torrentResultsPanel != null) torrentResultsPanel.Visibility = Visibility.Collapsed;
            if (filteredEmpty != null) filteredEmpty.Visibility = Visibility.Collapsed;
            if (listScroll != null) listScroll.Visibility = Visibility.Visible;
            if (filterCheck != null) filterCheck.IsChecked = oldHide is bool hb ? hb : true;
            if (hideField != null && oldHide != null) hideField.SetValue(window, oldHide);
            if (FindField(window.GetType(), "_torrentResults")?.GetValue(window) is IList tresults) tresults.Clear();
            if (FindField(window.GetType(), "_torrentRows")?.GetValue(window) is IList trows) trows.Clear();
            detailFilmField.SetValue(window, oldFilm);
            sourceTabField.SetValue(window, oldTab);
            if (engagedField != null) engagedField.SetValue(window, oldEngaged);
            if (window.IsVisible)
            {
                window.Width = Math.Max(window.MinWidth, oldWidth);
                window.Height = Math.Max(window.MinHeight, oldHeight);
                try { window.UpdateLayout(); } catch { }
            }
        }
    }

    private static Window? FindWindowByTypeName(string fullName)
    {
        try
        {
            return Application.Current?.Windows
                .OfType<Window>()
                .FirstOrDefault(w => w.GetType().FullName == fullName);
        }
        catch
        {
            return null;
        }
    }

    private static void CloseDownloadsWindowsForShutdown()
    {
        try
        {
            foreach (var window in Application.Current?.Windows.OfType<Window>()
                         .Where(w => w.GetType().FullName == "Vesper.DownloadsWindow")
                         .ToArray() ?? Array.Empty<Window>())
            {
                try
                {
                    var closeForShutdown = window.GetType().GetMethod(
                        "CloseForShutdown", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (closeForShutdown != null)
                        closeForShutdown.Invoke(window, null);
                    else
                        window.Close();
                }
                catch
                {
                    // ignored
                }
            }
        }
        catch
        {
            // ignored
        }
    }

    private static bool CheckRowPairs(List<Button> downloads, List<Button> plays, Window window, FrameworkElement list)
    {
        if (downloads.Count == 0 || downloads.Count != plays.Count)
            return false;
        var listBounds = BoundsIn(list, window);
        var sortedDownloads = downloads.OrderBy(b => BoundsIn(b, window).Top).ToList();
        var sortedPlays = plays.OrderBy(b => BoundsIn(b, window).Top).ToList();
        for (int i = 0; i < sortedDownloads.Count; i++)
        {
            var play = BoundsIn(sortedPlays[i], window);
            var download = BoundsIn(sortedDownloads[i], window);
            if (play.Width <= 0 || play.Height <= 0 || download.Width <= 0 || download.Height <= 0)
                return false;
            if (play.Right > download.Left + 0.5)
                return false;
            if (download.Right > window.ActualWidth + 0.5 || play.Left < 0)
                return false;
            if (download.Right > listBounds.Right + 1.5 || play.Left < listBounds.Left - 1.5)
                return false;
        }
        return true;
    }

    private static string VisualText(DependencyObject root)
    {
        var parts = new List<string>();
        if (root is TextBlock tb && !string.IsNullOrWhiteSpace(tb.Text))
            parts.Add(tb.Text);
        if (root is ContentControl cc && cc.Content is string s && !string.IsNullOrWhiteSpace(s))
            parts.Add(s);
        int count = 0;
        try { count = VisualTreeHelper.GetChildrenCount(root); } catch { }
        for (int i = 0; i < count; i++)
            parts.Add(VisualText(VisualTreeHelper.GetChild(root, i)));
        return string.Join(" ", parts.Where(p => p.Length > 0));
    }

    private static Rect BoundsIn(FrameworkElement element, UIElement ancestor)
    {
        var origin = element.TranslatePoint(new Point(0, 0), ancestor);
        return new Rect(origin.X, origin.Y, element.ActualWidth, element.ActualHeight);
    }

    private static IEnumerable<T> CollectVisual<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T match)
            yield return match;
        int count = 0;
        try { count = VisualTreeHelper.GetChildrenCount(root); } catch { }
        for (int i = 0; i < count; i++)
        {
            foreach (var child in CollectVisual<T>(VisualTreeHelper.GetChild(root, i)))
                yield return child;
        }
    }

    private static object CreateVesper(Assembly vesper, string typeName, params object?[] args)
    {
        var type = vesper.GetType("Vesper." + typeName, false)
            ?? throw new MissingMemberException("Vesper." + typeName);
        foreach (var ctor in type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            var ps = ctor.GetParameters();
            if (ps.Length != args.Length)
                continue;
            bool fits = true;
            for (int i = 0; i < ps.Length; i++)
            {
                if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]))
                {
                    fits = false;
                    break;
                }
            }
            if (fits)
                return ctor.Invoke(args);
        }
        throw new MissingMemberException($"Vesper.{typeName} constructor with {args.Length} matching arguments");
    }

    private static FieldInfo? FindField(Type? type, string name)
    {
        while (type != null)
        {
            var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (field != null)
                return field;
            type = type.BaseType;
        }
        return null;
    }

    private static object? InvokePrivate(object target, string name, params object?[] args)
    {
        foreach (var method in target.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (method.Name != name)
                continue;
            var ps = method.GetParameters();
            if (ps.Length != args.Length)
                continue;
            bool fits = true;
            for (int i = 0; i < ps.Length; i++)
            {
                if (args[i] != null && !ps[i].ParameterType.IsInstanceOfType(args[i]))
                {
                    fits = false;
                    break;
                }
            }
            if (fits)
                return method.Invoke(target, args);
        }
        throw new MissingMemberException(target.GetType().FullName + "." + name);
    }

    private void LogStateStoreSummary(Assembly vesper)
    {
        var stateStore = vesper.GetType("Vesper.StateStore", false);
        if (stateStore == null)
            return;

        try
        {
            var favorites = stateStore.GetMethod("GetFavorites",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (favorites != null)
            {
                var list = favorites.Invoke(null, null) as System.Collections.ICollection;
                Log.Line($"state_favorites_count={list?.Count.ToString() ?? "n/a"}");
            }

            var progress = stateStore.GetMethod("GetProgressEntries",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (progress != null)
            {
                var list = progress.Invoke(null, null) as System.Collections.ICollection;
                Log.Line($"state_progress_count={list?.Count.ToString() ?? "n/a"}");
            }

            var lastError = stateStore.GetProperty("LastError",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as string;
            if (!string.IsNullOrEmpty(lastError))
                Warn("state-last-error", lastError);
        }
        catch (Exception ex)
        {
            Log.Line("state_summary_warning: " + Describe(ex));
        }
    }

    // ---------------------------------------------------------------------
    // Embedded PlayerWindow through PlaybackHost with synthetic WAV over loopback HTTP Range
    // ---------------------------------------------------------------------

    private void RunPlayer(Assembly vesper)
    {
        Log.Line("--- embedded player (PlaybackHost + loopback HTTP Range synthetic WAV, no external network/torrents) ---");

        string baseDir = AppContext.BaseDirectory;
        string libvlc64 = Path.Combine(baseDir, "libvlc", "win-x64", "libvlc.dll");
        string libvlcFlat = Path.Combine(baseDir, "libvlc.dll");
        string nativePath = File.Exists(libvlc64) ? libvlc64 : libvlcFlat;
        Check("player-libvlc-native", File.Exists(nativePath),
            File.Exists(nativePath) ? nativePath : $"missing libvlc\\win-x64\\libvlc.dll under {baseDir}");

        string mediaDir = Path.Combine(_isolatedDir, "media");
        Directory.CreateDirectory(mediaDir);
        string wavPath = Path.Combine(mediaDir, "synthetic-silence.wav");
        byte[] wavBytes;
        try
        {
            SyntheticMedia.WriteSilentWav(wavPath, seconds: 3.0);
            wavBytes = File.ReadAllBytes(wavPath);
            Log.Line($"synthetic_media={wavPath} bytes={wavBytes.Length} (3.0s silent PCM WAV)");
        }
        catch (Exception ex)
        {
            Fail("player-synthetic-media", Describe(ex));
            return;
        }

        using var mediaServer = new LoopbackRangeServer(wavBytes, "audio/wav");
        string mediaUrl = mediaServer.Url;
        Log.Line($"synthetic_media_url={mediaUrl} (loopback HTTP Range)");
        Check("player-fixture-is-not-local-path", !mediaUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                                                    !Path.IsPathRooted(mediaUrl),
            mediaUrl);

        var streamType = vesper.GetType("Vesper.StreamOption", false);
        if (streamType == null)
        {
            Fail("player-streamoption-type", "Vesper.StreamOption not found");
            return;
        }

        var playerType = vesper.GetType("Vesper.PlayerWindow", false);
        if (playerType == null)
        {
            Fail("player-window-type", "Vesper.PlayerWindow not found");
            return;
        }
        if (typeof(Window).IsAssignableFrom(playerType) || !typeof(FrameworkElement).IsAssignableFrom(playerType))
        {
            Fail("player-window-type", playerType.FullName + " must be an embedded FrameworkElement, not a Window");
            return;
        }

        var hostType = vesper.GetType("Vesper.PlaybackHost", false);
        var playMethod = hostType?.GetMethod("PlayAsync",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(Window), typeof(string), streamType, typeof(long), typeof(Action<long, long>), typeof(CancellationToken), typeof(Action<>).MakeGenericType(streamType) },
            null);
        var isActiveMethod = hostType?.GetMethod("IsActive",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Window) }, null);
        var isFullscreenMethod = hostType?.GetMethod("IsFullscreen",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Window) }, null);
        var stopMethod = hostType?.GetMethod("Stop",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new[] { typeof(Window) }, null);
        Check("player-playbackhost-contract",
            playMethod != null && isActiveMethod != null && isFullscreenMethod != null && stopMethod != null,
            $"PlaybackHost.PlayAsync/IsActive/IsFullscreen/Stop on {hostType?.FullName ?? "<missing>"}");
        if (playMethod == null || isActiveMethod == null || isFullscreenMethod == null || stopMethod == null)
            return;

        bool IsActive(Window w) => (bool)(isActiveMethod.Invoke(null, new object?[] { w }) ?? false);
        bool IsFullscreen(Window w) => (bool)(isFullscreenMethod.Invoke(null, new object?[] { w }) ?? false);
        void Stop(Window w) => stopMethod.Invoke(null, new object?[] { w });

        object? source;
        try
        {
            source = CreateStreamOption(streamType, "Loopback HTTP synthetic", mediaUrl);
        }
        catch (Exception ex)
        {
            Fail("player-streamoption-create", Describe(ex));
            return;
        }

        int progressCalls = 0;
        long firstPos = -1, firstDur = -1, lastPos = -1, lastDur = -1;
        var samples = new List<string>();
        int callbackOffUi = 0;
        var progressGate = new object();
        var dispatcher = Dispatcher.CurrentDispatcher;

        Action<long, long> progress = (position, duration) =>
        {
            if (!dispatcher.CheckAccess())
                Interlocked.Exchange(ref callbackOffUi, 1);
            lock (progressGate)
            {
                progressCalls++;
                if (firstPos < 0)
                {
                    firstPos = position;
                    firstDur = duration;
                }
                lastPos = position;
                lastDur = duration;
                if (samples.Count < 10)
                    samples.Add($"{position}/{duration}");
            }
        };

        var owner = new Window
        {
            Title = "Smoke owner",
            Width = 1280,
            Height = 720,
            WindowStartupLocation = WindowStartupLocation.Manual,
            WindowState = WindowState.Normal,
            Left = -32000,
            Top = -32000,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStyle = WindowStyle.SingleBorderWindow,
        };
        var root = new Grid();
        var slot = new Grid
        {
            Name = "DetailPlayerSlot",
            Visibility = Visibility.Collapsed,
            Width = 640,
            Height = 360,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Black,
        };
        root.Children.Add(slot);
        owner.Content = root;

        bool closed = false;
        Task? playTask = null;
        FrameworkElement? player = null;
        try
        {
            try
            {
                owner.Show();
            }
            catch (Exception ex)
            {
                Fail("player-show", Describe(ex));
                return;
            }
            PumpFor(TimeSpan.FromMilliseconds(120));

            bool loaded = false;
            long loadedAt = 0;
            var watch = Stopwatch.StartNew();
            try
            {
                playTask = playMethod.Invoke(null, new object?[] { owner, "Smoke loopback synthetic", source, 0L, progress, CancellationToken.None, null }) as Task;
            }
            catch (Exception ex)
            {
                Fail("player-create", Describe(ex));
                return;
            }
            if (playTask == null)
            {
                Fail("player-create", "PlaybackHost.PlayAsync returned null");
                return;
            }

            var active = PumpUntil(() => IsActive(owner) && slot.Children.OfType<FrameworkElement>().Any(), TimeSpan.FromMilliseconds(5000));
            player = slot.Children.OfType<FrameworkElement>().FirstOrDefault();
            if (player == null)
            {
                Fail("player-create", $"player view missing in DetailPlayerSlot; active={IsActive(owner)} slot={slot.Visibility}");
                return;
            }
            player.Loaded += (_, _) =>
            {
                loaded = true;
                loadedAt = watch.ElapsedMilliseconds;
            };
            if (player.IsLoaded)
            {
                loaded = true;
                loadedAt = watch.ElapsedMilliseconds;
            }
            Check("player-active-inline", active && slot.Visibility == Visibility.Visible && !IsFullscreen(owner) && owner.Left <= -10000 && owner.Top <= -10000,
                $"active={IsActive(owner)} slot={slot.Visibility} fullscreen={IsFullscreen(owner)} owner=({owner.Left},{owner.Top})");
            Log.Line($"player_owner left={owner.Left:F0} top={owner.Top:F0} width={owner.ActualWidth:F0} height={owner.ActualHeight:F0} slot={slot.ActualWidth:F0}x{slot.ActualHeight:F0}");

            int dispatcherAtRun = DispatcherExceptionCount();
            var loadedOk = PumpUntil(() => loaded || playTask.IsCompleted, TimeSpan.FromMilliseconds(12000));
            Check("player-loaded", loadedOk && loaded,
                loadedOk ? $"Loaded fired after {loadedAt}ms" : "Loaded event timeout (12s)");
            if (playTask.IsCompleted && !IsActive(owner))
            {
                Fail("player-closed-early", "playback finished before progress");
                return;
            }

            var progressWatch = Stopwatch.StartNew();
            bool gotProgress = PumpUntil(() =>
            {
                if (playTask.IsCompleted && !IsActive(owner))
                    return true;
                if (IsErrorVisible(player, out _, out _))
                    return true;
                lock (progressGate)
                    return progressCalls > 0 && lastPos > 0;
            }, TimeSpan.FromMilliseconds(_opt.PlayerTimeoutMs));

            bool errorVisible = IsErrorVisible(player, out var errorTitle, out var errorText);
            int callsNow;
            long posNow, durNow, firstPosNow, firstDurNow;
            lock (progressGate)
            {
                callsNow = progressCalls;
                posNow = lastPos;
                durNow = lastDur;
                firstPosNow = firstPos;
                firstDurNow = firstDur;
            }

            if (playTask.IsCompleted && !IsActive(owner))
            {
                Fail("player-playback", "playback finished before producing progress");
                return;
            }

            if (errorVisible)
            {
                Fail("player-playback", $"ErrorPanel visible: title=\"{errorTitle}\"; text=\"{errorText}\"");
            }
            else if (!gotProgress)
            {
                Fail("player-playback",
                    $"no positive progress callback within {_opt.PlayerTimeoutMs}ms; calls={callsNow} last={posNow}ms/{durNow}ms");
            }
            else
            {
                bool durationOk = durNow >= 2000 && durNow <= 4500;
                bool positionOk = posNow > 0 && posNow <= durNow + 250;
                Check("player-playback", durationOk && positionOk,
                    $"progress_calls={callsNow} first={firstPosNow}ms/{firstDurNow}ms last={posNow}ms/{durNow}ms waited={progressWatch.ElapsedMilliseconds}ms samples=[{string.Join(", ", samples.Take(6))}]");
                Check("player-duration", durationOk,
                    $"LibVLC duration={durNow}ms for 3.0s synthetic WAV");
                Check("player-loopback-range", mediaServer.RequestCount > 0 && mediaServer.RangeRequestCount > 0,
                    $"requests={mediaServer.RequestCount} range_requests={mediaServer.RangeRequestCount} url={mediaUrl}");
            }

            try
            {
                string titleText = FindNamed<TextBlock>(player, "TitleText")?.Text ?? string.Empty;
                string timeText = FindNamed<TextBlock>(player, "CurrentTimeText")?.Text ?? string.Empty;
                string durationText = FindNamed<TextBlock>(player, "DurationText")?.Text ?? string.Empty;
                string errorPanel = FindNamed<UIElement>(player, "ErrorPanel")?.Visibility.ToString() ?? "missing";
                string loadingPanel = FindNamed<UIElement>(player, "LoadingPanel")?.Visibility.ToString() ?? "missing";
                string endedPanel = FindNamed<UIElement>(player, "EndedPanel")?.Visibility.ToString() ?? "missing";
                Log.Line($"player_ui title=\"{titleText}\" time=\"{timeText}\" duration=\"{durationText}\" error_panel={errorPanel} loading_panel={loadingPanel} ended_panel={endedPanel}");
                Check("player-title", titleText.Contains("Smoke", StringComparison.Ordinal),
                    $"TitleText=\"{titleText}\"");
                bool onUi = Volatile.Read(ref callbackOffUi) == 0;
                Check("player-progress-on-ui-thread", onUi,
                    onUi ? "Dispatcher.CheckAccess()=true" : "progress callback fired off the UI thread");
            }
            catch (Exception ex)
            {
                Warn("player-ui-inspect", ex.Message);
            }

            try
            {
                if (owner.IsVisible)
                {
                    var pngPath = Path.Combine(_opt.OutputDir, "player-local.png");
                    var stats = PngRenderer.RenderWindow(owner, pngPath, out var playerArea);
                    Log.Line($"RENDER name=player-local path={stats.Path} size={stats.Width}x{stats.Height} bytes={stats.Bytes} colors={stats.Colors} luma_std={stats.LumaStd} transparent_pct={stats.TransparentPct} blank={stats.Blank} {playerArea.Describe()} note=LibVLC-HWND-surface-not-captured");
                }
            }
            catch (Exception ex)
            {
                Warn("player-render", ex.Message);
            }

            // The test clip is shorter than the idle delay. Trigger the same hide
            // action while the host window and LibVLC overlay are both live.
            var surface = FindNamed<Border>(player, "SurfaceHit")!;
            var chrome = FindNamed<Grid>(player, "ChromeRoot")!;
            var previousCursor = Mouse.OverrideCursor;
            try
            {
                InvokePrivate(player, "HideChrome");
                Check("player-inline-cursor", !chrome.IsHitTestVisible && surface.Cursor != Cursors.None &&
                    Mouse.OverrideCursor == previousCursor, "idle player leaves provider controls usable");
                InvokePrivate(player, "ShowChrome");
                InvokePrivate(player, "NotifyFullscreenChanged", true);
                InvokePrivate(player, "HideChrome");
                Check("player-fullscreen-cursor", surface.Cursor == Cursors.None &&
                    Mouse.OverrideCursor == previousCursor, "only the fullscreen video hides the pointer");
                InvokePrivate(player, "NotifyFullscreenChanged", false);
                Check("player-restore-cursor", surface.Cursor != Cursors.None && chrome.IsHitTestVisible &&
                    Mouse.OverrideCursor == previousCursor, "leaving fullscreen restores controls without mouse movement");
            }
            finally
            {
                Mouse.OverrideCursor = previousCursor;
            }

            int callsBeforeClose;
            lock (progressGate)
                callsBeforeClose = progressCalls;

            var closeButton = FindNamed<Button>(player, "CloseButton");
            if (closeButton != null)
                closeButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, closeButton));
            else
                Stop(owner);
            closed = PumpUntil(() => playTask.IsCompleted && !IsActive(owner) && slot.Visibility == Visibility.Collapsed && slot.Children.Count == 0,
                TimeSpan.FromMilliseconds(10000));
            PumpFor(TimeSpan.FromMilliseconds(700));

            Check("player-close", closed && owner.IsVisible,
                closed ? "PlaybackHost stopped, slot restored Collapsed, owner alive" : "player did not close within 10s");

            int callsAfterClose;
            lock (progressGate)
                callsAfterClose = progressCalls;
            Log.Line($"player_close progress_calls_before={callsBeforeClose} after={callsAfterClose} closed_event={closed} slot={slot.Visibility} view_children={slot.Children.Count} owner_visible={owner.IsVisible}");

            int dispDuring = DispatcherExceptionCount() - dispatcherAtRun;
            Check("player-dispatcher-clean", dispDuring == 0, $"{dispDuring} unhandled dispatcher exception(s) during playback/close");
        }
        catch (Exception ex)
        {
            Fail("player-run", Describe(ex));
        }
        finally
        {
            try
            {
                if (IsActive(owner))
                    Stop(owner);
            }
            catch
            {
                // ignored
            }
            PumpFor(TimeSpan.FromMilliseconds(150));
            try
            {
                if (owner.IsVisible)
                    owner.Close();
            }
            catch
            {
                // ignored
            }
            PumpFor(TimeSpan.FromMilliseconds(150));
        }
    }

    private static object CreateStreamOption(Type streamType, string label, string url)
    {
        var ctors = streamType
            .GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .OrderByDescending(c => c.GetParameters().Length)
            .ToArray();

        foreach (var ctor in ctors)
        {
            var parameters = ctor.GetParameters();
            if (parameters.Length < 2 ||
                parameters[0].ParameterType != typeof(string) ||
                parameters[1].ParameterType != typeof(string))
                continue;

            var args = new object?[parameters.Length];
            args[0] = label;
            args[1] = url;
            bool supported = true;
            for (int i = 2; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (p.HasDefaultValue)
                    args[i] = p.DefaultValue;
                else if (p.ParameterType == typeof(int))
                    args[i] = 0;
                else if (p.ParameterType == typeof(string))
                    args[i] = string.Empty;
                else if (p.ParameterType == typeof(double))
                    args[i] = 0d;
                else
                {
                    supported = false;
                    break;
                }
            }

            if (supported)
                return ctor.Invoke(args);
        }

        throw new MissingMethodException("StreamOption(string, string, ...) constructor not found");
    }

    private static bool IsErrorVisible(FrameworkElement element, out string title, out string text)
    {
        title = string.Empty;
        text = string.Empty;
        try
        {
            var panel = FindNamed<UIElement>(element, "ErrorPanel");
            title = FindNamed<TextBlock>(element, "ErrorTitleText")?.Text ?? string.Empty;
            text = FindNamed<TextBlock>(element, "ErrorText")?.Text ?? string.Empty;
            return panel != null && panel.Visibility == Visibility.Visible;
        }
        catch
        {
            return false;
        }
    }

    private static T? FindNamed<T>(FrameworkElement element, string name) where T : class
    {
        try
        {
            if (element.FindName(name) is T named)
                return named;
        }
        catch
        {
            // fall through to generated field lookup
        }

        try
        {
            var field = element.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return field?.GetValue(element) as T;
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------------
    // Dispatcher pump / results / cleanup
    // ---------------------------------------------------------------------

    internal static void DoEvents()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    internal static bool PumpUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            DoEvents();
            if (condition())
                return true;
            if (DateTime.UtcNow >= deadline)
                return false;
            Thread.Sleep(15);
        }
    }

    internal static void PumpFor(TimeSpan duration)
    {
        var deadline = DateTime.UtcNow + duration;
        while (true)
        {
            DoEvents();
            if (DateTime.UtcNow >= deadline)
                break;
            Thread.Sleep(15);
        }
        DoEvents();
    }

    private bool Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            _passes++;
            Log.Line("PASS " + name + (detail.Length > 0 ? " | " + detail : string.Empty));
        }
        else
        {
            _failures++;
            Log.Line("FAIL " + name + (detail.Length > 0 ? " | " + detail : string.Empty));
        }
        return ok;
    }

    private void Fail(string name, string detail) => Check(name, false, detail);

    private void Warn(string name, string detail)
    {
        _warnings++;
        Log.Line("WARN " + name + " | " + detail);
    }

    private int TraceCount()
    {
        lock (_traceGate)
            return _trace.Count;
    }

    private int Finish()
    {
        int traceCount = TraceCount();
        if (traceCount > 0)
        {
            List<string> entries;
            lock (_traceGate)
                entries = _trace.Take(20).ToList();
            Log.Line($"wpf_trace_entries={traceCount}");
            foreach (var entry in entries)
                Log.Line("WPF_TRACE " + entry.Replace("\r", " ").Replace("\n", " "));
            if (_opt.Strict)
                Check("wpf-trace-clean-strict", false, $"{traceCount} WPF binding/markup trace entries (--strict)");
            else
                Log.Line($"WARN wpf-trace | {traceCount} WPF binding/markup trace entries (not fatal without --strict)");
        }
        else
        {
            Log.Line("wpf_trace_entries=0");
            if (_opt.Strict)
                Check("wpf-trace-clean-strict", true, "no WPF binding/markup trace entries");
        }

        int taskExceptions = TaskExceptionCount();
        if (taskExceptions > 0)
            Log.Line($"info_unobserved_task_exceptions={taskExceptions}");

        try
        {
            var after = SnapshotOwner(_ownerDataDir);
            bool untouched = after.Equals(_ownerBefore);
            Check("owner-data-untouched", untouched,
                untouched
                    ? $"unchanged snapshot of {Path.Combine(_ownerDataDir, "state.json")} and its directory"
                    : $"owner snapshot changed: before={_ownerBefore}; after={after}");
        }
        catch (Exception ex)
        {
            Warn("owner-data-check", ex.Message);
        }

        try
        {
            var files = Directory.Exists(_isolatedDir)
                ? Directory.GetFiles(_isolatedDir, "*", SearchOption.AllDirectories)
                : Array.Empty<string>();
            Log.Line($"isolated_files={files.Length}" +
                     (files.Length > 0
                         ? ": " + string.Join(", ", files.Take(12).Select(f => Path.GetRelativePath(_isolatedDir, f)))
                         : string.Empty));
        }
        catch (Exception ex)
        {
            Log.Line("isolated_files_warning: " + ex.Message);
        }

        if (!_opt.KeepData)
        {
            bool deleted = TryDeleteDirectory(_isolatedDir);
            _cleaned = true;
            Log.Line("isolated_cleanup=" + (deleted ? "deleted" : "left-in-temp"));
        }
        else
        {
            Log.Line("isolated_cleanup=kept");
        }

        int exit = _failures == 0 ? 0 : 1;
        Log.Line($"SUMMARY result={(exit == 0 ? "PASS" : "FAIL")} checks_passed={_passes} checks_failed={_failures} warnings={_warnings} wpf_trace={traceCount}");
        return exit;
    }

    private static OwnerSnapshot SnapshotOwner(string directory)
    {
        bool dirExists = Directory.Exists(directory);
        DateTime dirWrite = dirExists ? Directory.GetLastWriteTimeUtc(directory) : DateTime.MinValue;
        var statePath = Path.Combine(directory, "state.json");
        bool stateExists = File.Exists(statePath);
        long length = 0;
        DateTime stateWrite = DateTime.MinValue;
        if (stateExists)
        {
            var info = new FileInfo(statePath);
            length = info.Length;
            stateWrite = info.LastWriteTimeUtc;
        }
        return new OwnerSnapshot(dirExists, dirWrite, stateExists, length, stateWrite);
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool PathsEqual(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsUnder(string path, string directory)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var fullDir = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullDir, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Exception Unwrap(Exception ex)
    {
        while (true)
        {
            if (ex is TargetInvocationException tie && tie.InnerException != null)
            {
                ex = tie.InnerException;
                continue;
            }
            if (ex is TypeInitializationException tse && tse.InnerException != null)
            {
                ex = tse.InnerException;
                continue;
            }
            if (ex is AggregateException agg && agg.InnerExceptions.Count == 1)
            {
                ex = agg.InnerExceptions[0];
                continue;
            }
            return ex;
        }
    }

    private static string Describe(Exception ex)
    {
        var inner = Unwrap(ex);
        return $"{inner.GetType().FullName}: {inner.Message}\n{inner.StackTrace}";
    }
}
