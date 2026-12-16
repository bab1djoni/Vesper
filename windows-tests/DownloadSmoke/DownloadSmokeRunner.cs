using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Vesper.DownloadSmoke;

/// <summary>
/// Drives the real DownloadManager/LiveDownloadBackend through StartTorrent/Show/StopAsync against
/// FakeEngine. Uses the internal directory override so all files stay in a private temp folder,
/// and enables VESPER_FAKE_VIDEO_HEADERS=1 only in this smoke process so media signature checks pass.
/// </summary>
internal sealed class DownloadSmokeRunner : IDisposable
{
    private const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

    private const long FakeDefaultLength = 1_000_003;
    private static readonly string ChoiceId = "local_" + new string('A', 43);

    private readonly string _isolatedRoot;
    private readonly string _dataDir;
    private readonly string _downloadDir;
    private readonly string _fakeLog;
    private readonly string _runToken = Guid.NewGuid().ToString("N")[..10];
    private readonly List<Exception> _dispatcherExceptions = new();
    private readonly object _exceptionGate = new();
    private readonly int _episodeBase = 40000 + Random.Shared.Next(1000, 9000);

    private Assembly? _vesper;
    private Type? _managerType;
    private Type? _backendType;
    private Type? _itemType;
    private Type? _filesType;
    private Application? _app;
    private Window? _owner;
    private object? _manager;

    private ConstructorInfo? _managerOwnerCtor;
    private ConstructorInfo? _managerTestCtor;
    private MethodInfo? _startTorrent;
    private MethodInfo? _show;
    private MethodInfo? _stopAsync;
    private MethodInfo? _cancel;
    private MethodInfo? _buildBaseName;
    private PropertyInfo? _itemsProperty;
    private PropertyInfo? _downloadDirectoryProperty;
    private FieldInfo? _windowField;

    private int _testsRun;
    private int _testsPassed;
    private int _expectationFailures;
    private int _expectationPasses;
    private bool _stopped;
    private bool _disposed;

    public DownloadSmokeRunner()
    {
        _isolatedRoot = Path.Combine(Path.GetTempPath(), $"vesper-download-smoke-{Environment.ProcessId}-{Guid.NewGuid():N}");
        _dataDir = Path.Combine(_isolatedRoot, "data");
        _downloadDir = Path.Combine(_isolatedRoot, "downloads");
        _fakeLog = Path.Combine(_isolatedRoot, "fake-engine.log");
        Directory.CreateDirectory(_isolatedRoot);
        Directory.CreateDirectory(_dataDir);

        // Must be set before any Vesper type (StateStore/App/DownloadManager) is loaded.
        Environment.SetEnvironmentVariable("VESPER_DATA_DIR", _dataDir);
        Environment.SetEnvironmentVariable("VESPER_FAKE_LOG", _fakeLog);
        Environment.SetEnvironmentVariable("VESPER_FAKE_VIDEO_HEADERS", "1");
        EnsureDotnetRoot();
    }

    private static void EnsureDotnetRoot()
    {
        var candidates = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { candidates.Add(Path.GetFullPath(path)); } catch { }
        }

        Add(Environment.GetEnvironmentVariable("DOTNET_ROOT"));
        Add(Environment.GetEnvironmentVariable("DOTNET_ROOT_X64"));
        string? hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath))
        {
            try { Add(Path.GetDirectoryName(hostPath)); } catch { }
        }

        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            try
            {
                var dir = new DirectoryInfo(start);
                for (int depth = 0; depth < 12 && dir != null; depth++, dir = dir.Parent)
                {
                    Add(Path.Combine(dir.FullName, "tools", "dotnet-win8"));
                    if (dir.Parent != null)
                        Add(Path.Combine(dir.Parent.FullName, "tools", "dotnet-win8"));
                }
            }
            catch { }
        }
        Add(@"C:\Program Files\dotnet");

        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string shared = Path.Combine(candidate, "shared", "Microsoft.NETCore.App");
                if (!Directory.Exists(shared)) continue;
                if (!Directory.EnumerateDirectories(shared, "8.*").Any()) continue;
                Environment.SetEnvironmentVariable("DOTNET_ROOT", candidate);
                Environment.SetEnvironmentVariable("DOTNET_ROOT_X64", candidate);
                Log.Line("dotnet_root_for_fake_engine=" + candidate);
                return;
            }
            catch { }
        }
        Log.Line("dotnet_root_for_fake_engine=<not found>; vesper-engine.exe may fail to start");
    }

    public int Run()
    {
        Log.Line("=== Vesper DownloadManager smoke ===");
        Log.Line($"pid={Environment.ProcessId}; apartment={Thread.CurrentThread.GetApartmentState()}; run_token={_runToken}");
        Log.Line($"base_dir={AppContext.BaseDirectory}");
        Log.Line($"isolated_root={_isolatedRoot}");
        Log.Line($"download_dir={_downloadDir}");
        Log.Line($"data_dir={_dataDir}");
        Log.Line($"fake_engine_log={_fakeLog}");

        Expect(Thread.CurrentThread.GetApartmentState() == ApartmentState.STA, "sta-apartment", Thread.CurrentThread.GetApartmentState().ToString());
        Expect(File.Exists(Path.Combine(AppContext.BaseDirectory, "vesper-engine.exe")), "fake-engine-present",
            Path.Combine(AppContext.BaseDirectory, "vesper-engine.exe"));

        if (!TryLoadTypes()) return Finish();
        if (!TryCreateApplication()) return Finish();
        if (!TryCreateManager()) return Finish();

        RunTest("manager_api_show_and_private_directory", ManagerApiAndShow);
        RunTest("completed_torrent_saves_full_bytes_and_mkv", CompletedTorrent);
        RunTest("completed_torrent_uses_engine_extension_mp4", CompletedTorrentExtension);
        RunTest("truncated_torrent_leaves_no_final_or_partial", TruncatedTorrent);
        RunTest("cancelled_torrent_leaves_no_final_or_partial", CancelledTorrent);
        RunTest("graceful_stop_cancels_active_torrent_without_files", GracefulStop);

        return Finish();
    }

    // ------------------------------------------------------------------
    // Setup
    // ------------------------------------------------------------------

    private bool TryLoadTypes()
    {
        try
        {
            _vesper = Assembly.Load("Vesper");
        }
        catch (Exception first)
        {
            string local = Path.Combine(AppContext.BaseDirectory, "Vesper.dll");
            if (File.Exists(local))
            {
                try { _vesper = Assembly.LoadFrom(local); }
                catch (Exception second) { Log.Line("Vesper load fallback failed: " + second); }
            }
            if (_vesper == null) Log.Line("Vesper load failed: " + first.Message);
        }

        if (_vesper == null)
        {
            Expect(false, "load-vesper", "Vesper.dll could not be loaded");
            return false;
        }
        Log.Line($"vesper={_vesper.FullName}; location={_vesper.Location}");

        _managerType = _vesper.GetType("Vesper.DownloadManager", false);
        _backendType = _vesper.GetType("Vesper.DownloadBackend", false);
        _itemType = _vesper.GetType("Vesper.DownloadItem", false);
        _filesType = _vesper.GetType("Vesper.DownloadFiles", false);
        Type? windowType = _vesper.GetType("Vesper.DownloadsWindow", false);
        Type? choiceType = _vesper.GetType("Vesper.TorrentChoice", false);
        Type? filmType = _vesper.GetType("Vesper.Film", false);

        bool typesOk =
            Expect(_managerType != null, "type-DownloadManager", _managerType?.FullName ?? "<missing>") &
            Expect(_backendType != null, "type-DownloadBackend", _backendType?.FullName ?? "<missing>") &
            Expect(_itemType != null, "type-DownloadItem", _itemType?.FullName ?? "<missing>") &
            Expect(_filesType != null, "type-DownloadFiles", _filesType?.FullName ?? "<missing>") &
            Expect(windowType != null && typeof(Window).IsAssignableFrom(windowType), "type-DownloadsWindow",
                windowType?.FullName ?? "<missing>") &
            Expect(choiceType != null, "type-TorrentChoice", choiceType?.FullName ?? "<missing>") &
            Expect(filmType != null, "type-Film", filmType?.FullName ?? "<missing>");
        if (!typesOk || _managerType == null || _itemType == null || _backendType == null || _filesType == null ||
            filmType == null || choiceType == null)
            return false;

        _managerOwnerCtor = _managerType.GetConstructor(AnyInstance, null, new[] { typeof(Window) }, null);
        _managerTestCtor = _managerType.GetConstructor(AnyInstance, null,
            new[] { typeof(Window), _backendType!, typeof(string) }, null);
        _startTorrent = _managerType.GetMethod("StartTorrent", AnyInstance, null,
            new[] { filmType, typeof(int), typeof(int), choiceType }, null);
        _show = _managerType.GetMethod("Show", AnyInstance, null, Type.EmptyTypes, null);
        _stopAsync = _managerType.GetMethod("StopAsync", AnyInstance, null, Type.EmptyTypes, null);
        _cancel = _managerType.GetMethod("Cancel", AnyInstance, null, new[] { _itemType! }, null);
        _itemsProperty = _managerType.GetProperty("Items", AnyInstance);
        _downloadDirectoryProperty = _managerType.GetProperty("DownloadDirectory", AnyInstance);
        _windowField = _managerType.GetField("window", AnyInstance);
        _buildBaseName = _filesType.GetMethod("BuildBaseName", AnyStatic);

        bool membersOk =
            Expect(_managerOwnerCtor != null, "ctor-DownloadManager(Window)", _managerOwnerCtor?.ToString() ?? "<missing>") &
            Expect(_managerTestCtor != null, "ctor-DownloadManager(Window,backend,directory)", _managerTestCtor?.ToString() ?? "<missing>") &
            Expect(_startTorrent != null && _startTorrent.IsPublic, "api-StartTorrent(Film,int,int,TorrentChoice)", _startTorrent?.ToString() ?? "<missing>") &
            Expect(_show != null && _show.IsPublic && _show.ReturnType == typeof(void), "api-Show()", _show?.ToString() ?? "<missing>") &
            Expect(_stopAsync != null && _stopAsync.IsPublic && _stopAsync.ReturnType == typeof(Task), "api-Task StopAsync()", _stopAsync?.ToString() ?? "<missing>") &
            Expect(_cancel != null, "internal-Cancel(DownloadItem)", _cancel?.ToString() ?? "<missing>") &
            Expect(_itemsProperty != null, "internal-Items", _itemsProperty?.ToString() ?? "<missing>") &
            Expect(_downloadDirectoryProperty != null, "internal-DownloadDirectory", _downloadDirectoryProperty?.ToString() ?? "<missing>") &
            Expect(_windowField != null, "private-window-field", _windowField?.ToString() ?? "<missing>") &
            Expect(_buildBaseName != null, "internal-BuildBaseName", _buildBaseName?.ToString() ?? "<missing>");
        return membersOk;
    }

    private bool TryCreateApplication()
    {
        try
        {
            Type? appType = _vesper!.GetType("Vesper.App", false);
            if (appType == null || !typeof(Application).IsAssignableFrom(appType))
            {
                Expect(false, "create-Vesper.App", "Vesper.App missing or not a WPF Application");
                return false;
            }
            _app = (Application?)Activator.CreateInstance(appType);
            if (_app == null)
            {
                Expect(false, "create-Vesper.App", "Activator returned null");
                return false;
            }
            MethodInfo? init = appType.GetMethod("InitializeComponent", AnyInstance, null, Type.EmptyTypes, null);
            if (init == null)
            {
                Expect(false, "Vesper.App.InitializeComponent", "missing");
                return false;
            }
            init.Invoke(_app, null);
            _app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _app.DispatcherUnhandledException += (_, e) =>
            {
                lock (_exceptionGate) _dispatcherExceptions.Add(e.Exception);
                Log.Line("WPF_DISPATCHER_EXCEPTION " + e.Exception);
                e.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                lock (_exceptionGate) _dispatcherExceptions.Add(e.Exception);
                Log.Line("UNOBSERVED_TASK_EXCEPTION " + e.Exception);
                e.SetObserved();
            };
            LoadFonts(_app);
            Log.Line($"application={_app.GetType().FullName}; resources={_app.Resources.Count}");

            _owner = new Window
            {
                Title = "Vesper DownloadSmoke owner",
                Width = 1,
                Height = 1,
                Left = -32000,
                Top = -32000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                WindowStyle = WindowStyle.ToolWindow,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            bool loaded = false;
            _owner.Loaded += (_, _) => loaded = true;
            _owner.Show();
            bool settled = PumpUntil(() => loaded, 5000);
            Log.Line($"owner_window loaded={loaded} visible={_owner.IsVisible} settled={settled} at {_owner.Left},{_owner.Top}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Line("CreateApplication failed: " + ex);
            Expect(false, "create-Vesper.App", ex.Message);
            return false;
        }
    }

    private void LoadFonts(Application app)
    {
        try
        {
            string directory = AppContext.BaseDirectory;
            if (!directory.EndsWith(Path.DirectorySeparatorChar)) directory += Path.DirectorySeparatorChar;
            var baseUri = new Uri(directory, UriKind.Absolute);
            foreach ((string file, string key, string family) in new[]
                     {
                         ("Onest.ttf", "OnestFont", "Onest"),
                         ("Unbounded.ttf", "UnboundedFont", "Unbounded"),
                     })
            {
                string path = Path.Combine(directory, file);
                if (File.Exists(path)) app.Resources[key] = new FontFamily(baseUri, "./#" + family);
            }
        }
        catch (Exception ex)
        {
            Log.Line("LoadFonts warning: " + ex.Message);
        }
    }

    private bool TryCreateManager()
    {
        try
        {
            if (_backendType == null || _managerType == null || _owner == null) return false;
            MethodInfo? createLive = _backendType.GetMethod("CreateLive", AnyStatic);
            if (createLive == null)
            {
                Expect(false, "DownloadBackend.CreateLive", "missing");
                return false;
            }
            object? backend = createLive.Invoke(null, new object?[] { _owner });
            if (backend == null)
            {
                Expect(false, "DownloadBackend.CreateLive", "returned null");
                return false;
            }
            _manager = _managerTestCtor!.Invoke(new object?[] { _owner, backend, _downloadDir });
            Log.Line($"manager={_managerType.FullName}; backend={backend.GetType().FullName}");
            return true;
        }
        catch (Exception ex)
        {
            Log.Line("CreateManager failed: " + ex);
            Expect(false, "create-DownloadManager", ex.Message);
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Tests
    // ------------------------------------------------------------------

    private void ManagerApiAndShow()
    {
        object manager = _manager!;
        string actualDir = (string)_downloadDirectoryProperty!.GetValue(manager)!;
        Expect(PathsEqual(actualDir, _downloadDir), "manager-uses-private-temp-directory", actualDir);
        Expect(IsUnder(actualDir, _isolatedRoot), "private-directory-inside-isolated-root", _isolatedRoot);
        Expect(!PathsEqual(actualDir, GetDefaultDownloadsDirectory()), "does-not-use-user-default-directory",
            GetDefaultDownloadsDirectory());
        Expect(ItemCount(manager) == 0, "starts-with-empty-list", "items=" + ItemCount(manager));

        _show!.Invoke(manager, null);
        MoveWindowOffscreen();
        PumpFor(100);
        Window? window = _windowField!.GetValue(manager) as Window;
        Expect(window != null, "show-creates-DownloadsWindow", window?.GetType().FullName ?? "<null>");
        Expect(window == null || !window.ShowInTaskbar, "window-not-in-taskbar",
            window == null ? "<no window>" : $"ShowInTaskbar={window.ShowInTaskbar}");
        if (window != null)
        {
            MoveWindowOffscreen();
            Log.Line($"downloads_window type={window.GetType().FullName} left={window.Left} top={window.Top} " +
                     $"visible={window.IsVisible} loaded={window.IsLoaded}");
        }
    }

    private void CompletedTorrent()
    {
        string title = "VesperSmoke-" + _runToken;
        JobInfo job = StartJob(title, series: false, season: 0, episode: 0);
        bool terminal = WaitTerminal(job.Item, 25000);
        Expect(terminal, "terminal-state", DescribeItem(job.Item));
        if (!terminal) { CancelIfActive(job.Item); return; }

        string state = StateOf(job.Item);
        Expect(state == "Completed", "state-completed", DescribeItem(job.Item));
        string expectedPath = Path.Combine(_downloadDir, job.BaseName + ".mkv");
        string actualPath = FilePathOf(job.Item);
        Expect(actualPath.Length > 0 && PathsEqual(actualPath, expectedPath), "item-file-path", $"actual=\"{actualPath}\" expected=\"{expectedPath}\"");
        Expect(File.Exists(expectedPath), "final-file-exists", expectedPath);
        Expect(PathsEqual(Path.GetExtension(expectedPath), ".mkv"), "final-extension-mkv", expectedPath);
        Expect(File.Exists(actualPath) && PathsEqual(Path.GetExtension(actualPath), ".mkv"), "item-path-extension-mkv", actualPath);

        if (File.Exists(expectedPath))
        {
            string detail = VerifyBytes(expectedPath, FakeDefaultLength, ".mkv");
            Expect(detail.StartsWith("ok:", StringComparison.Ordinal), "saved-bytes-exact", detail);
        }
        Expect(FilesMatchingBase(job.BaseName).Length == 1, "only-final-file-remains",
            string.Join("; ", FilesMatchingBase(job.BaseName).Select(Path.GetFileName)));
        ExpectNoPartial(job.BaseName);
        Expect(FileSize(actualPath) == FakeDefaultLength, "item-size-matches", $"size={FileSize(actualPath)} expected={FakeDefaultLength}");
    }

    private void CompletedTorrentExtension()
    {
        JobInfo job = StartJob("__auto_ext__", series: true, season: 823, episode: _episodeBase + 1);
        bool terminal = WaitTerminal(job.Item, 25000);
        Expect(terminal, "terminal-state", DescribeItem(job.Item));
        if (!terminal) { CancelIfActive(job.Item); return; }

        string state = StateOf(job.Item);
        Expect(state == "Completed", "state-completed", DescribeItem(job.Item));
        string expectedPath = Path.Combine(_downloadDir, job.BaseName + ".mp4");
        string actualPath = FilePathOf(job.Item);
        Expect(actualPath.Length > 0 && PathsEqual(actualPath, expectedPath), "item-file-path-mp4", $"actual=\"{actualPath}\" expected=\"{expectedPath}\"");
        Expect(File.Exists(expectedPath), "final-file-exists", expectedPath);
        Expect(PathsEqual(Path.GetExtension(expectedPath), ".mp4"), "engine-extension-mp4", expectedPath);
        if (File.Exists(expectedPath))
        {
            string detail = VerifyBytes(expectedPath, FakeDefaultLength, ".mp4");
            Expect(detail.StartsWith("ok:", StringComparison.Ordinal), "saved-bytes-exact", detail);
        }
        Expect(FilesMatchingBase(job.BaseName).Length == 1, "only-final-file-remains",
            string.Join("; ", FilesMatchingBase(job.BaseName).Select(Path.GetFileName)));
        ExpectNoPartial(job.BaseName);
    }

    private void TruncatedTorrent()
    {
        JobInfo job = StartJob("__truncated__", series: true, season: 831, episode: _episodeBase + 2);
        bool terminal = WaitTerminal(job.Item, 25000);
        Expect(terminal, "terminal-state", DescribeItem(job.Item));
        if (!terminal) { CancelIfActive(job.Item); return; }

        string state = StateOf(job.Item);
        Expect(state == "Failed", "state-failed", DescribeItem(job.Item));
        Expect(FilePathOf(job.Item).Length == 0, "item-has-no-final-path", FilePathOf(job.Item));
        ExpectNoOwnedFiles(job.BaseName, "no-final-or-partial-after-truncation");
        Log.Line("  truncation failure status: " + StatusOf(job.Item));
    }

    private void CancelledTorrent()
    {
        JobInfo job = StartJob("__readhang__", series: true, season: 841, episode: _episodeBase + 3);
        string? part = WaitForPart(job, 15000);
        Expect(part != null, "partial-created-before-cancel", part ?? DescribeItem(job.Item));
        if (part == null) { CancelIfActive(job.Item); return; }
        Log.Line("  partial before cancel: " + Path.GetFileName(part) + " size=" + FileSize(part));

        _cancel!.Invoke(_manager, new object?[] { job.Item });
        PumpOnce();
        bool terminal = WaitTerminal(job.Item, 20000);
        Expect(terminal, "terminal-state", DescribeItem(job.Item));
        if (!terminal) { CancelIfActive(job.Item); return; }

        Expect(StateOf(job.Item) == "Canceled", "state-canceled", DescribeItem(job.Item));
        Expect(FilePathOf(job.Item).Length == 0, "item-has-no-final-path", FilePathOf(job.Item));
        ExpectNoOwnedFiles(job.BaseName, "no-final-or-partial-after-cancel");
    }

    private void GracefulStop()
    {
        JobInfo job = StartJob("__readhang__", series: true, season: 851, episode: _episodeBase + 4);
        string? part = WaitForPart(job, 15000);
        Expect(part != null, "partial-created-before-stop", part ?? DescribeItem(job.Item));
        if (part == null) { CancelIfActive(job.Item); return; }

        Task stop = (Task)_stopAsync!.Invoke(_manager, null)!;
        bool stopDone = WaitTask(stop, 20000, out int stopMs);
        _stopped = stopDone;
        Expect(stopDone, "stop-async-completes", stopDone ? $"{stopMs}ms" : "timeout 20000ms");
        Expect(stopDone && !stop.IsFaulted && !stop.IsCanceled, "stop-async-success",
            stopDone ? $"status={stop.Status}" : "not completed");

        bool terminal = WaitTerminal(job.Item, 3000);
        Expect(terminal, "item-terminal-after-stop", DescribeItem(job.Item));
        if (terminal)
        {
            Expect(StateOf(job.Item) == "Canceled", "item-canceled-by-stop", DescribeItem(job.Item));
            Expect(FilePathOf(job.Item).Length == 0, "item-has-no-final-path", FilePathOf(job.Item));
            ExpectNoOwnedFiles(job.BaseName, "no-final-or-partial-after-graceful-stop");
        }

        Task second = (Task)_stopAsync.Invoke(_manager, null)!;
        bool secondDone = WaitTask(second, 5000, out int secondMs);
        Expect(secondDone && !second.IsFaulted, "stop-async-idempotent",
            secondDone ? $"{secondMs}ms sameTask={ReferenceEquals(stop, second)}" : "timeout");

        int countBefore = ItemCount(_manager!);
        StartRaw("VesperSmoke-after-stop-" + _runToken, series: false, season: 0, episode: 0);
        Expect(ItemCount(_manager!) == countBefore, "start-ignored-after-stop",
            $"before={countBefore} after={ItemCount(_manager!)}");
    }

    // ------------------------------------------------------------------
    // Job helpers
    // ------------------------------------------------------------------

    private sealed record JobInfo(object Item, string BaseName, string Title);

    private JobInfo StartJob(string title, bool series, int season, int episode)
    {
        int before = ItemCount(_manager!);
        object film = CreateFilm(title, series, season, episode);
        object choice = Activator.CreateInstance(
            _vesper!.GetType("Vesper.TorrentChoice", true)!, ChoiceId, "", "", 0, 7)!;
        string baseName = CreateBaseName(film, season, episode);
        _startTorrent!.Invoke(_manager, new object?[] { film, season, episode, choice });
        var items = GetItems(_manager!);
        if (items.Count != before + 1)
            throw new InvalidOperationException($"StartTorrent did not add one item (before={before}, after={items.Count})");
        object item = items[^1];
        Log.Line($"  started title=\"{title}\" series={series} S{season}E{episode} baseName=\"{baseName}\"");
        return new JobInfo(item, baseName, title);
    }

    private void StartRaw(string title, bool series, int season, int episode)
    {
        object film = CreateFilm(title, series, season, episode);
        object choice = Activator.CreateInstance(
            _vesper!.GetType("Vesper.TorrentChoice", true)!, ChoiceId, "", "", 0, 7)!;
        _startTorrent!.Invoke(_manager, new object?[] { film, season, episode, choice });
    }

    private object CreateFilm(string title, bool series, int season, int episode)
    {
        Type filmType = _vesper!.GetType("Vesper.Film", true)!;
        // Film(Id, Title, Original, Year, Series, Anime, Poster, Backdrop, Overview, Rating, Episodes=0, Season=1, Shiki=0, Liberty=0)
        return Activator.CreateInstance(filmType, AnyInstance, null, new object?[]
        {
            "smoke-" + Guid.NewGuid().ToString("N"), title, "Original", 2022, series, false,
            "", "", "", 8.0, 0, 1, 0, 0,
        }, CultureInfo.InvariantCulture)!;
    }

    private string CreateBaseName(object film, int season, int episode)
    {
        return (string)_buildBaseName!.Invoke(null, new object?[] { film, season, episode, "", "" })!;
    }

    private string? WaitForPart(JobInfo job, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        string lastState = "";
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            string[] parts = FilesMatchingBase(job.BaseName).Where(p => p.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (parts.Length > 0) return parts[0];
            string state = StateOf(job.Item);
            if (state != lastState)
            {
                Log.Line($"  item state={state} status=\"{StatusOf(job.Item)}\"");
                lastState = state;
            }
            if (IsTerminalState(state))
            {
                Log.Line("  item reached terminal state before partial file appeared: " + DescribeItem(job.Item));
                return null;
            }
            Thread.Sleep(10);
        }
        Log.Line("  timeout waiting for .part file for baseName " + job.BaseName);
        return null;
    }

    private void CancelIfActive(object item)
    {
        if (IsTerminalState(StateOf(item))) return;
        try
        {
            _cancel!.Invoke(_manager, new object?[] { item });
            bool terminal = WaitTerminal(item, 10000);
            Log.Line($"  cleanup cancel terminal={terminal} {DescribeItem(item)}");
        }
        catch (Exception ex)
        {
            Log.Line("  cleanup cancel warning: " + ex.Message);
        }
    }

    private void AwaitStopQuietly()
    {
        if (_manager == null || _stopped) return;
        try
        {
            Task stop = (Task)_stopAsync!.Invoke(_manager, null)!;
            bool done = WaitTask(stop, 20000, out int ms);
            _stopped = done;
            Log.Line($"cleanup StopAsync done={done} ms={ms} faulted={stop.IsFaulted}");
            if (done && stop.IsFaulted) Log.Line("cleanup StopAsync exception: " + stop.Exception);
        }
        catch (Exception ex)
        {
            Log.Line("cleanup StopAsync warning: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // Reflection accessors
    // ------------------------------------------------------------------

    private int ItemCount(object manager) => GetItems(manager).Count;

    private List<object> GetItems(object manager)
    {
        var result = new List<object>();
        if (_itemsProperty!.GetValue(manager) is IEnumerable enumerable)
        {
            foreach (object? item in enumerable)
                if (item != null) result.Add(item);
        }
        return result;
    }

    private static string StateOf(object item) =>
        item.GetType().GetProperty("State", AnyInstance)?.GetValue(item)?.ToString() ?? "";

    private static string StatusOf(object item) =>
        item.GetType().GetProperty("StatusText", AnyInstance)?.GetValue(item)?.ToString() ?? "";

    private static string FilePathOf(object item) =>
        item.GetType().GetProperty("FilePath", AnyInstance)?.GetValue(item)?.ToString() ?? "";

    private static string DescribeItem(object item)
    {
        string state = StateOf(item);
        string status = StatusOf(item);
        string path = FilePathOf(item);
        string title = item.GetType().GetProperty("Title", AnyInstance)?.GetValue(item)?.ToString() ?? "";
        return $"title=\"{title}\" state={state} status=\"{status}\" path=\"{path}\"";
    }

    private static bool IsTerminalState(string state) =>
        state is "Completed" or "Canceled" or "Failed";

    private bool WaitTerminal(object item, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        string lastState = "";
        while (true)
        {
            string state = StateOf(item);
            if (state != lastState)
            {
                Log.Line($"  item state={state} status=\"{StatusOf(item)}\"");
                lastState = state;
            }
            if (IsTerminalState(state)) return true;
            if (watch.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep(10);
        }
    }

    private bool WaitTask(Task task, int timeoutMs, out int elapsedMs)
    {
        var watch = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            if (watch.ElapsedMilliseconds >= timeoutMs) break;
            Thread.Sleep(5);
        }
        elapsedMs = (int)watch.ElapsedMilliseconds;
        return task.IsCompleted;
    }

    private void MoveWindowOffscreen()
    {
        Window? window = _manager == null || _windowField == null ? null : _windowField.GetValue(_manager) as Window;
        if (window == null) return;
        try
        {
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            if (window.Left > -30000 || window.Top > -30000)
            {
                window.Left = -32000;
                window.Top = -32000;
            }
        }
        catch (Exception ex)
        {
            Log.Line("MoveWindowOffscreen warning: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // Files and assertions
    // ------------------------------------------------------------------

    private string[] FilesMatchingBase(string baseName)
    {
        if (!Directory.Exists(_downloadDir)) return Array.Empty<string>();
        try
        {
            return Directory.GetFiles(_downloadDir)
                .Where(path => Path.GetFileName(path).StartsWith(baseName, StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Line("FilesMatchingBase warning: " + ex.Message);
            return Array.Empty<string>();
        }
    }

    private void ExpectNoPartial(string baseName)
    {
        string[] parts = FilesMatchingBase(baseName)
            .Where(path => path.EndsWith(".part", StringComparison.OrdinalIgnoreCase)).ToArray();
        Expect(parts.Length == 0, "no-partial-remains",
            parts.Length == 0 ? "none" : string.Join("; ", parts.Select(Path.GetFileName)));
    }

    private void ExpectNoOwnedFiles(string baseName, string label)
    {
        string[] files = FilesMatchingBase(baseName);
        Expect(files.Length == 0, label,
            files.Length == 0 ? "none" : string.Join("; ", files.Select(Path.GetFileName)));
    }

    private static readonly byte[] MkvHeader = { 0x1A, 0x45, 0xDF, 0xA3 };
    private static readonly byte[] Mp4Header =
    {
        0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p',
        (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0x00, 0x00, 0x00, 0x00,
        (byte)'m', (byte)'p', (byte)'4', (byte)'2', (byte)'i', (byte)'s', (byte)'o', (byte)'m',
    };

    private static string VerifyBytes(string path, long expectedLength, string extension)
    {
        try
        {
            byte[] data = File.ReadAllBytes(path);
            if (data.Length != expectedLength)
                return $"length={data.Length}, expected={expectedLength}";
            byte[] header = extension == ".mp4" ? Mp4Header : MkvHeader;
            for (long i = 0; i < data.Length; i++)
            {
                byte expected = i < header.Length
                    ? header[(int)i]
                    : (byte)((i * 31 + (i >> 8) * 7 + 11 + (i >> 16) * 3) & 0xFF);
                if (data[i] != expected)
                    return $"first mismatch at byte {i}: got {data[i]}, expected {expected}";
            }
            return $"ok:{data.Length} bytes match FakeEngine content with valid {extension} header";
        }
        catch (Exception ex)
        {
            return "read failed: " + ex.Message;
        }
    }

    private static long FileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : -1;
        }
        catch { return -1; }
    }

    private static string GetDefaultDownloadsDirectory()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home)) home = Path.GetTempPath();
        return Path.GetFullPath(Path.Combine(home, "Downloads", "Vesper"));
    }

    private static bool PathsEqual(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool IsUnder(string path, string root)
    {
        try
        {
            string fullPath = Path.GetFullPath(path);
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------
    // Test harness
    // ------------------------------------------------------------------

    private void RunTest(string name, Action body)
    {
        _testsRun++;
        int failuresBefore = _expectationFailures;
        int dispatcherBefore;
        lock (_exceptionGate) dispatcherBefore = _dispatcherExceptions.Count;
        Log.Line($"--- TEST {name} ---");
        try
        {
            body();
        }
        catch (Exception ex)
        {
            Log.Line("  unexpected exception: " + ex);
            Expect(false, "test-not-throw", ex.GetType().Name + ": " + ex.Message);
        }
        int dispatcherAfter;
        lock (_exceptionGate) dispatcherAfter = _dispatcherExceptions.Count;
        if (dispatcherAfter > dispatcherBefore)
            Expect(false, "no-dispatcher-exceptions", $"{dispatcherAfter - dispatcherBefore} new");
        if (_expectationFailures == failuresBefore)
        {
            _testsPassed++;
            Log.Line($"PASS {name}");
        }
        else
        {
            Log.Line($"FAIL {name} ({_expectationFailures - failuresBefore} failed checks)");
        }
    }

    private bool Expect(bool condition, string label, string detail)
    {
        if (condition)
        {
            _expectationPasses++;
            Log.Line($"  PASS {label}: {detail}");
            return true;
        }
        _expectationFailures++;
        Log.Line($"  FAIL {label}: {detail}");
        return false;
    }

    private int Finish()
    {
        Log.Line($"=== SUMMARY tests={_testsRun} passed={_testsPassed} checks_passed={_expectationPasses} checks_failed={_expectationFailures} ===");
        lock (_exceptionGate)
        {
            if (_dispatcherExceptions.Count > 0)
                Log.Line($"dispatcher/task exceptions observed: {_dispatcherExceptions.Count}");
        }
        bool ok = _testsRun > 0 && _testsPassed == _testsRun && _expectationFailures == 0;
        Log.Line(ok ? "ALL DOWNLOAD SMOKE TESTS PASSED" : "DOWNLOAD SMOKE TESTS FAILED");
        return ok ? 0 : 1;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { AwaitStopQuietly(); } catch { }
        try
        {
            if (_manager != null && _windowField?.GetValue(_manager) is Window window)
                window.Hide();
        }
        catch (Exception ex) { Log.Line("hide window warning: " + ex.Message); }
        try { _owner?.Hide(); }
        catch (Exception ex) { Log.Line("hide owner warning: " + ex.Message); }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                if (Directory.Exists(_isolatedRoot)) Directory.Delete(_isolatedRoot, recursive: true);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 7) Log.Line("temp cleanup warning: " + ex.Message);
                Thread.Sleep(60);
            }
        }
        Log.Line("isolated temp removed=" + !Directory.Exists(_isolatedRoot));
    }

    // ------------------------------------------------------------------
    // Dispatcher pumping
    // ------------------------------------------------------------------

    private static void PumpOnce()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static bool PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds >= timeoutMs) return false;
            PumpOnce();
            Thread.Sleep(5);
        }
        return true;
    }

    private static void PumpFor(int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            PumpOnce();
            Thread.Sleep(5);
        }
    }
}
