using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Vesper;

/// <summary>
/// Встраиваемый плеер Vesper для https MP4/HLS и range-потока локального
/// торрент-движка. Интерфейс живёт внутри VideoView, который LibVLCSharp.WPF
/// выносит в прозрачный слой поверх HWND видео (обход WPF airspace).
/// </summary>
public partial class PlayerWindow : UserControl
{
    private const long SeekStepMs = 10_000;
    private static readonly System.Text.Json.JsonElement SeekTiming = PlaybackCore.Call(new { op = "transport.timing" });
    private static readonly long SeekAccumulationWindowMs = SeekTiming.GetProperty("accumulation").GetInt64();
    private const int SeekApplyDelayMs = 160;
    private static readonly long SeekUiHoldMs = SeekTiming.GetProperty("hold").GetInt64();
    private const long ProgressIntervalMs = 5_000;
    private const double TimelineThumbWidth = 14.0;
    private const double ResizeEdge = 7.0;
    private const long MenuReopenGuardMs = 180;
    private const double ChromeSlideOffset = 20.0;
    private const int ChromeShowDurationMs = 180;
    private const int ChromeHideDurationMs = 220;
    private static readonly TimeSpan AutoHideDelay = TimeSpan.FromSeconds(2.5);

    private readonly string _title;
    private StreamOption _source;
    private CancellationTokenSource? _sourceChange;
    private long _sourcesClosedTick;
    private readonly long _startMs;
    private readonly Action<long, long> _progressCallback;

    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _seekIndicatorTimer;
    private readonly DispatcherTimer _clickTimer;
    private readonly DispatcherTimer _trackRefreshTimer;
    private readonly DispatcherTimer _seekApplyTimer;

    private readonly object _nativeLock = new();
    private bool _nativeReleased;

    private FontFamily _bodyFont = new("Segoe UI");
    private FontFamily _displayFont = new("Segoe UI");

    private LibVLC? _libVlc;
    private VlcMediaPlayer? _player;
    private Media? _media;
    private readonly CancellationTokenSource _opening = new();
    private RewindSession? _rewind;
    private Window? _overlayWindow;
    private Window? _hostWindow;
    private HwndSource? _overlaySource;

    private bool _uiReady;
    private bool _loaded;
    private bool _closing;
    private bool _disposed;
    private bool _restarting;

    // Полноэкранный режим принадлежит главному окну; здесь только состояние UI.
    private bool _isFullscreen;

    // Состояние воспроизведения.
    private PlayerSourceKind _sourceKind = PlayerSourceKind.Invalid;
    private long _durationMs;
    private long _positionMs;
    private long _pendingResumeMs;
    private long? _pendingSeekMs;
    private long _bufferEndMs;
    private float _bufferPercent;
    private long _latestPlayerTimeMs = -1;
    private long _latestPlayerLengthMs = -1;
    private long _lastObservedPlayerTimeMs = -1;
    private long _seekUiHoldUntil;
    private long? _pendingApplySeekMs;
    private bool _isOpening;
    private bool _isPlaying;
    private bool _isPaused;
    private bool _isBuffering;
    private bool _wantPaused;
    private bool _hasEnded;
    private bool _hasError;
    private bool _isScrubbing;
    private bool _hasVideoOutput;

    // Быстрая серия перемоток: 5 нажатий по 10 секунд дают 50 секунд.
    private long _seekTargetMs;
    private long _seekAccumMs;
    private long _lastSeekTick;
    private bool _seekTargetValid;

    // Дорожки.
    private List<PlayerTrackOption> _audioOptions = new();
    private List<PlayerTrackOption> _subtitleOptions = new();
    private bool _audioChosenByUser;
    private bool _subtitleChosenByUser;
    private int _currentAudioTrackId = -1;
    private int _currentSubtitleTrackId = -1;
    private int _lastAutoAudioId = int.MinValue;
    private int _lastAutoSubtitleId = int.MinValue;
    private long _audioMenuClosedTick;
    private long _subtitlesMenuClosedTick;
    private bool _suppressMenuClosed;
    private bool _lastOpenedSubtitlesMenu;

    // Громкость.
    private int _volume = 80;
    private int _volumeBeforeMute = 80;
    private bool _muted;
    private bool _updatingVolume;

    // Интерфейс.
    private bool _chromeVisible = true;
    private long _ignoreSurfaceClicksUntil;
    private enum PlayerLayoutMode { Wide, Medium, Compact }
    private PlayerLayoutMode _layoutMode = PlayerLayoutMode.Wide;
    private bool _shortLayout;

    // Сохранение прогресса.
    private long _lastProgressSaveAt;
    private long _lastSavedPositionMs = -1;
    private long _lastSavedDurationMs = -1;

    internal event Action? CloseRequested;

    internal bool IsFullscreen => _isFullscreen;

    /// <summary>Создаёт встраиваемый плеер. <paramref name="progress"/> вызывается на UI-потоке.</summary>
    public PlayerWindow(string title, StreamOption source, long startMs, Action<long, long> progress)
    {
        _title = (title ?? string.Empty).Trim();
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _startMs = Math.Max(0, startMs);
        _progressCallback = progress ?? throw new ArgumentNullException(nameof(progress));

        InitializeComponent();
        _uiReady = true;

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
        _uiTimer.Tick += UiTimer_Tick;

        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = AutoHideDelay };
        _autoHideTimer.Tick += AutoHideTimer_Tick;

        _seekIndicatorTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(SeekAccumulationWindowMs + 100),
        };
        _seekIndicatorTimer.Tick += SeekIndicatorTimer_Tick;

        _clickTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(230) };
        _clickTimer.Tick += ClickTimer_Tick;

        _trackRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(160),
        };
        _trackRefreshTimer.Tick += TrackRefreshTimer_Tick;

        // Серия быстрых нажатий «±10 с» сворачивается в один точный seek:
        // это особенно важно для HLS, где пять seek подряд перегружают демуксер.
        _seekApplyTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(SeekApplyDelayMs),
        };
        _seekApplyTimer.Tick += SeekApplyTimer_Tick;

        ApplyFonts();
        InitializeTitle();
        InitializeControls();

        Loaded += PlayerWindow_Loaded;
        PreviewKeyDown += PlayerWindow_PreviewKeyDown;
        SystemParameters.StaticPropertyChanged += SystemParameters_StaticPropertyChanged;
    }

    // ---------------------------------------------------------------------
    // Инициализация и шрифты
    // ---------------------------------------------------------------------

    private void ApplyFonts()
    {
        _bodyFont = ResolveFont("Onest", "Onest.ttf", "OnestFont", "Segoe UI");
        _displayFont = ResolveFont("Unbounded", "Unbounded.ttf", "UnboundedFont", "Segoe UI Semibold");

        FontFamily = _bodyFont;

        // OverlayRoot переносится в отдельное окно-оверлей, поэтому шрифт задаём
        // ему самому, а не наследуем от PlayerWindow.
        TextElement.SetFontFamily(OverlayRoot, _bodyFont);
        TitleText.FontFamily = _displayFont;
        ErrorTitleText.FontFamily = _displayFont;
        EndedTitleText.FontFamily = _displayFont;

        // Popup не наследует шрифты окна, поэтому задаём их явно.
        TextElement.SetFontFamily(SourcesPanel, _bodyFont);
        TextElement.SetFontFamily(AudioMenuPanel, _bodyFont);
        TextElement.SetFontFamily(SubtitlesMenuPanel, _bodyFont);
        AudioMenuTitle.FontFamily = _displayFont;
        SubtitlesMenuTitle.FontFamily = _displayFont;

        InstallToolTipStyle();
    }

    private void InstallToolTipStyle()
    {
        // ToolTip живёт в отдельном Popup-окне и не находит ресурсы PlayerWindow,
        // поэтому регистрируем тёмный стиль подсказок в ресурсах приложения,
        // если оболочка ещё не задала свой.
        try
        {
            var app = Application.Current;
            if (app == null)
                return;

            var key = typeof(ToolTip);
            if (app.Resources.Contains(key))
                return;
            if (FindResource("PlayerToolTipStyle") is not Style baseStyle)
                return;

            var style = new Style(typeof(ToolTip), baseStyle);
            style.Setters.Add(new Setter(Control.FontFamilyProperty, _bodyFont));
            style.Seal();
            app.Resources[key] = style;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("InstallToolTipStyle failed: " + ex.Message);
        }
    }

    private FontFamily ResolveFont(string familyName, string fileName, string appResourceKey, string fallbackName)
    {
        try
        {
            var baseDir = AppContext.BaseDirectory;
            if (!baseDir.EndsWith(Path.DirectorySeparatorChar))
                baseDir += Path.DirectorySeparatorChar;

            var path = Path.Combine(baseDir, fileName);
            if (File.Exists(path))
            {
                var baseUri = new Uri(baseDir, UriKind.Absolute);
                var candidate = new FontFamily(baseUri, "./#" + familyName);
                foreach (var typeface in candidate.GetTypefaces())
                {
                    if (typeface.TryGetGlyphTypeface(out _))
                    {
                        Debug.WriteLine($"Player font resolved from {path}: {familyName}");
                        return candidate;
                    }
                }

                // Второй способ для «свободных» файлов шрифтов рядом с приложением.
                try
                {
                    var families = Fonts.GetFontFamilies(baseUri, "./" + fileName);
                    foreach (var family in families)
                    {
                        if (family.Source.Contains(familyName, StringComparison.OrdinalIgnoreCase))
                            return family;
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Fonts.GetFontFamilies failed: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Player font loading failed: " + ex);
        }

        try
        {
            if (TryFindResource(appResourceKey) is FontFamily local)
                return local;
            if (Application.Current?.TryFindResource(appResourceKey) is FontFamily appFont)
                return appFont;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Font resource lookup failed: " + ex.Message);
        }

        return new FontFamily(fallbackName);
    }

    private void InitializeTitle()
    {
        var titleText = _title.Length > 0 ? _title : "Просмотр";
        TitleText.Text = titleText;
        TitleText.ToolTip = titleText;

        MetaText.Text = FormatSource(_source);
    }

    private static string FormatSource(StreamOption option)
    {
        var parts = new List<string>(3);
        var studio = (option.Studio ?? string.Empty).Trim();
        var label = (option.Label ?? string.Empty).Trim();
        if (studio.Length > 0)
            parts.Add(studio);
        if (label.Length > 0 && !label.Equals(studio, StringComparison.OrdinalIgnoreCase))
            parts.Add(label);
        if (option.Height > 0 && !label.Contains(option.Height + "p", StringComparison.OrdinalIgnoreCase))
            parts.Insert(0, option.Height + "p");
        if (option.RuntimeWarning.Length > 0)
            parts.Add(option.RuntimeWarning);
        return parts.Count > 0 ? string.Join("  ·  ", parts) : "Видео";
    }

    private void InitializeControls()
    {
        var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.95))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        };
        SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin);

        _updatingVolume = true;
        VolumeSlider.Value = _volume;
        _updatingVolume = false;

        _isOpening = true;
        ResetTrackUiForNewMedia();
        UpdateVolumeUi();
        UpdateFullscreenUi();
        UpdateTimelineUi();
        RefreshUiState();
    }

    private async void PlayerWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_loaded || _closing)
            return;
        _loaded = true;

        var host = Window.GetWindow(this);
        if (host != null)
        {
            _hostWindow = host;
            host.Closed += HostWindow_Closed;
        }

        AttachOverlayWindow();
        _uiTimer.Start();

        try
        {
            if (!TryInitializeEngine(out var error))
            {
                ShowError("Не удалось запустить видеодвижок", error);
                return;
            }

            var info = PlayerMedia.Resolve(_source.Url);
            if (PlayerMedia.CanRewind(info, _source))
            {
                var session = await RewindSession.TryOpenAsync(info, _opening.Token);
                if (_closing || _disposed)
                {
                    if (session != null) await session.DisposeAsync();
                    return;
                }
                _rewind = session;
            }
            StartPlaybackOnUi(_startMs);
            if (host is IPlaybackShell shell && SourceChoices(_source, shell.Sources).Count > 0)
                SourcesButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Player start failed: " + ex);
            Trace.TraceError("Player start failed: " + ex);
            ShowError("Не удалось запустить воспроизведение", LaunchErrorText(PlayerSourceKind.Invalid));
        }
    }

    private void HostWindow_Closed(object? sender, EventArgs e)
    {
        ClosePlayback();
    }

    private bool TryInitializeEngine(out string error)
    {
        error = string.Empty;
        try
        {
            Core.Initialize();
            var libVlc = new LibVLC("--no-video-title-show");
            _libVlc = libVlc;

            var player = new VlcMediaPlayer(libVlc);
            AttachPlayerEvents(player);
            _player = player;
            PlayerView.MediaPlayer = player;

            Interlocked.Exchange(ref _latestPlayerTimeMs, -1);
            Interlocked.Exchange(ref _latestPlayerLengthMs, -1);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("LibVLC init failed: " + ex);
            Trace.TraceError("LibVLC init failed: " + ex);
            error = "Не удалось загрузить библиотеки LibVLC. Переустановите приложение или повторите попытку.";

            try
            {
                if (_player != null)
                {
                    DetachPlayerEvents(_player);
                    _player.Dispose();
                }
            }
            catch
            {
                // ignore
            }

            _player = null;
            try
            {
                _libVlc?.Dispose();
            }
            catch
            {
                // ignore
            }

            _libVlc = null;
            try
            {
                PlayerView.MediaPlayer = null;
            }
            catch
            {
                // ignore
            }

            return false;
        }
    }

    // ---------------------------------------------------------------------
    // Окно-оверлей LibVLCSharp.WPF
    // ---------------------------------------------------------------------

    private void OverlayRoot_Loaded(object sender, RoutedEventArgs e)
    {
        AttachOverlayWindow();
        UpdateResponsiveLayout();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!_closing)
                FocusOverlayRoot();
        }));
    }

    private void AttachOverlayWindow()
    {
        Window? window;
        try
        {
            window = Window.GetWindow(OverlayRoot);
        }
        catch
        {
            window = null;
        }

        if (window == null || ReferenceEquals(window, _overlayWindow))
            return;

        DetachOverlayWindowEvents();
        _overlayWindow = window;
        _overlayWindow.PreviewKeyDown += OverlayWindow_PreviewKeyDown;
        _overlayWindow.Closing += OverlayWindow_Closing;
        _overlayWindow.Activated += OverlayWindow_Activated;
        _overlayWindow.SourceInitialized += OverlayWindow_SourceInitialized;
        HookOverlayWindowSource();
    }

    private void DetachOverlayWindowEvents()
    {
        if (_overlayWindow == null)
            return;

        try
        {
            _overlayWindow.PreviewKeyDown -= OverlayWindow_PreviewKeyDown;
            _overlayWindow.Closing -= OverlayWindow_Closing;
            _overlayWindow.Activated -= OverlayWindow_Activated;
            _overlayWindow.SourceInitialized -= OverlayWindow_SourceInitialized;
        }
        catch
        {
            // ignore
        }

        UnhookOverlayWindowSource();
        _overlayWindow = null;
    }

    private void OverlayWindow_SourceInitialized(object? sender, EventArgs e) => HookOverlayWindowSource();

    private void HookOverlayWindowSource()
    {
        if (_overlayWindow == null || _overlaySource != null)
            return;

        try
        {
            var hwnd = new WindowInteropHelper(_overlayWindow).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            var source = HwndSource.FromHwnd(hwnd);
            if (source == null)
                return;
            source.AddHook(OverlayWindow_WndProc);
            _overlaySource = source;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("HookOverlayWindowSource failed: " + ex.Message);
        }
    }

    private void UnhookOverlayWindowSource()
    {
        if (_overlaySource == null)
            return;

        try
        {
            _overlaySource.RemoveHook(OverlayWindow_WndProc);
        }
        catch
        {
            // ignore
        }

        _overlaySource = null;
    }

    private IntPtr OverlayWindow_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == PlayerNative.WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == PlayerNative.SC_CLOSE)
        {
            handled = true;
            QueueCloseFromOverlay();
            return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void OverlayWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePlayerKey(e))
            e.Handled = true;
    }

    private void OverlayWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing)
            return;

        // Alt+F4 или внешнее закрытие оверлея не должно оставлять окно плеера без интерфейса.
        e.Cancel = true;
        QueueCloseFromOverlay();
    }

    private void QueueCloseFromOverlay()
    {
        if (_closing || _disposed)
            return;

        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        {
            if (!_closing && !_disposed)
                RequestClose();
        }));
    }

    private void OverlayWindow_Activated(object? sender, EventArgs e)
    {
        if (_closing)
            return;

        HookOverlayWindowSource();

        var focused = Keyboard.FocusedElement;
        if (focused == null ||
            ReferenceEquals(focused, _overlayWindow) ||
            ReferenceEquals(focused, this))
        {
            FocusOverlayRoot();
        }
    }

    private void FocusOverlayRoot()
    {
        if (_closing || !OverlayRoot.IsLoaded)
            return;

        try
        {
            OverlayRoot.Focus();
            Keyboard.Focus(OverlayRoot);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("FocusOverlayRoot: " + ex.Message);
        }
    }

    internal void FocusPlayback()
    {
        if (_closing)
            return;

        FocusOverlayRoot();
        if (!ReferenceEquals(Keyboard.FocusedElement, OverlayRoot))
        {
            try
            {
                Focus();
                Keyboard.Focus(this);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("FocusPlayback: " + ex.Message);
            }
        }
    }

    // ---------------------------------------------------------------------
    // События LibVLC (приходят с фоновых потоков — только BeginInvoke)
    // ---------------------------------------------------------------------

    private void AttachPlayerEvents(VlcMediaPlayer player)
    {
        player.Opening += OnPlayerOpening;
        player.Playing += OnPlayerPlaying;
        player.Paused += OnPlayerPaused;
        player.Stopped += OnPlayerStopped;
        player.EndReached += OnPlayerEndReached;
        player.EncounteredError += OnPlayerEncounteredError;
        player.Buffering += OnPlayerBuffering;
        player.TimeChanged += OnPlayerTimeChanged;
        player.LengthChanged += OnPlayerLengthChanged;
        player.ESAdded += OnPlayerESAdded;
        player.ESDeleted += OnPlayerESDeleted;
        player.ESSelected += OnPlayerESSelected;
        player.Vout += OnPlayerVout;
    }

    private void DetachPlayerEvents(VlcMediaPlayer player)
    {
        player.Opening -= OnPlayerOpening;
        player.Playing -= OnPlayerPlaying;
        player.Paused -= OnPlayerPaused;
        player.Stopped -= OnPlayerStopped;
        player.EndReached -= OnPlayerEndReached;
        player.EncounteredError -= OnPlayerEncounteredError;
        player.Buffering -= OnPlayerBuffering;
        player.TimeChanged -= OnPlayerTimeChanged;
        player.LengthChanged -= OnPlayerLengthChanged;
        player.ESAdded -= OnPlayerESAdded;
        player.ESDeleted -= OnPlayerESDeleted;
        player.ESSelected -= OnPlayerESSelected;
        player.Vout -= OnPlayerVout;
    }

    private void PostToUi(Action action)
    {
        if (_closing || _disposed)
            return;

        var dispatcher = Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_closing || _disposed)
                return;

            try
            {
                action();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Player UI action failed: " + ex);
                Trace.TraceError("Player UI action failed: " + ex);
            }
        }));
    }

    private void OnPlayerOpening(object? sender, EventArgs e) => PostToUi(HandleOpening);
    private void OnPlayerPlaying(object? sender, EventArgs e) => PostToUi(HandlePlaying);
    private void OnPlayerPaused(object? sender, EventArgs e) => PostToUi(HandlePaused);
    private void OnPlayerStopped(object? sender, EventArgs e) => PostToUi(HandleStopped);
    private void OnPlayerEndReached(object? sender, EventArgs e) => PostToUi(HandleEndReached);

    private void OnPlayerEncounteredError(object? sender, EventArgs e) => PostToUi(() =>
    {
        if (_closing || _restarting || _hasEnded)
            return;

        SaveProgress(force: true);
        if (RetryWithoutCache()) return;
        ShowError(ErrorTitleForKind(_sourceKind), ErrorTextForKind(_sourceKind));
    });

    private bool RetryWithoutCache()
    {
        if (_rewind is not { } cache) return false;
        _rewind = null;
        _ = cache.DisposeAsync();
        _ = RestartPlaybackAsync(RecoveryPosition());
        return true;
    }

    private void OnPlayerBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        var cache = e.Cache;
        PostToUi(() => HandleBuffering(cache));
    }

    private void OnPlayerTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        // Самое частое событие: только атомарная запись, UI забирает значение по таймеру.
        Interlocked.Exchange(ref _latestPlayerTimeMs, e.Time);
    }

    private void OnPlayerLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        Interlocked.Exchange(ref _latestPlayerLengthMs, e.Length);
    }

    private void OnPlayerESAdded(object? sender, MediaPlayerESAddedEventArgs e) => PostToUi(ScheduleTrackRefresh);
    private void OnPlayerESDeleted(object? sender, MediaPlayerESDeletedEventArgs e) => PostToUi(ScheduleTrackRefresh);
    private void OnPlayerESSelected(object? sender, MediaPlayerESSelectedEventArgs e) => PostToUi(ScheduleTrackRefresh);

    private void OnPlayerVout(object? sender, MediaPlayerVoutEventArgs e)
    {
        var count = e.Count;
        PostToUi(() =>
        {
            if (_closing || _restarting)
                return;

            _hasVideoOutput = count > 0 || SafeVoutCount() > 0;
            UpdateBackdropUi();
        });
    }

    // ---------------------------------------------------------------------
    // Запуск, перезапуск и обработка состояний
    // ---------------------------------------------------------------------

    private void StartPlaybackOnUi(long fromMs)
    {
        if (_closing || _disposed)
            return;

        var player = _player;
        var libVlc = _libVlc;
        if (player == null || libVlc == null)
        {
            ShowError("Не удалось запустить видеодвижок", "Видеодвижок недоступен. Повторите попытку.");
            return;
        }

        fromMs = Math.Max(0, fromMs);
        PrepareForOpening(fromMs);

        var info = PlayerMedia.Resolve(_source.Url);
        if (!info.IsValid)
        {
            _sourceKind = info.Kind;
            ShowError("Не удалось открыть видео", info.ErrorMessage);
            return;
        }

        _sourceKind = info.Kind;
        try
        {
            var options = PlayerMedia.BuildMediaOptions(info.Kind, fromMs);
            var media = new Media(libVlc, _rewind?.Url ?? info.Location, FromType.FromLocation, options);
            _media = media;

            Interlocked.Exchange(ref _latestPlayerTimeMs, -1);
            Interlocked.Exchange(ref _latestPlayerLengthMs, -1);

            if (!player.Play(media))
            {
                ShowError("Не удалось запустить воспроизведение", LaunchErrorText(info.Kind));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("StartPlayback failed: " + ex);
            Trace.TraceError("StartPlayback failed: " + ex);
            ShowError("Не удалось запустить воспроизведение", LaunchErrorText(info.Kind));
        }
    }

    private void PrepareForOpening(long fromMs)
    {
        _audioChosenByUser = false;
        _subtitleChosenByUser = false;
        _lastAutoAudioId = int.MinValue;
        _lastAutoSubtitleId = int.MinValue;
        _audioOptions = new List<PlayerTrackOption>();
        _subtitleOptions = new List<PlayerTrackOption>();
        _currentAudioTrackId = -1;
        _currentSubtitleTrackId = -1;

        _durationMs = 0;
        _positionMs = Math.Max(0, fromMs);
        _pendingResumeMs = Math.Max(0, fromMs);
        _pendingSeekMs = null;
        _bufferEndMs = 0;
        _bufferPercent = 0;

        _isOpening = true;
        _isPlaying = false;
        _isPaused = false;
        _isBuffering = false;
        _wantPaused = false;
        _hasEnded = false;
        _hasError = false;
        _isScrubbing = false;
        _hasVideoOutput = false;

        ClearPendingSeekApply();
        ResetSeekAccumulation();
        _seekUiHoldUntil = Environment.TickCount64 + 1_000;
        _lastObservedPlayerTimeMs = -1;
        _lastProgressSaveAt = Environment.TickCount64;

        Interlocked.Exchange(ref _latestPlayerTimeMs, -1);
        Interlocked.Exchange(ref _latestPlayerLengthMs, -1);

        ResetTrackUiForNewMedia();
        UpdateTimelineUi();
        RefreshUiState();
        ShowChrome();
    }

    private async Task RestartPlaybackAsync(long fromMs, bool pauseOnStart = false)
    {
        if (_closing || _restarting)
            return;

        var player = _player;
        if (player == null)
            return;

        fromMs = Math.Max(0, fromMs);
        _restarting = true;
        try
        {
            CloseMenusProgrammatically(returnFocus: false);
            _trackRefreshTimer.Stop();
            PrepareForOpening(fromMs);

            var oldMedia = _media;
            _media = null;

            // Stop() в LibVLC 3 синхронный. Уводим его с UI-потока и не держим
            // UI-поток в ожидании VLC-потоков, иначе возможен дедлок с событиями.
            await Task.Run(() =>
            {
                lock (_nativeLock)
                {
                    if (!_nativeReleased)
                    {
                        try
                        {
                            player.Stop();
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine("Stop before restart failed: " + ex.Message);
                        }
                    }
                }
            }).ConfigureAwait(true);

            try
            {
                oldMedia?.Dispose();
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Old media dispose failed: " + ex.Message);
            }

            if (_closing || _disposed)
                return;

            StartPlaybackOnUi(fromMs);
            _wantPaused = pauseOnStart;
        }
        finally
        {
            _restarting = false;
        }
    }

    private long RecoveryPosition() => PlaybackCore.Call(new
    {
        op = "transport.resume", recover = true, position = _positionMs, bookmark = _pendingResumeMs,
    }).GetProperty("target").GetInt64();

    private async Task RetryPlaybackAsync()
    {
        if (_closing || _restarting)
            return;

        if (_player == null || _libVlc == null)
        {
            if (!TryInitializeEngine(out var initError))
            {
                ShowError("Не удалось запустить видеодвижок", initError);
                return;
            }
        }

        var plan = PlaybackCore.Call(new
        {
            op = "transport.resume", position = _positionMs > 0 ? _positionMs : -1,
            bookmark = _startMs, duration = _durationMs,
        });
        await RestartPlaybackAsync(plan.GetProperty("target").GetInt64());
    }

    private void HandleOpening()
    {
        if (_closing || _restarting)
            return;

        _isOpening = true;
        _isBuffering = false;
        _hasError = false;
        _hasEnded = false;
        RefreshUiState();
        ShowChrome();
    }

    internal StreamOption? LastPlayedSource { get; private set; }

    private void HandlePlaying()
    {
        if (_closing || _restarting)
            return;

        LastPlayedSource = _source;
        _isOpening = false;
        _isPlaying = true;
        _isPaused = false;
        _isBuffering = false;
        _hasError = false;
        _hasEnded = false;
        _lastObservedPlayerTimeMs = -1;
        if (SafeVoutCount() > 0)
            _hasVideoOutput = true;

        var length = SafeGetLength();
        if (length > 0)
            SetDuration(length);

        var now = Environment.TickCount64;
        long? target = null;
        if (_pendingSeekMs.HasValue)
        {
            target = _pendingSeekMs;
            _pendingSeekMs = null;
            _pendingResumeMs = 0;
        }
        else if (_pendingResumeMs > 0)
        {
            target = _pendingResumeMs;
            _pendingResumeMs = 0;
        }

        if (target.HasValue)
        {
            var plan = PlaybackCore.Call(new
            {
                op = "transport.resume", vlc = true, position = target.Value,
                duration = _durationMs, current = SafeGetTime(),
            });
            var seekTo = plan.GetProperty("target").GetInt64();
            if (seekTo > 0)
            {
                if (plan.GetProperty("apply").GetBoolean())
                {
                    try
                    {
                        _player!.Time = seekTo;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Resume seek failed: " + ex.Message);
                    }
                }

                _positionMs = seekTo;
                _seekUiHoldUntil = now + SeekUiHoldMs;
            }
            else
            {
                _positionMs = 0;
            }
        }

        // Разрешаем один раз перепроверить авто-выбор дорожек после реального старта.
        _lastAutoAudioId = int.MinValue;
        _lastAutoSubtitleId = int.MinValue;
        ScheduleTrackRefresh();

        if (_wantPaused)
        {
            try
            {
                _player?.SetPause(true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Deferred pause failed: " + ex.Message);
            }
        }

        ApplyVolumeToPlayer();
        UpdateTimelineUi();
        RefreshUiState();
        ShowChrome();
    }

    private void HandlePaused()
    {
        if (_closing || _restarting)
            return;

        _isOpening = false;
        _isPlaying = false;
        _isPaused = true;
        _isBuffering = false;
        _wantPaused = true;
        if (SafeVoutCount() > 0)
            _hasVideoOutput = true;

        if (_pendingApplySeekMs.HasValue)
            ApplyPendingSeekNow();

        var currentTime = SafeGetTime();
        if (currentTime >= 0 && Environment.TickCount64 >= _seekUiHoldUntil)
        {
            _positionMs = _durationMs > 0 ? Math.Min(currentTime, _durationMs) : currentTime;
            _seekUiHoldUntil = 0;
        }

        UpdateTimelineUi();
        RefreshUiState();
        ShowChrome();
        SaveProgress(force: true);
    }

    private void HandleStopped()
    {
        if (_closing || _restarting)
            return;
        if (_hasError || _hasEnded || _isOpening)
            return;
        if (SafeIsPlaying())
            return;

        _isPlaying = false;
        _isPaused = false;
        _isBuffering = false;
        _wantPaused = true;
        RefreshUiState();
        ShowChrome();
    }

    private void HandleEndReached()
    {
        if (_closing || _restarting)
            return;

        var length = _durationMs > 0 ? _durationMs : SafeGetLength();

        // Повреждённый или неподдерживаемый файл LibVLC иногда завершает
        // мгновенно через EndReached с нулевой длительностью — это ошибка,
        // а не конец просмотра.
        var observedTime = Interlocked.Read(ref _latestPlayerTimeMs);
        if (_rewind?.ReadFailed == true && (length <= 0 || Math.Max(_positionMs, observedTime) < length - 2000)
            && RetryWithoutCache()) return;
        if (length <= 0 && observedTime <= 0)
        {
            SaveProgress(force: true);
            ShowError(ErrorTitleForKind(_sourceKind), ErrorTextForKind(_sourceKind));
            return;
        }

        if (length > 0)
        {
            _durationMs = length;
            _positionMs = length;
        }

        _isOpening = false;
        _isPlaying = false;
        _isPaused = false;
        _isBuffering = false;
        _wantPaused = false;
        _hasEnded = true;
        _hasError = false;
        _isScrubbing = false;

        CloseMenusProgrammatically(returnFocus: false);
        ClearPendingSeekApply();
        ResetSeekAccumulation();
        UpdateTimelineUi();
        RefreshUiState();
        ShowChrome();
        SaveProgress(force: true);
    }

    private void HandleBuffering(float cache)
    {
        if (_closing || _restarting || _hasError || _hasEnded || _isPaused)
            return;

        // LibVLC может прислать Buffering(100) уже после Playing; не оставляем
        // индикатор «Буферизация…» поверх идущего видео.
        if (cache >= 100f)
        {
            if (_isBuffering)
            {
                _isBuffering = false;
                RefreshUiState();
                ShowChrome();
            }

            return;
        }

        _isBuffering = true;
        _bufferPercent = cache;
        RefreshUiState();
        ShowChrome();
    }

    private void ShowError(string title, string text)
    {
        ErrorCloseButton.Content = Window.GetWindow(this) is IPlaybackShell ? "Другие источники" : "Закрыть";
        if (_closing)
            return;

        CloseMenusProgrammatically(returnFocus: false);
        ClearPendingSeekApply();
        ResetSeekAccumulation();
        _isScrubbing = false;

        _isOpening = false;
        _isPlaying = false;
        _isPaused = false;
        _isBuffering = false;
        _wantPaused = false;
        _hasEnded = false;
        _hasError = true;

        ErrorTitleText.Text = title;
        ErrorText.Text = text;
        EndedPanel.Visibility = Visibility.Collapsed;

        UpdateTimelineUi();
        RefreshUiState();
        ShowChrome();
        RestartAutoHideTimer();
    }

    private void RefreshUiState()
    {
        if (!_uiReady || _closing)
            return;

        var showError = _hasError;
        var showEnded = _hasEnded && !_hasError;

        ErrorPanel.Visibility = showError ? Visibility.Visible : Visibility.Collapsed;
        EndedPanel.Visibility = showEnded ? Visibility.Visible : Visibility.Collapsed;
        PausedBadge.Visibility = _isPaused && !showError && !showEnded ? Visibility.Visible : Visibility.Collapsed;

        var showLoading = !showError && !showEnded && !_isPaused && (_isOpening || _isBuffering);
        LoadingPanel.Visibility = showLoading ? Visibility.Visible : Visibility.Collapsed;
        if (showLoading)
        {
            if (_source.TorrentInfo is { } progress)
                LoadingText.Text = progress(_durationMs).Status;
            else if (_isBuffering)
            {
                var percent = (int)Math.Round(Math.Clamp(_bufferPercent, 0f, 100f));
                LoadingText.Text = percent > 0 && percent < 100
                    ? string.Format(CultureInfo.InvariantCulture, "Буферизация… {0}%", percent)
                    : "Буферизация…";
            }
            else
            {
                LoadingText.Text = "Загрузка…";
            }
        }

        var pauseIcon = !showError && !showEnded && !_wantPaused &&
                        (_isOpening || _isPlaying || _isPaused || _isBuffering);
        PlayIcon.Visibility = pauseIcon ? Visibility.Collapsed : Visibility.Visible;
        PauseIcon.Visibility = pauseIcon ? Visibility.Visible : Visibility.Collapsed;

        if (showError)
        {
            PlayPauseButton.ToolTip = "Повторить";
            AutomationProperties.SetName(PlayPauseButton, "Повторить");
        }
        else if (showEnded)
        {
            PlayPauseButton.ToolTip = "Смотреть снова";
            AutomationProperties.SetName(PlayPauseButton, "Смотреть снова");
        }
        else if (pauseIcon)
        {
            PlayPauseButton.ToolTip = "Пауза (Пробел)";
            AutomationProperties.SetName(PlayPauseButton, "Пауза");
        }
        else if (_wantPaused)
        {
            PlayPauseButton.ToolTip = "Продолжить (Пробел)";
            AutomationProperties.SetName(PlayPauseButton, "Продолжить");
        }
        else
        {
            PlayPauseButton.ToolTip = "Воспроизвести (Пробел)";
            AutomationProperties.SetName(PlayPauseButton, "Воспроизвести");
        }

        UpdateBackdropUi();
        UpdateResponsiveLayout();
    }

    private void UpdateBackdropUi()
    {
        if (!_uiReady || _closing)
            return;

        // Пока LibVLC не вывел кадр (загрузка, ошибка, конец, аудио без видео),
        // пустой дочерний HWND видео светится белым — закрываем его графитом.
        var activeVideo = _hasVideoOutput &&
                          !_isOpening &&
                          !_hasError &&
                          !_hasEnded &&
                          (_isPlaying || _isPaused || _isBuffering);
        Backdrop.Visibility = activeVideo ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------------------------------------------------------------
    // Время, шкала, буфер, прогресс
    // ---------------------------------------------------------------------

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        if (_closing || _disposed)
            return;

        if (_player != null)
        {
            if (!_hasVideoOutput && (_isPlaying || _isPaused) && SafeVoutCount() > 0)
            {
                _hasVideoOutput = true;
                UpdateBackdropUi();
            }

            var latestLength = Interlocked.Read(ref _latestPlayerLengthMs);
            if (latestLength > 0 && latestLength != _durationMs && !_hasError)
                SetDuration(latestLength);

            if (_durationMs <= 0 && !_hasError && !_hasEnded)
            {
                var playerLength = SafeGetLength();
                if (playerLength > 0)
                    SetDuration(playerLength);
            }

            var latestTime = Interlocked.Read(ref _latestPlayerTimeMs);
            if (latestTime >= 0 && latestTime != _lastObservedPlayerTimeMs)
            {
                // Время пошло — значит буферизация завершилась, даже если VLC
                // не прислал повторный Playing или Buffering(100).
                if (_isBuffering && _isPlaying && !_isPaused)
                {
                    _isBuffering = false;
                    RefreshUiState();
                    ShowChrome();
                }

                _lastObservedPlayerTimeMs = latestTime;
            }

            var now = Environment.TickCount64;
            if ((_isPlaying || _isPaused) && !_isScrubbing && latestTime >= 0 && now >= _seekUiHoldUntil)
            {
                var clamped = _durationMs > 0 ? Math.Min(latestTime, _durationMs) : latestTime;
                if (clamped != _positionMs)
                    _positionMs = clamped;
            }
        }

        if (!_isScrubbing)
            UpdateTimelineUi();
        UpdateBufferUi();

        if (_durationMs > 0 && _positionMs > 0)
        {
            var now = Environment.TickCount64;
            if (_lastProgressSaveAt == 0 || now - _lastProgressSaveAt >= ProgressIntervalMs)
                SaveProgress(force: false);
        }
    }

    private void SetDuration(long length)
    {
        if (length <= 0 || _closing)
            return;

        _durationMs = length;
        if (_bufferEndMs > length)
            _bufferEndMs = length;
        if (_hasEnded)
            _positionMs = length;
        UpdateTimelineUi();
    }

    private void UpdateTimelineUi()
    {
        if (!_uiReady || _closing)
            return;

        var hours = _durationMs >= 3_600_000 || (_durationMs <= 0 && _positionMs >= 3_600_000);

        if (_durationMs > 0)
        {
            if (Math.Abs(TimelineSlider.Maximum - _durationMs) > 0.5)
                TimelineSlider.Maximum = _durationMs;
            if (!TimelineSlider.IsEnabled)
                TimelineSlider.IsEnabled = true;
        }
        else
        {
            if (Math.Abs(TimelineSlider.Maximum - 1) > 0.5)
                TimelineSlider.Maximum = 1;
            if (TimelineSlider.IsEnabled)
                TimelineSlider.IsEnabled = false;
        }

        if (!_isScrubbing)
        {
            var value = _durationMs > 0 ? Math.Clamp(_positionMs, 0L, _durationMs) : 0;
            if (Math.Abs(TimelineSlider.Value - value) > 0.5)
                TimelineSlider.Value = value;
        }

        CurrentTimeText.Text = _positionMs > 0 ? PlayerMedia.FormatClock(_positionMs, hours) : "00:00";
        DurationText.Text = _durationMs > 0 ? PlayerMedia.FormatClock(_durationMs, hours) : "--:--";
    }

    private void UpdateBufferUi()
    {
        if (!_uiReady || _closing)
            return;

        double fraction = 0;
        if (_durationMs > 0)
        {
            if (_hasEnded)
            {
                fraction = 1.0;
            }
            else if (_isScrubbing || _hasError)
            {
                fraction = Math.Clamp(_bufferEndMs / (double)_durationMs, 0, 1);
            }
            else if (_isOpening || _isBuffering || _isPlaying || _isPaused)
            {
                var position = Math.Clamp(_positionMs, 0L, _durationMs);
                _bufferEndMs = _source.TorrentInfo is { } info
                    ? Math.Max(position, (long)(info(_durationMs).Fraction * _durationMs))
                    : _rewind?.BufferedThrough(position, _durationMs) ?? position;
                if (LoadingPanel.Visibility == Visibility.Visible && _source.TorrentInfo is { } torrent)
                    LoadingText.Text = torrent(_durationMs).Status;
                fraction = Math.Clamp(_bufferEndMs / (double)_durationMs, 0, 1);
            }
        }

        var width = Math.Max(0, (TimelineSlider.ActualWidth - TimelineThumbWidth) * fraction);
        if (Math.Abs(BufferFill.Width - width) > 0.25)
            BufferFill.Width = width;
    }

    private void SaveProgress(bool force)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => SaveProgress(force)));
            return;
        }

        if (_progressCallback == null)
            return;

        var duration = _durationMs;
        if (duration <= 0 && _player != null && !_disposed)
        {
            try
            {
                var length = _player.Length;
                if (length > 0)
                    duration = length;
            }
            catch
            {
                // ignore
            }
        }

        if (duration <= 0)
            return;

        var now = Environment.TickCount64;
        var plan = PlaybackCore.Call(new
        {
            op = "transport.progress", duration, force, ended = _hasEnded,
            position = _isScrubbing ? (long)Math.Round(TimelineSlider.Value) : _positionMs,
            elapsed = _lastProgressSaveAt > 0 ? now - _lastProgressSaveAt : ProgressIntervalMs,
            saved = _lastSavedPositionMs, savedDuration = _lastSavedDurationMs,
        });
        if (!plan.GetProperty("due").GetBoolean())
            return;
        _lastProgressSaveAt = now;
        if (!plan.GetProperty("save").GetBoolean())
            return;
        var position = plan.GetProperty("position").GetInt64();
        _lastSavedPositionMs = position;
        _lastSavedDurationMs = duration;

        try
        {
            _progressCallback(position, duration);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Progress callback failed: " + ex);
            Trace.TraceError("Progress callback failed: " + ex);
        }
    }

    private void SyncPositionForSave()
    {
        if (_isScrubbing)
        {
            _positionMs = (long)Math.Round(TimelineSlider.Value);
            return;
        }

        if (_hasEnded)
        {
            if (_durationMs > 0)
                _positionMs = _durationMs;
            return;
        }

        var latestLength = Interlocked.Read(ref _latestPlayerLengthMs);
        if (latestLength > 0)
            _durationMs = latestLength;

        var latestTime = Interlocked.Read(ref _latestPlayerTimeMs);
        if (latestTime >= 0)
        {
            var now = Environment.TickCount64;
            if (_pendingApplySeekMs.HasValue || _pendingSeekMs.HasValue)
                return;
            var plan = PlaybackCore.Call(new
            {
                op = "transport.progress", position = latestTime, duration = _durationMs,
                pending = _positionMs, sinceSeek = now - _seekUiHoldUntil + SeekUiHoldMs,
            });
            if (!plan.GetProperty("hold").GetBoolean())
                _positionMs = plan.GetProperty("position").GetInt64();
        }
    }

    // ---------------------------------------------------------------------
    // Управление воспроизведением
    // ---------------------------------------------------------------------

    private void TogglePlayback()
    {
        if (_closing)
            return;

        var action = PlaybackCore.Call(new
        {
            op = "transport.toggle", failed = _hasError, ended = _hasEnded,
            paused = _isPaused, playing = _isPlaying, pausePending = _wantPaused,
            opening = _isOpening || _isBuffering,
        }).GetProperty("action").GetString();
        if (action == "retry")
        {
            _ = RetryPlaybackAsync();
            return;
        }
        if (action == "replay")
        {
            _ = RestartPlaybackAsync(0);
            return;
        }
        var player = _player;
        if (player == null)
            return;
        if (action == "restart")
        {
            _ = RestartPlaybackAsync(_positionMs);
            return;
        }
        if (action == "defer")
        {
            _wantPaused = !_wantPaused;
        }
        else
        {
            ApplyPendingSeekNow();
            _wantPaused = action == "pause";
            try { player.SetPause(_wantPaused); }
            catch (Exception ex) { Debug.WriteLine("Pause toggle failed: " + ex.Message); }
        }
        ShowChrome();
        RefreshUiState();
    }

    private void ApplySeek(long targetMs, bool defer = false)
    {
        if (_closing || _hasError || _hasEnded)
            return;

        var plan = PlaybackCore.Call(new { op = "transport.seek", position = targetMs, duration = _durationMs });
        ApplySeekTarget(plan.GetProperty("target").GetInt64(), defer);
    }

    private void ApplySeekTarget(long targetMs, bool defer)
    {
        _pendingResumeMs = 0;
        _positionMs = targetMs;
        _seekUiHoldUntil = Environment.TickCount64 + SeekUiHoldMs + (defer ? SeekApplyDelayMs : 0);
        _bufferEndMs = 0;

        var player = _player;
        if (player == null)
        {
            ClearPendingSeekApply();
            UpdateTimelineUi();
            return;
        }

        if (_isPlaying || _isPaused)
        {
            _pendingSeekMs = null;
            if (defer)
            {
                _pendingApplySeekMs = targetMs;
                _seekApplyTimer.Stop();
                _seekApplyTimer.Start();
            }
            else
            {
                ClearPendingSeekApply();
                SeekPlayerNow(targetMs);
            }
        }
        else
        {
            ClearPendingSeekApply();
            // Поток ещё открывается: применим позицию в HandlePlaying.
            _pendingSeekMs = targetMs;
        }

        UpdateTimelineUi();
        UpdateBufferUi();
    }

    private void SeekPlayerNow(long targetMs)
    {
        var player = _player;
        if (player == null || _closing || _hasError || _hasEnded || _nativeReleased)
            return;

        try
        {
            player.Time = targetMs;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Seek failed: " + ex.Message);
        }
    }

    private void ApplyPendingSeekNow()
    {
        _seekApplyTimer.Stop();
        if (_pendingApplySeekMs is not long target)
            return;

        _pendingApplySeekMs = null;
        if (_closing || _hasError || _hasEnded)
            return;

        if (_isPlaying || _isPaused)
        {
            SeekPlayerNow(target);
            _seekUiHoldUntil = Environment.TickCount64 + SeekUiHoldMs;
        }
        else
        {
            _pendingSeekMs = target;
        }
    }

    private void ClearPendingSeekApply()
    {
        _seekApplyTimer?.Stop();
        _pendingApplySeekMs = null;
    }

    private void SeekApplyTimer_Tick(object? sender, EventArgs e)
    {
        ApplyPendingSeekNow();
    }

    private void SeekBy(long deltaMs)
    {
        if (_closing || _hasError || _hasEnded)
            return;

        var now = Environment.TickCount64;
        var plan = PlaybackCore.Call(new
        {
            op = "transport.seek", position = _isScrubbing ? (long)Math.Round(TimelineSlider.Value) : _positionMs,
            duration = _durationMs, delta = deltaMs, previous = _seekTargetMs, accumulated = _seekAccumMs,
            elapsed = _seekTargetValid && _lastSeekTick > 0 ? now - _lastSeekTick : -1,
        });
        var target = plan.GetProperty("target").GetInt64();
        _seekAccumMs = plan.GetProperty("accumulated").GetInt64();
        _seekTargetMs = target;
        _seekTargetValid = true;
        _lastSeekTick = now;

        SeekStepText.Text = PlayerMedia.FormatSeekDelta(_seekAccumMs);
        SeekStepText.Visibility = Visibility.Visible;
        _seekIndicatorTimer.Stop();
        _seekIndicatorTimer.Start();

        ApplySeekTarget(target, defer: true);
    }

    private void ResetSeekAccumulation()
    {
        _seekIndicatorTimer.Stop();
        _seekAccumMs = 0;
        _seekTargetMs = 0;
        _lastSeekTick = 0;
        _seekTargetValid = false;
        if (_uiReady)
            SeekStepText.Visibility = Visibility.Collapsed;
    }

    // ---------------------------------------------------------------------
    // Шкала и громкость
    // ---------------------------------------------------------------------

    private void BeginTimelineScrub()
    {
        if (_closing || _hasError || _hasEnded || _durationMs <= 0 || _isScrubbing)
            return;

        _isScrubbing = true;
        ClearPendingSeekApply();
        ResetSeekAccumulation();
        RestartAutoHideTimer();
    }

    private static bool IsVisualDescendantOf(object? source, DependencyObject ancestor)
    {
        var current = source as DependencyObject;
        while (current != null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;

            if (current is Visual)
                current = VisualTreeHelper.GetParent(current);
            else if (current is FrameworkContentElement content)
                current = content.Parent;
            else
                current = LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || !_isScrubbing || _closing)
            return;

        var preview = (long)Math.Round(e.NewValue);
        var hours = _durationMs >= 3_600_000;
        CurrentTimeText.Text = PlayerMedia.FormatClock(preview, hours);
    }

    private void FinishScrubbing()
    {
        if (!_isScrubbing)
            return;

        _isScrubbing = false;
        var target = (long)Math.Round(TimelineSlider.Value);
        ResetSeekAccumulation();
        ApplySeek(target);
        SaveProgress(force: false);
        RestartAutoHideTimer();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_uiReady || _updatingVolume || _closing)
            return;

        _volume = (int)Math.Round(Math.Clamp(e.NewValue, 0, 100));
        if (_volume > 0)
            _volumeBeforeMute = _volume;
        _muted = false;
        ApplyVolumeToPlayer();
        UpdateVolumeUi();
        ShowChrome();
    }

    private void AdjustVolume(int delta)
    {
        if (_closing)
            return;

        var target = Math.Clamp(_volume + delta, 0, 100);
        _volume = target;
        if (_volume > 0)
            _volumeBeforeMute = _volume;
        _muted = false;
        _updatingVolume = true;
        VolumeSlider.Value = _volume;
        _updatingVolume = false;
        ApplyVolumeToPlayer();
        UpdateVolumeUi();
        ShowChrome();
    }

    private void ToggleMute()
    {
        if (_closing)
            return;

        if (_muted || _volume == 0)
        {
            _muted = false;
            if (_volume == 0)
            {
                _volume = _volumeBeforeMute > 0 ? _volumeBeforeMute : 50;
                _updatingVolume = true;
                VolumeSlider.Value = _volume;
                _updatingVolume = false;
            }
        }
        else
        {
            _volumeBeforeMute = _volume;
            _muted = true;
        }

        ApplyVolumeToPlayer();
        UpdateVolumeUi();
        ShowChrome();
    }

    private void ApplyVolumeToPlayer()
    {
        var player = _player;
        if (player == null || _closing || _nativeReleased)
            return;

        try
        {
            player.Volume = PlayerMedia.VlcVolume(_volume);
            player.Mute = _muted;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Apply volume failed: " + ex.Message);
        }
    }

    private void UpdateVolumeUi()
    {
        if (!_uiReady)
            return;

        var silent = _muted || _volume <= 0;
        VolumeText.Text = silent ? "0%" : string.Format(CultureInfo.InvariantCulture, "{0}%", _volume);
        VolumeMuteCross.Visibility = silent ? Visibility.Visible : Visibility.Collapsed;
        VolumeWave1.Visibility = silent ? Visibility.Collapsed : Visibility.Visible;
        VolumeWave2.Visibility = !silent && _volume >= 50 ? Visibility.Visible : Visibility.Collapsed;
        MuteButton.ToolTip = silent ? "Включить звук (M)" : "Выключить звук (M)";
        AutomationProperties.SetName(MuteButton, silent ? "Включить звук" : "Выключить звук");
    }

    // ---------------------------------------------------------------------
    // Дорожки звука и субтитров
    // ---------------------------------------------------------------------

    private void ScheduleTrackRefresh()
    {
        if (_closing || _disposed || _restarting || _player == null)
            return;

        _trackRefreshTimer.Stop();
        _trackRefreshTimer.Start();
    }

    private void TrackRefreshTimer_Tick(object? sender, EventArgs e)
    {
        _trackRefreshTimer.Stop();
        if (!_closing && !_restarting)
        {
            // После смены источника аудиовыход может появиться позже события Playing.
            ApplyVolumeToPlayer();
            RefreshTracksAndPreferences();
        }
    }

    private void RefreshTracksAndPreferences()
    {
        var player = _player;
        if (player == null || _closing || _disposed || _restarting)
            return;

        TrackDescription[] audioDescriptions;
        TrackDescription[] subtitleDescriptions;
        MediaTrack[] mediaTracks;

        try
        {
            audioDescriptions = player.AudioTrackDescription ?? Array.Empty<TrackDescription>();
            subtitleDescriptions = player.SpuDescription ?? Array.Empty<TrackDescription>();
            mediaTracks = ReadMediaTracks(player);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Read tracks failed: " + ex.Message);
            return;
        }

        var audio = PlayerTrackPreference.BuildAudioOptions(audioDescriptions, mediaTracks, _source.Studio, _source.Track);
        var subtitles = PlayerTrackPreference.BuildSubtitleOptions(subtitleDescriptions, mediaTracks, _source.Studio);

        if (!OptionsEqual(_audioOptions, audio))
        {
            _audioOptions = audio;
            _lastAutoAudioId = int.MinValue;
        }

        if (!OptionsEqual(_subtitleOptions, subtitles))
        {
            _subtitleOptions = subtitles;
            _lastAutoSubtitleId = int.MinValue;
        }

        var currentAudio = -1;
        var currentSubtitle = -1;
        try
        {
            currentAudio = player.AudioTrack;
            currentSubtitle = player.Spu;

            if (!_audioChosenByUser)
            {
                var wanted = PlayerTrackPreference.Preferred(_audioOptions);
                if (wanted != null)
                {
                    if (currentAudio == wanted.Id)
                    {
                        _lastAutoAudioId = int.MinValue;
                    }
                    else if (_lastAutoAudioId != wanted.Id)
                    {
                        _lastAutoAudioId = wanted.Id;
                        try
                        {
                            if (player.SetAudioTrack(wanted.Id))
                                currentAudio = wanted.Id;
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine("Auto audio select failed: " + ex.Message);
                        }
                    }
                    else
                    {
                        // Уже запрашивали эту дорожку; не повторяем SetAudioTrack,
                        // чтобы не зациклиться на событии ESSelected до старта потока.
                        currentAudio = wanted.Id;
                    }
                }
            }

            if (!_subtitleChosenByUser)
            {
                // Русские субтитры — если есть. Если русской дорожки нет,
                // выключаем субтитры, даже если VLC выбрал английские по умолчанию.
                var wanted = PlayerTrackPreference.Preferred(_subtitleOptions);
                var targetSubtitle = wanted?.Id ?? -1;
                if (currentSubtitle == targetSubtitle)
                {
                    _lastAutoSubtitleId = int.MinValue;
                }
                else if (_lastAutoSubtitleId != targetSubtitle)
                {
                    _lastAutoSubtitleId = targetSubtitle;
                    try
                    {
                        if (player.SetSpu(targetSubtitle))
                            currentSubtitle = targetSubtitle;
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine("Auto subtitle select failed: " + ex.Message);
                    }
                }
                else
                {
                    currentSubtitle = targetSubtitle;
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Apply track preference failed: " + ex.Message);
        }

        UpdateTrackUi(currentAudio, currentSubtitle);
    }

    private static MediaTrack[] ReadMediaTracks(VlcMediaPlayer player)
    {
        Media? media = null;
        try
        {
            media = player.Media;
            if (media == null)
                return Array.Empty<MediaTrack>();
            return media.Tracks ?? Array.Empty<MediaTrack>();
        }
        catch
        {
            return Array.Empty<MediaTrack>();
        }
        finally
        {
            try
            {
                media?.Dispose();
            }
            catch
            {
                // ignore
            }
        }
    }

    private static bool OptionsEqual(IReadOnlyList<PlayerTrackOption> left, IReadOnlyList<PlayerTrackOption> right)
    {
        if (left.Count != right.Count)
            return false;

        for (var i = 0; i < left.Count; i++)
        {
            if (left[i] != right[i])
                return false;
        }

        return true;
    }

    private void ResetTrackUiForNewMedia()
    {
        _currentAudioTrackId = -1;
        _currentSubtitleTrackId = -1;
        AudioButtonText.Text = "—";
        AudioButton.IsEnabled = false;
        AudioButton.ToolTip = "Дорожка звука";

        SubtitlesButtonText.Text = "Выключены";
        SubtitlesButton.IsEnabled = false;
        SubtitlesButton.ToolTip = "Субтитры";

        AudioTrackList.Children.Clear();
        SubtitleTrackList.Children.Clear();
    }

    private void UpdateTrackUi(int audioId, int subtitleId)
    {
        if (!_uiReady || _closing)
            return;

        _currentAudioTrackId = audioId;
        _currentSubtitleTrackId = subtitleId;

        var selectedAudio = _audioOptions.FirstOrDefault(o => o.Id == audioId);
        if (_audioOptions.Count == 0)
        {
            AudioButtonText.Text = "—";
            AudioButton.IsEnabled = false;
            AudioButton.ToolTip = "Дорожки звука не найдены";
        }
        else
        {
            AudioButton.IsEnabled = true;
            var text = selectedAudio?.Label ?? "По умолчанию";
            AudioButtonText.Text = text;
            AudioButton.ToolTip = selectedAudio != null ? "Дорожка звука: " + selectedAudio.Label : "Дорожка звука";
            AutomationProperties.SetName(AudioButton, "Дорожка звука: " + text);
        }

        var selectedSubtitle = _subtitleOptions.FirstOrDefault(o => o.Id == subtitleId);
        if (_subtitleOptions.Count == 0)
        {
            SubtitlesButtonText.Text = "Выключены";
            SubtitlesButton.IsEnabled = false;
            SubtitlesButton.ToolTip = "Субтитры не найдены";
        }
        else
        {
            SubtitlesButton.IsEnabled = true;
            var text = subtitleId >= 0 && selectedSubtitle != null ? selectedSubtitle.Label : "Выключены";
            SubtitlesButtonText.Text = text;
            SubtitlesButton.ToolTip = subtitleId >= 0 && selectedSubtitle != null
                ? "Субтитры: " + selectedSubtitle.Label
                : "Субтитры";
            AutomationProperties.SetName(SubtitlesButton, "Субтитры: " + text);
        }
    }

    private void AudioButton_Click(object sender, RoutedEventArgs e) => OpenOrToggleMenu(subtitle: false);

    private void SubtitlesButton_Click(object sender, RoutedEventArgs e) => OpenOrToggleMenu(subtitle: true);

    private bool AnyMenuOpen => SourcesPopup.IsOpen || AudioMenuPopup.IsOpen || SubtitlesMenuPopup.IsOpen;

    private static bool SameSource(StreamOption current, StreamOption option) =>
        option.Source == null ? option.Url == current.Url :
        option.Source == current.Source && option.Height == current.Height && option.Studio == current.Studio;

    internal static IReadOnlyList<StreamOption> SourceChoices(StreamOption current, IReadOnlyList<StreamOption> options)
    {
        if (current.Source == null) return options.Any(row => SameSource(current, row)) ? options : [];
        // A later RUTUBE answer may supersede a Mosfilm duplicate in the catalog while it is playing.
        var choices = options.Where(row => row.Source?.Request == current.Source.Request).ToList();
        if (choices.Count > 0 && !choices.Any(row => SameSource(current, row))) choices.Insert(0, current);
        return choices;
    }

    private void SourcesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _hostWindow is not IPlaybackShell shell || _sourceChange != null)
            return;
        if (SourcesPopup.IsOpen || Environment.TickCount64 - _sourcesClosedTick < MenuReopenGuardMs)
        {
            SourcesPopup.IsOpen = false;
            return;
        }

        CloseMenusProgrammatically(returnFocus: false);
        ShowChrome();
        SourceList.Children.Clear();
        SourceStatus.Visibility = Visibility.Collapsed;
        Button? current = null;
        foreach (var option in SourceChoices(_source, shell.Sources))
        {
            var selected = SameSource(_source, option);
            var label = FormatSource(option);
            var item = new Button
            {
                Style = (Style)FindResource("TrackMenuItemStyle"),
                Content = new TextBlock { Text = (selected ? "✓  " : "") + label, TextWrapping = TextWrapping.Wrap },
                Tag = option,
            };
            AutomationProperties.SetName(item, selected ? "Сейчас играет " + label : label);
            if (selected) current = item;
            item.Click += SourceItem_Click;
            SourceList.Children.Add(item);
        }

        SourcesScroll.MaxHeight = Math.Clamp(OverlayRoot.ActualHeight - 220, 100, 420);
        SourcesPopup.PlacementTarget = SourcesButton;
        SourcesPopup.HorizontalOffset = SourcesButton.ActualWidth - SourcesPanel.Width - SourcesPanel.Margin.Left;
        SourcesPopup.IsOpen = true;
        _autoHideTimer.Stop();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closing || !SourcesPopup.IsOpen) return;
            current?.Focus();
            current?.BringIntoView();
        }));
    }

    private async void SourceItem_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _restarting || _sourceChange != null || _hostWindow is not IPlaybackShell shell
            || sender is not Button { Tag: StreamOption option }) return;
        if (SameSource(_source, option))
        {
            SourcesPopup.IsOpen = false;
            SourcesButton.Focus();
            return;
        }

        // Пока новая ссылка проверяется, старое видео продолжает играть.
        using var change = CancellationTokenSource.CreateLinkedTokenSource(_opening.Token);
        _sourceChange = change;
        SourceStatus.Text = "Подключаем источник…";
        SourceStatus.Visibility = Visibility.Visible;
        RewindSession? next = null;
        try
        {
            var ready = await shell.RefreshSourceAsync(option, change.Token);
            var info = PlayerMedia.Resolve(ready.Url);
            if (!info.IsValid) throw new InvalidOperationException(info.ErrorMessage);
            if (PlayerMedia.CanRewind(info, ready))
                next = await RewindSession.TryOpenAsync(info, change.Token);
            if (_closing || change.IsCancellationRequested || _restarting || _player == null) return;

            SyncPositionForSave();
            SaveProgress(force: true);
            var resume = RecoveryPosition();
            var previous = _rewind;
            _rewind = next;
            next = null;
            _source = WatchSource.From(_source).RestoreAudio(ready);
            MetaText.Text = FormatSource(ready);
            _sourceChange = null;
            SourcesPopup.IsOpen = false;
            SourcesButton.Focus();
            if (previous != null) _ = previous.DisposeAsync();
            await RestartPlaybackAsync(resume, _wantPaused || _isPaused);
        }
        catch (OperationCanceledException) when (change.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Debug.WriteLine("Source switch failed: " + ex.Message);
            SourceStatus.Text = ex is CinemaPlayback.PageUnavailableException ? ex.Message : "Не удалось открыть источник. Выберите другой вариант.";
        }
        finally
        {
            if (next != null) _ = next.DisposeAsync();
            if (ReferenceEquals(_sourceChange, change)) _sourceChange = null;
        }
    }

    private void SourcesPopup_Closed(object? sender, EventArgs e)
    {
        _sourceChange?.Cancel();
        _sourcesClosedTick = Environment.TickCount64;
        if (!_closing) RestartAutoHideTimer();
    }

    private void ApplyTrackMenuLayout(Border panel, TextBlock title, ScrollViewer scroll, StackPanel list)
    {
        var compact = OverlayRoot.ActualHeight > 0 && (OverlayRoot.ActualHeight < 330 || OverlayRoot.ActualWidth < 500);
        if (compact)
        {
            panel.Padding = new Thickness(6);
            panel.Margin = new Thickness(8);
            panel.MinWidth = 280;
            panel.MaxWidth = 340;
            title.FontSize = 16;
            title.Margin = new Thickness(6, 3, 6, 5);
            scroll.MaxHeight = 196;
            foreach (var item in list.Children.OfType<Button>())
            {
                item.MinHeight = 34;
                item.Padding = new Thickness(8, 6, 8, 6);
                item.FontSize = 13.5;
                item.Margin = new Thickness(0, 0, 0, 2);
            }
        }
        else
        {
            panel.Padding = new Thickness(8);
            panel.Margin = new Thickness(12);
            panel.MinWidth = 292;
            panel.MaxWidth = 388;
            title.FontSize = 18;
            title.Margin = new Thickness(8, 5, 8, 8);
            scroll.MaxHeight = 286;
            foreach (var item in list.Children.OfType<Button>())
            {
                item.MinHeight = 38;
                item.Padding = new Thickness(9, 9, 9, 9);
                item.FontSize = 14;
                item.Margin = new Thickness(0);
            }
        }
    }

    private void PositionTrackMenu(Popup popup, FrameworkElement target, Border panel)
    {
        if (OverlayRoot.ActualWidth <= 0 || OverlayRoot.ActualHeight <= 0)
        {
            popup.HorizontalOffset = 0;
            popup.VerticalOffset = -10;
            return;
        }

        panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var outerWidth = panel.DesiredSize.Width;
        var outerHeight = panel.DesiredSize.Height;
        var margin = panel.Margin;
        var targetTopLeft = target.TranslatePoint(new Point(0, 0), OverlayRoot);
        var targetWidth = target.ActualWidth > 0 ? target.ActualWidth : target.DesiredSize.Width;
        var rootWidth = OverlayRoot.ActualWidth;
        const double pad = 4;

        var maxWindowLeft = Math.Max(pad, rootWidth - pad - outerWidth);
        var windowLeft = Math.Clamp(targetTopLeft.X + targetWidth - outerWidth, pad, maxWindowLeft);
        popup.HorizontalOffset = windowLeft - targetTopLeft.X;

        const double gap = 6;
        var windowBottom = targetTopLeft.Y - gap + margin.Bottom;
        var windowTop = windowBottom - outerHeight;
        if (windowTop < pad)
        {
            windowTop = pad;
            windowBottom = windowTop + outerHeight;
        }

        popup.VerticalOffset = windowBottom - targetTopLeft.Y;
    }

    private void OpenOrToggleMenu(bool subtitle)
    {
        if (_closing)
            return;

        ShowChrome();
        var popup = subtitle ? SubtitlesMenuPopup : AudioMenuPopup;
        if (popup.IsOpen)
        {
            CloseSingleMenu(subtitle, returnFocus: false);
            return;
        }

        // StaysOpen=False мог закрыть меню нажатием на ту же кнопку до прихода Click.
        var closedAt = subtitle ? _subtitlesMenuClosedTick : _audioMenuClosedTick;
        if (Environment.TickCount64 - closedAt < MenuReopenGuardMs)
            return;

        if (AnyMenuOpen)
            CloseMenusProgrammatically(returnFocus: false);

        RefreshTracksAndPreferences();

        if (subtitle)
            RebuildMenu(SubtitleTrackList, _subtitleOptions, _currentSubtitleTrackId, subtitle: true);
        else
            RebuildMenu(AudioTrackList, _audioOptions, _currentAudioTrackId, subtitle: false);

        _lastOpenedSubtitlesMenu = subtitle;
        var placementTarget = subtitle ? SubtitlesButton : AudioButton;
        var menuPanel = subtitle ? SubtitlesMenuPanel : AudioMenuPanel;
        var menuTitle = subtitle ? SubtitlesMenuTitle : AudioMenuTitle;
        var menuScroll = subtitle ? SubtitlesMenuScroll : AudioMenuScroll;
        var menuList = subtitle ? SubtitleTrackList : AudioTrackList;
        ApplyTrackMenuLayout(menuPanel, menuTitle, menuScroll, menuList);
        popup.PlacementTarget = placementTarget;
        PositionTrackMenu(popup, placementTarget, menuPanel);
        popup.IsOpen = true;
        _autoHideTimer.Stop();

        var list = subtitle ? SubtitleTrackList : AudioTrackList;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closing || !popup.IsOpen)
                return;

            var item = FindSelectedMenuItem(list) ?? list.Children.OfType<Button>().FirstOrDefault();
            if (item != null)
            {
                item.BringIntoView();
                item.Focus();
                Keyboard.Focus(item);
            }
        }));
    }

    private void RebuildMenu(StackPanel list, IReadOnlyList<PlayerTrackOption> options, int selectedId, bool subtitle)
    {
        list.Children.Clear();

        if (subtitle)
        {
            list.Children.Add(CreateMenuItem(new PlayerTrackOption(-1, "Выключены"), selectedId < 0, subtitle: true));
        }

        foreach (var option in options)
            list.Children.Add(CreateMenuItem(option, option.Id == selectedId, subtitle));

        if (list.Children.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "Дорожки не найдены",
                FontSize = 14,
                Margin = new Thickness(10, 8, 10, 10),
                FontFamily = _bodyFont,
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            list.Children.Add(empty);
        }
    }

    private Button CreateMenuItem(PlayerTrackOption option, bool selected, bool subtitle)
    {
        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var check = new TextBlock
        {
            Text = selected ? "✓" : string.Empty,
            Foreground = (Brush)FindResource("AccentBrush"),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var label = new TextBlock
        {
            Text = option.Label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Grid.SetColumn(check, 0);
        Grid.SetColumn(label, 1);
        content.Children.Add(check);
        content.Children.Add(label);

        var button = new Button
        {
            Style = (Style)FindResource("TrackMenuItemStyle"),
            Content = content,
            Tag = option.Id,
            FontFamily = _bodyFont,
            ToolTip = option.Label,
        };
        AutomationProperties.SetName(button, option.Label);

        if (subtitle)
            button.Click += (_, _) => SelectSubtitleTrack(option.Id);
        else
            button.Click += (_, _) => SelectAudioTrack(option.Id);

        return button;
    }

    private static Button? FindSelectedMenuItem(StackPanel list)
    {
        foreach (var button in list.Children.OfType<Button>())
        {
            if (button.Content is Grid grid)
            {
                var check = grid.Children.OfType<TextBlock>().FirstOrDefault();
                if (check != null && check.Text == "✓")
                    return button;
            }
        }

        return null;
    }

    private void SelectAudioTrack(int id)
    {
        if (_closing)
            return;

        var option = _audioOptions.FirstOrDefault(o => o.Id == id);
        if (_player is not { } player || option == null)
            return;
        try
        {
            if (!player.SetAudioTrack(id))
                return;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Select audio track failed: " + ex.Message);
            return;
        }

        _audioChosenByUser = true;
        _source = _source with { Track = new SavedAudio(id, option.Label) };
        LastPlayedSource = _source;
        SaveProgress(force: true);
        _currentAudioTrackId = id;
        UpdateTrackUi(_currentAudioTrackId, _currentSubtitleTrackId);
        CloseMenusProgrammatically(returnFocus: true);
        ScheduleTrackRefresh();
    }

    private void SelectSubtitleTrack(int id)
    {
        if (_closing)
            return;

        _subtitleChosenByUser = true;
        var player = _player;
        if (player != null)
        {
            try
            {
                player.SetSpu(id);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Select subtitle track failed: " + ex.Message);
            }
        }

        _currentSubtitleTrackId = id;
        UpdateTrackUi(_currentAudioTrackId, _currentSubtitleTrackId);
        CloseMenusProgrammatically(returnFocus: true);
        ScheduleTrackRefresh();
    }

    private void CloseMenusProgrammatically(bool returnFocus)
    {
        var hadOpen = AnyMenuOpen;
        _suppressMenuClosed = true;
        try
        {
            SourcesPopup.IsOpen = false;
            AudioMenuPopup.IsOpen = false;
            SubtitlesMenuPopup.IsOpen = false;
        }
        finally
        {
            _suppressMenuClosed = false;
        }

        if (returnFocus && hadOpen)
            ScheduleReturnFocusToMenuOpener();
        else
            RestartAutoHideTimer();
    }

    private void CloseSingleMenu(bool subtitle, bool returnFocus)
    {
        var popup = subtitle ? SubtitlesMenuPopup : AudioMenuPopup;
        _lastOpenedSubtitlesMenu = subtitle;
        _suppressMenuClosed = true;
        try
        {
            popup.IsOpen = false;
        }
        finally
        {
            _suppressMenuClosed = false;
        }

        if (returnFocus)
            ScheduleReturnFocusToMenuOpener();
        else
            RestartAutoHideTimer();
    }

    private void ScheduleReturnFocusToMenuOpener()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_closing || AnyMenuOpen)
                return;

            ButtonBase opener = _lastOpenedSubtitlesMenu ? SubtitlesButton : AudioButton;
            if (opener.IsVisible && opener.IsEnabled)
            {
                opener.Focus();
                Keyboard.Focus(opener);
            }
            else
            {
                FocusOverlayRoot();
            }

            RestartAutoHideTimer();
        }));
    }

    private void AudioMenuPopup_Closed(object? sender, EventArgs e)
    {
        if (_suppressMenuClosed)
            return;

        _audioMenuClosedTick = Environment.TickCount64;
        if (!_closing)
            RestartAutoHideTimer();
    }

    private void SubtitlesMenuPopup_Closed(object? sender, EventArgs e)
    {
        if (_suppressMenuClosed)
            return;

        _subtitlesMenuClosedTick = Environment.TickCount64;
        if (!_closing)
            RestartAutoHideTimer();
    }

    private void TrackMenu_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not StackPanel list)
            return;

        if (e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
            RequestClose();
            return;
        }

        var key = PlaybackHost.NormalizeKey(e);
        if (key is Key.F or Key.F11)
        {
            e.Handled = true;
            CloseMenusProgrammatically(returnFocus: false);
            if (!e.IsRepeat) ToggleFullscreen();
            return;
        }
        if (key == Key.Escape)
        {
            e.Handled = true;
            if (ReferenceEquals(list, SourceList))
            {
                SourcesPopup.IsOpen = false;
                SourcesButton.Focus();
            }
            else
                CloseSingleMenu(ReferenceEquals(list, SubtitleTrackList), returnFocus: true);
            return;
        }

        if (key == Key.Up || key == Key.Down)
        {
            e.Handled = true;
            var items = list.Children.OfType<Button>().Where(b => b.IsEnabled).ToList();
            if (items.Count == 0)
                return;

            var focused = Keyboard.FocusedElement as Button;
            var index = focused != null ? items.IndexOf(focused) : -1;
            if (index < 0)
                index = key == Key.Down ? 0 : items.Count - 1;
            else
                index = (index + (key == Key.Down ? 1 : -1) + items.Count) % items.Count;

            items[index].BringIntoView();
            items[index].Focus();
            Keyboard.Focus(items[index]);
        }
    }

    // ---------------------------------------------------------------------
    // Клавиатура и мышь
    // ---------------------------------------------------------------------

    private void PlayerWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePlayerKey(e))
            e.Handled = true;
    }

    private void OverlayRoot_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (HandlePlayerKey(e))
            e.Handled = true;
    }

    internal bool HandleHostKey(KeyEventArgs e)
    {
        if (_closing)
            return false;

        if (e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
            RequestClose();
            return true;
        }

        var key = PlaybackHost.NormalizeKey(e);
        var focused = Keyboard.FocusedElement;
        if (!_isFullscreen)
        {
            if (PlaybackHost.IsTextInputFocused(focused))
            {
                if (key == Key.Escape)
                    return HandlePlayerKey(e);
                if (key == Key.F11)
                {
                    if (!e.IsRepeat)
                        ToggleFullscreen();
                    return true;
                }

                return false;
            }

            if (IsPageControlFocused(focused))
            {
                if (key == Key.Escape || key == Key.F || key == Key.F11)
                    return HandlePlayerKey(e);
                return false;
            }
        }

        return HandlePlayerKey(e);
    }

    private bool IsPageControlFocused(IInputElement? focused)
    {
        if (focused == null || ReferenceEquals(focused, this) || ReferenceEquals(focused, _hostWindow))
            return false;
        if (focused is not DependencyObject current)
            return false;

        while (current != null)
        {
            if (ReferenceEquals(current, this) || ReferenceEquals(current, _hostWindow))
                return false;
            if (current is Control || current is ContentElement)
                return true;
            current = current is Visual
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private bool HandlePlayerKey(KeyEventArgs e)
    {
        if (_closing)
            return false;

        // Alt+F4 на окне-оверлее закрывает именно плеер, а не только оверлей.
        if (e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
            RequestClose();
            return true;
        }

        var key = PlaybackHost.NormalizeKey(e);
        if (key == Key.Escape)
        {
            if (e.IsRepeat)
                return true;

            if (SourcesPopup.IsOpen)
            {
                SourcesPopup.IsOpen = false;
                SourcesButton.Focus();
            }
            else if (AnyMenuOpen)
                CloseSingleMenu(SubtitlesMenuPopup.IsOpen, returnFocus: true);
            else if (_isFullscreen)
                ToggleFullscreen();
            else
                RequestClose();
            return true;
        }

        if (key == Key.F || key == Key.F11)
        {
            if (!e.IsRepeat)
                ToggleFullscreen();
            return true;
        }

        // Space на кнопке в фокусе (например, «Закрыть» в диалоге) должен нажать кнопку.
        if (key == Key.Space && Keyboard.FocusedElement is ButtonBase)
            return false;

        if (e.IsRepeat)
        {
            switch (key)
            {
                case Key.Left:
                    ShowChrome();
                    SeekBy(-SeekStepMs);
                    return true;
                case Key.Right:
                    ShowChrome();
                    SeekBy(SeekStepMs);
                    return true;
                case Key.Up:
                    AdjustVolume(5);
                    return true;
                case Key.Down:
                    AdjustVolume(-5);
                    return true;
                case Key.Space:
                    return true;
                default:
                    return false;
            }
        }

        switch (key)
        {
            case Key.Space:
                ShowChrome();
                TogglePlayback();
                return true;
            case Key.Left:
                ShowChrome();
                SeekBy(-SeekStepMs);
                return true;
            case Key.Right:
                ShowChrome();
                SeekBy(SeekStepMs);
                return true;
            case Key.Up:
                AdjustVolume(5);
                return true;
            case Key.Down:
                AdjustVolume(-5);
                return true;
            case Key.M:
                ToggleMute();
                return true;
            case Key.Home:
                if (!_hasError && !_hasEnded && _durationMs > 0)
                {
                    ShowChrome();
                    ResetSeekAccumulation();
                    ApplySeek(0, defer: true);
                }

                return true;
            case Key.End:
                if (!_hasError && !_hasEnded && _durationMs > 0)
                {
                    ShowChrome();
                    ResetSeekAccumulation();
                    ApplySeek(_durationMs, defer: true);
                }

                return true;
            default:
                return false;
        }
    }

    private void OverlayRoot_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_closing)
            return;

        ShowChrome();
        UpdateResizeCursor(e.GetPosition(OverlayRoot));
    }

    private void OverlayRoot_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing)
            return;

        ShowChrome();

        if (AnyMenuOpen)
            _ignoreSurfaceClicksUntil = Environment.TickCount64 + 400;

        // Popup со StaysOpen=False не закрывается кликом по своей же кнопке-открывателю
        // (WPF считает её PlacementTarget) и «съедает» нажатие. Закрываем меню сами.
        if (e.ChangedButton == MouseButton.Left && AnyMenuOpen)
        {
            var point = e.GetPosition(OverlayRoot);
            if (AudioMenuPopup.IsOpen && IsPointInside(AudioButton, point))
            {
                _audioMenuClosedTick = Environment.TickCount64;
                CloseSingleMenu(subtitle: false, returnFocus: true);
                e.Handled = true;
                return;
            }

            if (SubtitlesMenuPopup.IsOpen && IsPointInside(SubtitlesButton, point))
            {
                _subtitlesMenuClosedTick = Environment.TickCount64;
                CloseSingleMenu(subtitle: true, returnFocus: true);
                e.Handled = true;
                return;
            }
        }

        if (e.ChangedButton == MouseButton.Left && TryBeginResize(e))
        {
            e.Handled = true;
            return;
        }

        // Начало перетаскивания шкалы ставим до того, как Slider обработает
        // нажатие (он помечает PreviewMouseLeftButtonDown как Handled).
        if (e.ChangedButton == MouseButton.Left &&
            !_isScrubbing &&
            _durationMs > 0 &&
            !_hasError &&
            !_hasEnded &&
            IsVisualDescendantOf(e.OriginalSource, TimelineSlider))
        {
            BeginTimelineScrub();
        }
    }

    private bool IsPointInside(FrameworkElement element, Point overlayPoint)
    {
        try
        {
            if (!element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return false;

            var topLeft = element.TranslatePoint(new Point(0, 0), OverlayRoot);
            return overlayPoint.X >= topLeft.X &&
                   overlayPoint.X <= topLeft.X + element.ActualWidth &&
                   overlayPoint.Y >= topLeft.Y &&
                   overlayPoint.Y <= topLeft.Y + element.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private void OverlayRoot_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_closing || e.ChangedButton != MouseButton.Left)
            return;

        if (_isScrubbing)
            FinishScrubbing();
    }

    private void OverlayRoot_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!_closing && _isScrubbing && e.MouseDevice.LeftButton == MouseButtonState.Released)
            FinishScrubbing();
    }

    private void OverlayRoot_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_closing || AnyMenuOpen || e.Delta == 0)
            return;

        AdjustVolume(e.Delta >= 0 ? 5 : -5);
        e.Handled = true;
    }

    private void OverlayRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_uiReady)
            return;

        UpdateResponsiveLayout();
        UpdateBufferUi();
    }

    // ---------------------------------------------------------------------
    // Адаптивная раскладка для узкого встроенного слота
    // ---------------------------------------------------------------------

    private void UpdateResponsiveLayout()
    {
        if (!_uiReady)
            return;

        var width = OverlayRoot.ActualWidth > 0
            ? OverlayRoot.ActualWidth
            : (ActualWidth > 0 ? ActualWidth : 1280);
        var height = OverlayRoot.ActualHeight > 0
            ? OverlayRoot.ActualHeight
            : (ActualHeight > 0 ? ActualHeight : 720);

        var mode = width < 600
            ? PlayerLayoutMode.Compact
            : width < 800
                ? PlayerLayoutMode.Medium
                : PlayerLayoutMode.Wide;
        var shortHeight = height < 340;
        var modeChanged = mode != _layoutMode || shortHeight != _shortLayout;
        if (modeChanged && AnyMenuOpen)
            CloseMenusProgrammatically(returnFocus: false);
        _layoutMode = mode;
        _shortLayout = shortHeight;

        var compact = mode == PlayerLayoutMode.Compact;
        var medium = mode == PlayerLayoutMode.Medium;

        BottomBar.Margin = compact
            ? new Thickness(12, 0, 12, 12)
            : medium
                ? new Thickness(20, 0, 20, 14)
                : new Thickness(26, 0, 24, 16);
        TimelineRow.Margin = compact ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 0, 7);

        if (compact)
        {
            TimeStack.Margin = new Thickness(6, 0, 0, 0);
            CurrentTimeText.Width = 56;
            CurrentTimeText.FontSize = 13;
            DurationText.Width = 54;
            DurationText.FontSize = 13;
            TimeSeparator.FontSize = 13;
            TimeSeparator.Margin = new Thickness(3, 0, 3, 0);

            SkipBackButton.Content = "−10";
            SkipBackButton.Width = 40;
            SkipBackButton.Height = 40;
            SkipBackButton.MinWidth = 40;
            SkipBackButton.Padding = new Thickness(0);
            SkipBackButton.FontSize = 12.5;
            SkipBackButton.Margin = new Thickness(6, 0, 0, 0);

            SkipForwardButton.Content = "+10";
            SkipForwardButton.Width = 40;
            SkipForwardButton.Height = 40;
            SkipForwardButton.MinWidth = 40;
            SkipForwardButton.Padding = new Thickness(0);
            SkipForwardButton.FontSize = 12.5;
            SkipForwardButton.Margin = new Thickness(4, 0, 0, 0);

            MuteButton.Width = 38;
            MuteButton.MinWidth = 38;
            MuteButton.Height = 40;
            VolumeSlider.Width = 44;
            VolumeSlider.Margin = new Thickness(2, 0, 4, 0);
        }
        else
        {
            TimeStack.Margin = new Thickness(16, 0, 0, 0);
            CurrentTimeText.Width = 68;
            CurrentTimeText.FontSize = 14;
            DurationText.Width = 58;
            DurationText.FontSize = 14;
            TimeSeparator.FontSize = 14;
            TimeSeparator.Margin = new Thickness(7, 0, 7, 0);

            SkipBackButton.Content = "−10 с";
            SkipBackButton.Width = double.NaN;
            SkipBackButton.Height = 42;
            SkipBackButton.MinWidth = 54;
            SkipBackButton.Padding = new Thickness(8, 0, 8, 0);
            SkipBackButton.FontSize = 13.3;
            SkipBackButton.Margin = new Thickness(8, 0, 0, 0);

            SkipForwardButton.Content = "+10 с";
            SkipForwardButton.Width = double.NaN;
            SkipForwardButton.Height = 42;
            SkipForwardButton.MinWidth = 54;
            SkipForwardButton.Padding = new Thickness(8, 0, 8, 0);
            SkipForwardButton.FontSize = 13.3;
            SkipForwardButton.Margin = new Thickness(6, 0, 0, 0);

            MuteButton.Width = 38;
            MuteButton.MinWidth = 40;
            MuteButton.Height = 40;
            VolumeSlider.Width = medium ? 64 : 82;
            VolumeSlider.Margin = medium ? new Thickness(2, 0, 4, 0) : new Thickness(2, 0, 6, 0);
        }

        VolumeText.Visibility = mode == PlayerLayoutMode.Wide ? Visibility.Visible : Visibility.Collapsed;
        VolumeSeparator.Visibility = mode == PlayerLayoutMode.Wide ? Visibility.Visible : Visibility.Collapsed;

        var labelMaxWidth = medium ? 84 : 140;
        ConfigureSelectorButton(AudioButton, AudioLabelStack, AudioIcon, AudioChevron, AudioButtonText, compact, compact ? 4 : 8, labelMaxWidth);
        ConfigureSelectorButton(SubtitlesButton, SubtitlesLabelStack, SubtitlesIcon, SubtitlesChevron, SubtitlesButtonText, compact, compact ? 4 : 8, labelMaxWidth);

        var fullscreenSize = compact ? 46 : 44;
        FullscreenButton.Width = fullscreenSize;
        FullscreenButton.Height = fullscreenSize;
        FullscreenButton.MinWidth = fullscreenSize;

        var compactPanel = height < 500 || width < 600;
        UpdateCompactPanels(compactPanel, width, height);
        UpdatePausedBadge(shortHeight);

        var panelVisible = ErrorPanel.Visibility == Visibility.Visible || EndedPanel.Visibility == Visibility.Visible;
        BottomBar.Visibility = compactPanel && panelVisible && height < 290
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private static void ConfigureSelectorButton(
        Button button,
        FrameworkElement labelStack,
        FrameworkElement icon,
        FrameworkElement chevron,
        TextBlock text,
        bool compact,
        double marginRight,
        double maxTextWidth)
    {
        if (compact)
        {
            button.Width = 40;
            button.Height = 40;
            button.MinWidth = 40;
            button.Padding = new Thickness(0);
            labelStack.Visibility = Visibility.Collapsed;
            icon.Visibility = Visibility.Visible;
            chevron.Visibility = Visibility.Collapsed;
        }
        else
        {
            button.Width = double.NaN;
            button.Height = 42;
            button.MinWidth = 0;
            button.Padding = new Thickness(9, 0, 9, 0);
            labelStack.Visibility = Visibility.Visible;
            icon.Visibility = Visibility.Collapsed;
            chevron.Visibility = Visibility.Visible;
            text.MaxWidth = maxTextWidth;
        }

        button.Margin = new Thickness(0, 0, marginRight, 0);
    }

    private void UpdateCompactPanels(bool compactPanel, double width, double height)
    {
        if (compactPanel)
        {
            const double padH = 14;
            const double padV = 10;
            var panelMax = Math.Max(260, width - 16);
            var innerMax = Math.Max(220, panelMax - padH * 2);
            var topPlacement = height < 320;
            var vertical = topPlacement ? VerticalAlignment.Top : VerticalAlignment.Center;
            var margin = topPlacement ? new Thickness(0, 84, 0, 0) : new Thickness(0);

            ErrorPanel.Padding = new Thickness(padH, padV, padH, padV);
            ErrorPanel.CornerRadius = new CornerRadius(14);
            ErrorPanel.MaxWidth = panelMax;
            ErrorPanel.HorizontalAlignment = HorizontalAlignment.Center;
            ErrorPanel.VerticalAlignment = vertical;
            ErrorPanel.Margin = margin;
            ErrorContentStack.MaxWidth = innerMax;
            ErrorIconBadge.Visibility = Visibility.Collapsed;
            ErrorTitleText.FontSize = 15.5;
            ErrorTitleText.Margin = new Thickness(0);
            ErrorText.FontSize = 12.5;
            ErrorText.LineHeight = 17;
            ErrorText.Margin = new Thickness(0, 4, 0, 0);
            ErrorActions.Margin = new Thickness(0, 8, 0, 0);
            StylePanelButton(RetryButton, 34, 104, 12, 13.5);
            StylePanelButton(ErrorCloseButton, 34, 104, 12, 13.5);
            RetryButton.Margin = new Thickness(0, 0, 8, 0);

            EndedPanel.Padding = new Thickness(padH, padV, padH, padV);
            EndedPanel.CornerRadius = new CornerRadius(14);
            EndedPanel.MaxWidth = panelMax;
            EndedPanel.HorizontalAlignment = HorizontalAlignment.Center;
            EndedPanel.VerticalAlignment = vertical;
            EndedPanel.Margin = margin;
            EndedContentStack.MaxWidth = innerMax;
            EndedTitleText.FontSize = 17;
            EndedTitleText.Margin = new Thickness(0);
            EndedText.FontSize = 12.5;
            EndedText.LineHeight = 17;
            EndedText.Margin = new Thickness(0, 4, 0, 0);
            EndedActions.Margin = new Thickness(0, 8, 0, 0);
            StylePanelButton(ReplayButton, 34, 112, 12, 13.5);
            StylePanelButton(EndedCloseButton, 34, 104, 12, 13.5);
            ReplayButton.Margin = new Thickness(0, 0, 8, 0);
        }
        else
        {
            ErrorPanel.Padding = new Thickness(30, 26, 30, 26);
            ErrorPanel.CornerRadius = new CornerRadius(18);
            ErrorPanel.MaxWidth = 500;
            ErrorPanel.HorizontalAlignment = HorizontalAlignment.Center;
            ErrorPanel.VerticalAlignment = VerticalAlignment.Center;
            ErrorPanel.Margin = new Thickness(0);
            ErrorContentStack.MaxWidth = 440;
            ErrorIconBadge.Visibility = Visibility.Visible;
            ErrorTitleText.FontSize = 24;
            ErrorTitleText.Margin = new Thickness(0, 16, 0, 0);
            ErrorText.FontSize = 14.5;
            ErrorText.LineHeight = 22;
            ErrorText.Margin = new Thickness(0, 10, 0, 0);
            ErrorActions.Margin = new Thickness(0, 22, 0, 0);
            StylePanelButton(RetryButton, 42, 128, 18, 14.5);
            StylePanelButton(ErrorCloseButton, 42, 128, 18, 14.5);
            RetryButton.Margin = new Thickness(0, 0, 10, 0);

            EndedPanel.Padding = new Thickness(30, 26, 30, 26);
            EndedPanel.CornerRadius = new CornerRadius(18);
            EndedPanel.MaxWidth = 500;
            EndedPanel.HorizontalAlignment = HorizontalAlignment.Center;
            EndedPanel.VerticalAlignment = VerticalAlignment.Center;
            EndedPanel.Margin = new Thickness(0);
            EndedContentStack.MaxWidth = 440;
            EndedTitleText.FontSize = 25;
            EndedTitleText.Margin = new Thickness(0);
            EndedText.FontSize = 14.5;
            EndedText.LineHeight = 22;
            EndedText.Margin = new Thickness(0, 10, 0, 0);
            EndedActions.Margin = new Thickness(0, 22, 0, 0);
            StylePanelButton(ReplayButton, 42, 128, 18, 14.5);
            StylePanelButton(EndedCloseButton, 42, 128, 18, 14.5);
            ReplayButton.Margin = new Thickness(0, 0, 10, 0);
        }
    }

    private static void StylePanelButton(Button button, double height, double minWidth, double paddingHorizontal, double fontSize)
    {
        button.Height = height;
        button.MinWidth = minWidth;
        button.Padding = new Thickness(paddingHorizontal, 0, paddingHorizontal, 0);
        button.FontSize = fontSize;
    }

    private void UpdatePausedBadge(bool shortHeight)
    {
        if (shortHeight)
        {
            PausedBadge.Width = 52;
            PausedBadge.Height = 52;
            PausedBadge.Margin = new Thickness(0, 0, 0, 12);
            PausedBadgeIcon.Width = 18;
            PausedBadgeIcon.Height = 18;
        }
        else
        {
            PausedBadge.Width = 88;
            PausedBadge.Height = 88;
            PausedBadge.Margin = new Thickness(0);
            PausedBadgeIcon.Width = 28;
            PausedBadgeIcon.Height = 28;
        }
    }

    private bool CanResizeHostWindow()
    {
        var owner = Window.GetWindow(this);
        return owner != null &&
               owner.WindowStyle == WindowStyle.None &&
               owner.WindowState == WindowState.Normal &&
               !_isFullscreen &&
               !_closing;
    }

    private bool TryBeginResize(MouseButtonEventArgs e)
    {
        if (!CanResizeHostWindow())
            return false;

        var width = OverlayRoot.ActualWidth;
        var height = OverlayRoot.ActualHeight;
        if (width <= 0 || height <= 0)
            return false;

        var p = e.GetPosition(OverlayRoot);
        var left = p.X <= ResizeEdge;
        var right = p.X >= width - ResizeEdge;
        var top = p.Y <= ResizeEdge;
        var bottom = p.Y >= height - ResizeEdge;
        if (!left && !right && !top && !bottom)
            return false;

        int hitTest;
        if (top && left)
            hitTest = PlayerNative.HTTOPLEFT;
        else if (top && right)
            hitTest = PlayerNative.HTTOPRIGHT;
        else if (bottom && left)
            hitTest = PlayerNative.HTBOTTOMLEFT;
        else if (bottom && right)
            hitTest = PlayerNative.HTBOTTOMRIGHT;
        else if (left)
            hitTest = PlayerNative.HTLEFT;
        else if (right)
            hitTest = PlayerNative.HTRIGHT;
        else if (top)
            hitTest = PlayerNative.HTTOP;
        else
            hitTest = PlayerNative.HTBOTTOM;

        BeginNativeWindowAction(hitTest);
        return true;
    }

    private void UpdateResizeCursor(Point p)
    {
        var cursor = Cursors.Arrow;
        if (_chromeVisible && CanResizeHostWindow() && !_hasError)
        {
            var width = OverlayRoot.ActualWidth;
            var height = OverlayRoot.ActualHeight;
            if (width > 0 && height > 0)
            {
                var left = p.X <= ResizeEdge;
                var right = p.X >= width - ResizeEdge;
                var top = p.Y <= ResizeEdge;
                var bottom = p.Y >= height - ResizeEdge;
                if (top && left)
                    cursor = Cursors.SizeNWSE;
                else if (top && right)
                    cursor = Cursors.SizeNESW;
                else if (bottom && left)
                    cursor = Cursors.SizeNESW;
                else if (bottom && right)
                    cursor = Cursors.SizeNWSE;
                else if (left || right)
                    cursor = Cursors.SizeWE;
                else if (top || bottom)
                    cursor = Cursors.SizeNS;
            }
        }

        if (!ReferenceEquals(OverlayRoot.Cursor, cursor))
            OverlayRoot.Cursor = cursor;
    }

    private void BeginNativeWindowAction(int hitTest)
    {
        var owner = Window.GetWindow(this);
        var hwnd = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            PlayerNative.ReleaseCapture();
            PlayerNative.SendMessage(hwnd, PlayerNative.WM_NCLBUTTONDOWN, new IntPtr(hitTest), IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Native window action failed: " + ex.Message);
        }
    }

    private void SurfaceHit_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || e.ChangedButton != MouseButton.Left)
            return;

        // Клик, которым закрыли меню дорожек, не должен заодно ставить паузу
        // или переключать полный экран.
        if (Environment.TickCount64 < _ignoreSurfaceClicksUntil)
        {
            _clickTimer.Stop();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 2)
        {
            _clickTimer.Stop();
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.ClickCount == 1)
        {
            _clickTimer.Stop();
            _clickTimer.Start();
        }
    }

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_closing || e.ChangedButton != MouseButton.Left)
            return;

        if (IsInsideButton(e.OriginalSource))
            return;

        ShowChrome();

        if (e.ClickCount == 2)
        {
            ToggleFullscreen();
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1 && CanResizeHostWindow())
        {
            BeginNativeWindowAction(PlayerNative.HTCAPTION);
            e.Handled = true;
        }
    }

    private static bool IsInsideButton(object? source)
    {
        var current = source as DependencyObject;
        while (current != null)
        {
            if (current is ButtonBase)
                return true;
            current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void ClickTimer_Tick(object? sender, EventArgs e)
    {
        _clickTimer.Stop();
        if (_closing || _hasError || _hasEnded)
            return;

        ShowChrome();
        TogglePlayback();
    }

    private void AutoHideTimer_Tick(object? sender, EventArgs e)
    {
        _autoHideTimer.Stop();
        if (!CanAutoHideChrome())
            return;

        if (ChromeRoot.IsMouseOver)
        {
            RestartAutoHideTimer();
            return;
        }

        HideChrome();
    }

    private void SeekIndicatorTimer_Tick(object? sender, EventArgs e)
    {
        ResetSeekAccumulation();
    }

    // ---------------------------------------------------------------------
    // Видимость панелей, автоскрытие через 2,5 секунды
    // ---------------------------------------------------------------------

    private bool CanAutoHideChrome()
    {
        return !_closing &&
               _isPlaying &&
               !_isPaused &&
               !_wantPaused &&
               !_isOpening &&
               !_isBuffering &&
               !_hasEnded &&
               !_hasError &&
               !_isScrubbing &&
               !AnyMenuOpen;
    }

    private void RestartAutoHideTimer()
    {
        if (_autoHideTimer == null)
            return;

        _autoHideTimer.Stop();
        if (CanAutoHideChrome())
            _autoHideTimer.Start();
    }

    private void ShowChrome()
    {
        if (_closing || !_uiReady)
            return;

        if (!_chromeVisible)
        {
            _chromeVisible = true;
            SurfaceHit.Cursor = null;
            ChromeRoot.IsHitTestVisible = true;
            AnimateChrome(visible: true);
        }

        RestartAutoHideTimer();
    }

    private void HideChrome()
    {
        if (_closing || !_chromeVisible)
            return;

        _chromeVisible = false;
        ChromeRoot.IsHitTestVisible = false;
        AnimateChrome(visible: false);
        // The provider controls share the player's dispatcher. Keep the hidden
        // cursor local to the fullscreen video, even if the pointer has left it.
        SurfaceHit.Cursor = _isFullscreen ? Cursors.None : null;
        OverlayRoot.Cursor = Cursors.Arrow;
    }

    private void AnimateChrome(bool visible)
    {
        var targetOpacity = visible ? 1.0 : 0.0;
        var targetTopY = visible ? 0.0 : -ChromeSlideOffset;
        var targetBottomY = visible ? 0.0 : ChromeSlideOffset;

        var fromOpacity = ChromeRoot.Opacity;
        var fromTopY = TopBarTranslate.Y;
        var fromBottomY = BottomBarTranslate.Y;

        ChromeRoot.BeginAnimation(OpacityProperty, null);
        TopBarTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        BottomBarTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ChromeRoot.Opacity = targetOpacity;
        TopBarTranslate.Y = targetTopY;
        BottomBarTranslate.Y = targetBottomY;

        if (!ChromeRoot.IsLoaded || _closing || !SystemParameters.ClientAreaAnimation)
            return;
        if (Math.Abs(fromOpacity - targetOpacity) < 0.001 &&
            Math.Abs(fromTopY - targetTopY) < 0.001 &&
            Math.Abs(fromBottomY - targetBottomY) < 0.001)
        {
            return;
        }

        var milliseconds = visible ? ChromeShowDurationMs : ChromeHideDurationMs;
        IEasingFunction easing = visible
            ? new CubicEase { EasingMode = EasingMode.EaseOut }
            : new QuadraticEase { EasingMode = EasingMode.EaseIn };
        var duration = TimeSpan.FromMilliseconds(milliseconds);

        ChromeRoot.BeginAnimation(
            OpacityProperty,
            MakeChromeAnimation(fromOpacity, targetOpacity, duration, easing),
            HandoffBehavior.SnapshotAndReplace);
        TopBarTranslate.BeginAnimation(
            TranslateTransform.YProperty,
            MakeChromeAnimation(fromTopY, targetTopY, duration, easing),
            HandoffBehavior.SnapshotAndReplace);
        BottomBarTranslate.BeginAnimation(
            TranslateTransform.YProperty,
            MakeChromeAnimation(fromBottomY, targetBottomY, duration, easing),
            HandoffBehavior.SnapshotAndReplace);
    }

    private static DoubleAnimation MakeChromeAnimation(double from, double to, TimeSpan duration, IEasingFunction easing) =>
        new()
        {
            From = from,
            To = to,
            Duration = duration,
            FillBehavior = FillBehavior.Stop,
            EasingFunction = easing,
        };

    private void SystemParameters_StaticPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.ClientAreaAnimation) || SystemParameters.ClientAreaAnimation)
            return;
        if (!Dispatcher.CheckAccess())
        {
            if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                Dispatcher.BeginInvoke(new Action(() => SystemParameters_StaticPropertyChanged(sender, e)));
            return;
        }
        if (_uiReady && !_closing)
            AnimateChrome(_chromeVisible);
    }

    // ---------------------------------------------------------------------
    // Полноэкранный режим
    // ---------------------------------------------------------------------

    private void FullscreenButton_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (_closing)
            return;

        ShowChrome();
        var owner = Window.GetWindow(this);
        if (owner != null)
            PlaybackHost.ToggleFullscreen(owner);
    }

    internal void NotifyFullscreenChanged(bool isFullscreen)
    {
        if (_closing)
            return;

        _isFullscreen = isFullscreen;
        UpdateFullscreenUi();
        OverlayRoot.Cursor = Cursors.Arrow;
        ShowChrome();
    }

    private void UpdateFullscreenUi()
    {
        if (!_uiReady)
            return;

        var key = _isFullscreen ? "FullscreenExitGeometry" : "FullscreenEnterGeometry";
        if (FindResource(key) is Geometry geometry)
            FullscreenIcon.Data = geometry;

        var tip = _isFullscreen ? "Выйти из полноэкранного режима (Esc)" : "Полноэкранный режим (F / F11)";
        FullscreenButton.ToolTip = tip;
        AutomationProperties.SetName(FullscreenButton, _isFullscreen ? "Выйти из полноэкранного режима" : "Полный экран");
    }

    // ---------------------------------------------------------------------
    // Кнопки интерфейса
    // ---------------------------------------------------------------------

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        ShowChrome();
        TogglePlayback();
    }

    private void PausedBadge_Click(object sender, RoutedEventArgs e)
    {
        ShowChrome();
        if (_isPaused)
            TogglePlayback();
    }

    private void SkipBackButton_Click(object sender, RoutedEventArgs e)
    {
        ShowChrome();
        SeekBy(-SeekStepMs);
    }

    private void SkipForwardButton_Click(object sender, RoutedEventArgs e)
    {
        ShowChrome();
        SeekBy(SeekStepMs);
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ReplayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _restarting)
            return;

        ShowChrome();
        _ = RestartPlaybackAsync(0);
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_closing || _restarting)
            return;

        ShowChrome();
        _ = RetryPlaybackAsync();
    }

    internal bool OtherSourcesRequested { get; private set; }

    private void ErrorClose_Click(object sender, RoutedEventArgs e)
    {
        OtherSourcesRequested = Window.GetWindow(this) is IPlaybackShell;
        RequestClose();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => RequestClose();

    // ---------------------------------------------------------------------
    // Вспомогательные методы и закрытие
    // ---------------------------------------------------------------------

    private long SafeGetLength()
    {
        var player = _player;
        if (player == null || _closing || _disposed || _nativeReleased)
            return -1;
        try
        {
            return player.Length;
        }
        catch
        {
            return -1;
        }
    }

    private long SafeGetTime()
    {
        var player = _player;
        if (player == null || _closing || _disposed || _nativeReleased)
            return -1;
        try
        {
            return player.Time;
        }
        catch
        {
            return -1;
        }
    }

    private bool SafeIsPlaying()
    {
        var player = _player;
        if (player == null || _closing || _disposed || _nativeReleased)
            return false;
        try
        {
            return player.IsPlaying;
        }
        catch
        {
            return false;
        }
    }

    private uint SafeVoutCount()
    {
        var player = _player;
        if (player == null || _closing || _disposed || _nativeReleased)
            return 0;
        try
        {
            return player.VoutCount;
        }
        catch
        {
            return 0;
        }
    }

    private static string ErrorTitleForKind(PlayerSourceKind kind) => kind switch
    {
        PlayerSourceKind.Hls => "Не удалось запустить поток",
        PlayerSourceKind.Http => "Не удалось запустить поток",
        PlayerSourceKind.LocalGateway => "Поток торрент-движка недоступен",
        _ => "Не удалось воспроизвести",
    };

    private static string ErrorTextForKind(PlayerSourceKind kind) => kind switch
    {
        PlayerSourceKind.Hls =>
            "Не удалось загрузить плейлист HLS. Проверьте подключение к интернету и повторите попытку.",
        PlayerSourceKind.Http =>
            "Не удалось подключиться к источнику видео. Проверьте подключение к интернету и повторите попытку.",
        PlayerSourceKind.LocalGateway =>
            "Локальный движок не отдал видеопоток.\nУбедитесь, что раздача загружается, и повторите попытку.",
        _ => "Источник видео недоступен. Повторите попытку.",
    };

    private static string LaunchErrorText(PlayerSourceKind kind) => kind switch
    {
        PlayerSourceKind.Hls or PlayerSourceKind.Http =>
            "Не удалось открыть поток. Проверьте адрес и подключение к интернету.",
        PlayerSourceKind.LocalGateway =>
            "Не удалось открыть поток торрент-движка. Убедитесь, что раздача активна, и повторите попытку.",
        _ => "Не удалось открыть источник видео. Проверьте адрес и повторите попытку.",
    };

    private void StopTimers()
    {
        _uiTimer?.Stop();
        _autoHideTimer?.Stop();
        _seekIndicatorTimer?.Stop();
        _clickTimer?.Stop();
        _trackRefreshTimer?.Stop();
        _seekApplyTimer?.Stop();
    }

    internal void RequestClose()
    {
        if (_closing)
            return;

        var handler = CloseRequested;
        if (handler != null)
        {
            handler();
            return;
        }

        ClosePlayback();
        if (Parent is Panel panel)
            panel.Children.Remove(this);
    }

    internal void ClosePlayback()
    {
        if (_closing)
            return;

        _closing = true;
        try
        {
            SyncPositionForSave();
            SaveProgress(force: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Save progress on close failed: " + ex);
        }

        StopTimers();
        CloseMenusProgrammatically(returnFocus: false);
        DetachOverlayWindowEvents();
        SystemParameters.StaticPropertyChanged -= SystemParameters_StaticPropertyChanged;

        if (_hostWindow != null)
        {
            try
            {
                _hostWindow.Closed -= HostWindow_Closed;
            }
            catch
            {
                // ignore
            }

            _hostWindow = null;
        }

        SurfaceHit.Cursor = null;

        // Отцепляем дерево до Dispose: иначе отложенный Loaded после выхода из fullscreen
        // приходит в уже освобождённый VideoHwndHost и срабатывает Trace.Assert в LibVLCSharp.WPF.
        Content = null;

        // Сначала отвязываем LibVLC от HWND и освобождаем VideoView (HWND + окно-оверлей),
        // но не вызываем здесь синхронный player.Stop().
        try
        {
            if (PlayerView.MediaPlayer != null)
                PlayerView.MediaPlayer = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine("Detach MediaPlayer from VideoView failed: " + ex.Message);
        }

        try
        {
            PlayerView.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine("VideoView dispose failed: " + ex.Message);
        }

        _disposed = true;
        StartNativeCleanup();
    }

    private void StartNativeCleanup()
    {
        _opening.Cancel();
        _opening.Dispose();
        if (_rewind != null)
        {
            _ = _rewind.DisposeAsync();
            _rewind = null;
        }
        var player = _player;
        var media = _media;
        var libVlc = _libVlc;
        _player = null;
        _media = null;
        _libVlc = null;

        if (player != null)
        {
            try
            {
                DetachPlayerEvents(player);
            }
            catch
            {
                // ignore
            }
        }

        if (player == null && libVlc == null)
            return;

        // LibVLC 3 Stop() синхронный и может ждать потоки VLC. Выполняем остановку
        // и освобождение в фоне: UI-поток свободен, событийные колбэки уже отключены,
        // а колбэки VLC никогда не делают синхронных вызовов в UI — дедлока нет.
        _ = Task.Run(() =>
        {
            lock (_nativeLock)
            {
                if (_nativeReleased)
                    return;
                _nativeReleased = true;

                try
                {
                    player?.Stop();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("Native Stop failed: " + ex.Message);
                }

                try
                {
                    media?.Dispose();
                }
                catch
                {
                    // ignore
                }

                try
                {
                    player?.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("MediaPlayer dispose failed: " + ex.Message);
                }

                try
                {
                    libVlc?.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("LibVLC dispose failed: " + ex.Message);
                }
            }
        });
    }
}
