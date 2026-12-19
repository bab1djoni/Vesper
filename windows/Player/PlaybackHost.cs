using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Vesper;

internal interface IPlaybackShell
{
    Grid PlaybackSurface { get; }
    IReadOnlyList<StreamOption> Sources { get; }
    Task<StreamOption> RefreshSourceAsync(StreamOption option, CancellationToken ct);
    void RememberSource(StreamOption option);
    void ShowOtherSources();
}

/// <summary>Размещает видео и управляет полноэкранным режимом главного окна.</summary>
internal static class PlaybackHost
{
    private static readonly object Sync = new();
    private static readonly Dictionary<Window, Session> Sessions = new();

    internal static Task PlayAsync(
        Window owner,
        string title,
        StreamOption source,
        long startMs,
        Action<long, long> progress,
        CancellationToken ct, Action<StreamOption>? remember = null)
    {
        if (owner is null) throw new ArgumentNullException(nameof(owner));
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (progress is null) throw new ArgumentNullException(nameof(progress));

        if (!owner.Dispatcher.CheckAccess())
            return owner.Dispatcher.InvokeAsync(() => PlayOnUiAsync(owner, title, source, startMs, progress, ct, remember)).Task.Unwrap();

        return PlayOnUiAsync(owner, title, source, startMs, progress, ct, remember);
    }

    private static async Task PlayOnUiAsync(
        Window owner,
        string title,
        StreamOption source,
        long startMs,
        Action<long, long> progress,
        CancellationToken ct, Action<StreamOption>? remember = null)
    {
        ct.ThrowIfCancellationRequested();
        PlayerWindow? view = null;
        view = new PlayerWindow(title, source, startMs, (position, duration) =>
        {
            if (view?.LastPlayedSource is { } current) remember?.Invoke(current);
            progress(position, duration);
        });
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCloseRequested() => finished.TrySetResult();
        view.CloseRequested += OnCloseRequested;
        try
        {
            await ShowViewAsync(owner, view, finished.Task, ct, isPlayerView: true).ConfigureAwait(true);
            if (view.OtherSourcesRequested && !ct.IsCancellationRequested && owner is IPlaybackShell picker)
                picker.ShowOtherSources();
        }
        finally
        {
            if (view.LastPlayedSource is { Source: not null } played && owner is IPlaybackShell host)
                host.RememberSource(played);
            view.CloseRequested -= OnCloseRequested;
            try
            {
                if (owner.Dispatcher.CheckAccess())
                    view.ClosePlayback();
                else if (!owner.Dispatcher.HasShutdownStarted && !owner.Dispatcher.HasShutdownFinished)
                    owner.Dispatcher.Invoke(new Action(view.ClosePlayback));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PlaybackHost final cleanup failed: " + ex.Message);
            }
        }
    }

    internal static Task ShowAsync(Window owner, FrameworkElement view, Task finished, CancellationToken ct)
    {
        if (owner is null) throw new ArgumentNullException(nameof(owner));
        if (view is null) throw new ArgumentNullException(nameof(view));
        if (finished is null) throw new ArgumentNullException(nameof(finished));

        if (!owner.Dispatcher.CheckAccess())
            return owner.Dispatcher.InvokeAsync(() => ShowViewAsync(owner, view, finished, ct, isPlayerView: false)).Task.Unwrap();

        return ShowViewAsync(owner, view, finished, ct, isPlayerView: false);
    }

    internal static bool IsActive(Window owner)
    {
        if (owner is null)
            return false;
        lock (Sync)
            return Sessions.ContainsKey(owner);
    }

    internal static bool IsFullscreen(Window owner)
    {
        if (owner is null)
            return false;
        lock (Sync)
            return Sessions.TryGetValue(owner, out var session) && session.IsFullscreen;
    }

    internal static void ToggleFullscreen(Window owner)
    {
        if (owner is null)
            return;
        if (!owner.Dispatcher.CheckAccess())
        {
            if (owner.Dispatcher.HasShutdownStarted || owner.Dispatcher.HasShutdownFinished)
                return;
            owner.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => ToggleFullscreen(owner)));
            return;
        }

        Session? session;
        lock (Sync)
            Sessions.TryGetValue(owner, out session);
        session?.ToggleFullscreen();
    }

    internal static void Stop(Window owner)
    {
        if (owner is null)
            return;
        if (!owner.Dispatcher.CheckAccess())
        {
            if (owner.Dispatcher.HasShutdownStarted || owner.Dispatcher.HasShutdownFinished)
                return;
            try
            {
                owner.Dispatcher.Invoke(new Action(() => Stop(owner)));
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PlaybackHost.Stop dispatch failed: " + ex.Message);
            }

            return;
        }

        Session? session;
        lock (Sync)
            Sessions.TryGetValue(owner, out session);
        session?.StopFromHost();
    }

    private static Task ShowViewAsync(
        Window owner,
        FrameworkElement view,
        Task finished,
        CancellationToken ct,
        bool isPlayerView)
    {
        ct.ThrowIfCancellationRequested();
        if (IsActive(owner))
            throw new InvalidOperationException("Воспроизведение уже открыто в этом окне.");

        var session = new Session(owner, view, finished, ct, isPlayerView);
        lock (Sync)
        {
            if (Sessions.ContainsKey(owner))
                throw new InvalidOperationException("Воспроизведение уже открыто в этом окне.");
            Sessions[owner] = session;
        }

        try
        {
            session.Attach();
        }
        catch (Exception)
        {
            RemoveSession(session);
            session.Abort();
            throw;
        }

        session.Start();
        return session.Completion;
    }

    private static void RemoveSession(Session session)
    {
        lock (Sync)
        {
            if (Sessions.TryGetValue(session.Owner, out var current) && ReferenceEquals(current, session))
                Sessions.Remove(session.Owner);
        }
    }

    internal static Key NormalizeKey(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.ImeProcessed)
            key = e.ImeProcessedKey;
        if (key == Key.DeadCharProcessed)
            key = e.DeadCharProcessedKey;
        return key;
    }

    internal static bool IsTextInputFocused(IInputElement? focused)
    {
        var current = focused as DependencyObject;
        while (current != null)
        {
            if (current is TextBoxBase || current is PasswordBox)
                return true;
            current = current is Visual
                ? VisualTreeHelper.GetParent(current)
                : current is FrameworkContentElement content
                    ? content.Parent
                    : LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private enum StopReason
    {
        Normal,
        Canceled,
        Faulted,
    }

    private sealed class Session
    {
        private readonly Window _owner;
        private readonly FrameworkElement _view;
        private readonly Task _finished;
        private readonly CancellationToken _ct;
        private readonly bool _isPlayerView;
        private readonly TaskCompletionSource _completion = new();
        private readonly List<(UIElement Element, bool IsHitTestVisible, bool IsEnabled)> _mutedElements = new();
        private readonly List<(UIElement Element, bool IsHitTestVisible, bool IsEnabled)> _fullscreenMuted = new();

        private CancellationTokenRegistration _ctRegistration;
        private HwndSource? _ownerSource;
        private Grid? _root;
        private Grid? _slot;
        private Grid? _fullscreenLayer;
        private IInputElement? _originalFocus;
        private IntPtr _hwnd;
        private IntPtr _originalStyle;
        private IntPtr _originalExStyle;
        private PlayerNative.RECT _windowedRect;
        private WindowState _windowedState = WindowState.Normal;
        private bool _windowedRectValid;
        private volatile bool _isFullscreen;
        private bool _fullscreenApplied;
        private bool _ownerBoundsTouched;
        private bool _stopped;
        private bool _attached;

        public Session(Window owner, FrameworkElement view, Task finished, CancellationToken ct, bool isPlayerView)
        {
            _owner = owner;
            _view = view;
            _finished = finished;
            _ct = ct;
            _isPlayerView = isPlayerView;
        }

        public Window Owner => _owner;

        public bool IsFullscreen => _isFullscreen;

        public Task Completion => _completion.Task;

        public void Attach()
        {
            _root = _owner.Content as Grid
                ?? throw new InvalidOperationException("Корневой контейнер окна должен быть Grid.");
            _hwnd = new WindowInteropHelper(_owner).Handle;
            if (_hwnd == IntPtr.Zero)
                throw new InvalidOperationException("Главное окно ещё не создано.");

            _originalFocus = Keyboard.FocusedElement;
            var shell = _owner as IPlaybackShell;
            _slot = shell?.PlaybackSurface ?? FindPlayerSlot(_owner, _root);
            if (shell != null)
            {
                foreach (UIElement child in _root.Children)
                    if (!ReferenceEquals(child, _slot))
                        MuteElement(child);
            }

            if (_slot != null)
            {
                foreach (UIElement child in _slot.Children)
                    MuteElement(child);
                _slot.Visibility = Visibility.Visible;
                _slot.Children.Add(_view);
            }
            else
            {
                foreach (UIElement child in _root.Children)
                    MuteElement(child);
                _root.Children.Add(_view);
            }

            Panel.SetZIndex(_view, 2000);
            _view.HorizontalAlignment = HorizontalAlignment.Stretch;
            _view.VerticalAlignment = VerticalAlignment.Stretch;

            _owner.PreviewKeyDown += Owner_PreviewKeyDown;
            _owner.Closing += Owner_Closing;
            _owner.Closed += Owner_Closed;
            HookOwnerSource();
            if (_slot != null)
                _slot.IsVisibleChanged += Slot_IsVisibleChanged;
            if (_view is PlayerWindow player)
                player.CloseRequested += OnViewCloseRequested;

            _attached = true;
            if (shell != null)
                EnterFullscreen();
            if (!_isFullscreen)
                FocusView();
        }

        public void Start()
        {
            if (_stopped)
                return;

            if (_ct.IsCancellationRequested)
            {
                StopInternal(StopReason.Canceled, restoreOwner: true);
                return;
            }

            _ctRegistration = _ct.Register(static state =>
            {
                var session = (Session)state!;
                var dispatcher = session._owner.Dispatcher;
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;
                if (dispatcher.CheckAccess())
                    session.StopInternal(StopReason.Canceled, restoreOwner: true);
                else
                    dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                        session.StopInternal(StopReason.Canceled, restoreOwner: true)));
            }, this);

            if (_finished.IsCompleted)
                CompleteFromFinished();
            else
                ObserveFinishedAsync();
        }

        private async void ObserveFinishedAsync()
        {
            Exception? error = null;
            try
            {
                await _finished.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Завершённая задача view закрывает сеанс.
            }
            catch (Exception ex)
            {
                error = ex;
            }

            if (error != null)
                StopInternal(StopReason.Faulted, restoreOwner: true, error);
            else
                StopInternal(StopReason.Normal, restoreOwner: true);
        }

        private void CompleteFromFinished()
        {
            if (_finished.IsFaulted)
                StopInternal(StopReason.Faulted, restoreOwner: true, _finished.Exception?.GetBaseException());
            else
                StopInternal(StopReason.Normal, restoreOwner: true);
        }

        private void OnViewCloseRequested()
        {
            StopInternal(StopReason.Normal, restoreOwner: true);
        }

        public void StopFromHost()
        {
            StopInternal(StopReason.Normal, restoreOwner: true);
        }

        public void Abort()
        {
            StopInternal(StopReason.Normal, restoreOwner: true);
        }

        public void ToggleFullscreen()
        {
            if (_stopped)
                return;
            if (_isFullscreen)
                ExitFullscreen();
            else
                EnterFullscreen();
        }

        private void MuteElement(UIElement element)
        {
            _mutedElements.Add((element, element.IsHitTestVisible, element.IsEnabled));
            element.IsHitTestVisible = false;
            element.IsEnabled = false;
        }

        private void RestoreMutedElements()
        {
            foreach (var item in _mutedElements)
            {
                try
                {
                    item.Element.IsHitTestVisible = item.IsHitTestVisible;
                    item.Element.IsEnabled = item.IsEnabled;
                }
                catch
                {
                    // Элемент мог быть удалён страницей во время просмотра.
                }
            }

            _mutedElements.Clear();
        }

        private static Grid? FindPlayerSlot(Window owner, Grid root)
        {
            if (AsSlot(owner.FindName("DetailPlayerSlot")) is { } direct)
                return direct;
            if (AsSlot(root.FindName("DetailPlayerSlot")) is { } rooted)
                return rooted;

            var queue = new Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (current is FrameworkElement element && element.Name == "DetailPlayerSlot" && element is Grid grid)
                    return grid;

                if (current is Visual)
                {
                    var count = VisualTreeHelper.GetChildrenCount(current);
                    for (var i = 0; i < count; i++)
                        queue.Enqueue(VisualTreeHelper.GetChild(current, i));
                }

                foreach (var child in LogicalTreeHelper.GetChildren(current))
                {
                    if (child is DependencyObject dependency)
                        queue.Enqueue(dependency);
                }
            }

            return null;

            static Grid? AsSlot(object? value) => value is Grid grid && grid.Name == "DetailPlayerSlot" ? grid : null;
        }

        private void HookOwnerSource()
        {
            try
            {
                var source = HwndSource.FromHwnd(_hwnd);
                if (source == null)
                    return;
                source.AddHook(Owner_WndProc);
                _ownerSource = source;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PlaybackHost hook failed: " + ex.Message);
            }
        }

        private void UnhookOwnerSource()
        {
            if (_ownerSource == null)
                return;
            try
            {
                _ownerSource.RemoveHook(Owner_WndProc);
            }
            catch
            {
                // ignore
            }

            _ownerSource = null;
        }

        private IntPtr Owner_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == PlayerNative.WM_SYSCOMMAND && ((long)wParam & 0xFFF0) == PlayerNative.SC_CLOSE)
            {
                handled = true;
                var dispatcher = _owner.Dispatcher;
                if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                    {
                        if (_stopped)
                            return;
                        if (_view is PlayerWindow player)
                            player.RequestClose();
                        else
                            StopInternal(StopReason.Normal, restoreOwner: true);
                    }));
                }

                return IntPtr.Zero;
            }

            return IntPtr.Zero;
        }

        private void Owner_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_stopped)
                return;

            if (_view is PlayerWindow player)
            {
                if (player.HandleHostKey(e))
                    e.Handled = true;
                return;
            }

            if (e.Key == Key.System && e.SystemKey == Key.F4)
            {
                e.Handled = true;
                StopInternal(StopReason.Normal, restoreOwner: true);
                return;
            }

            var key = NormalizeKey(e);
            // Чужой view сам обрабатывает Esc; хост не вмешивается.
            if (key == Key.Escape)
                return;

            if (!_isFullscreen && IsTextInputFocused(Keyboard.FocusedElement))
                return;

            if (key == Key.F || key == Key.F11)
            {
                if (!e.IsRepeat)
                    ToggleFullscreen();
                e.Handled = true;
            }
        }

        private void Slot_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_stopped || !_attached || _slot == null)
                return;
            if (_slot.IsVisible)
                return;

            var dispatcher = _owner.Dispatcher;
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;
            dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (!_stopped && _slot != null && !_slot.IsVisible)
                    StopInternal(StopReason.Normal, restoreOwner: true);
            }));
        }

        private void Owner_Closing(object? sender, CancelEventArgs e)
        {
            if (!_stopped)
                StopInternal(StopReason.Normal, restoreOwner: false);
        }

        private void Owner_Closed(object? sender, EventArgs e)
        {
            if (!_stopped)
                StopInternal(StopReason.Normal, restoreOwner: false);
        }

        private void FocusView()
        {
            if (_stopped)
                return;

            if (_view is PlayerWindow player)
            {
                player.FocusPlayback();
                return;
            }

            try
            {
                _view.Focus();
                Keyboard.Focus(_view);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PlaybackHost focus failed: " + ex.Message);
            }
        }

        private void EnterFullscreen()
        {
            if (_stopped || _fullscreenApplied || _hwnd == IntPtr.Zero)
                return;

            if (!PlayerNative.GetWindowRect(_hwnd, out var currentRect) || currentRect.IsEmpty)
                return;

            var monitor = PlayerNative.MonitorFromWindow(_hwnd, PlayerNative.MONITOR_DEFAULTTONEAREST);
            var info = new PlayerNative.MONITORINFO { cbSize = Marshal.SizeOf<PlayerNative.MONITORINFO>() };
            if (monitor == IntPtr.Zero || !PlayerNative.GetMonitorInfo(monitor, ref info))
                return;

            var offscreen = IsRectOffscreen(currentRect);
            var target = offscreen
                ? new PlayerNative.RECT
                {
                    Left = currentRect.Left,
                    Top = currentRect.Top,
                    Right = currentRect.Left + info.rcMonitor.Width,
                    Bottom = currentRect.Top + info.rcMonitor.Height,
                }
                : info.rcMonitor;
            if (target.IsEmpty)
                return;

            // Сохраняем обычные границы отдельно от состояния «Развёрнуто».
            _windowedState = _owner.WindowState;
            if (_windowedState != WindowState.Normal)
                _owner.WindowState = WindowState.Normal;
            _windowedRectValid = PlayerNative.GetWindowRect(_hwnd, out _windowedRect) && !_windowedRect.IsEmpty;
            _originalStyle = PlayerNative.GetWindowLongPtr(_hwnd, PlayerNative.GWL_STYLE);
            _originalExStyle = PlayerNative.GetWindowLongPtr(_hwnd, PlayerNative.GWL_EXSTYLE);
            _ownerBoundsTouched = true;
            if (_owner is not IPlaybackShell)
                MoveViewToFullscreenLayer();

            var popupStyle = (_originalStyle.ToInt64() & ~PlayerNative.WS_OVERLAPPEDWINDOW) |
                             PlayerNative.WS_POPUP |
                             PlayerNative.WS_VISIBLE;
            PlayerNative.SetWindowLongPtr(_hwnd, PlayerNative.GWL_STYLE, new IntPtr(popupStyle));
            PlayerNative.SetWindowLongPtr(_hwnd, PlayerNative.GWL_EXSTYLE, new IntPtr(_originalExStyle.ToInt64() & ~PlayerNative.WS_EX_TOPMOST));
            PlayerNative.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                target.Left,
                target.Top,
                target.Width,
                target.Height,
                PlayerNative.SWP_FRAMECHANGED |
                PlayerNative.SWP_NOACTIVATE |
                PlayerNative.SWP_NOOWNERZORDER);

            _fullscreenApplied = true;
            _isFullscreen = true;
            if (!offscreen)
            {
                try { _owner.Activate(); } catch { /* ignore */ }
            }

            if (_view is PlayerWindow player)
                player.NotifyFullscreenChanged(true);
            else if (_view is CinemaPlayerView site)
                site.NotifyFullscreenChanged(true);
            FocusView();
        }

        private void ExitFullscreen()
        {
            if (_stopped || !_fullscreenApplied)
                return;

            RestoreOwnerBounds(_windowedState, _windowedRect, _windowedRectValid);
            _fullscreenApplied = false;
            _ownerBoundsTouched = false;
            if (_owner is not IPlaybackShell)
                MoveViewBackToInlineHost();
            _isFullscreen = false;
            if (_view is PlayerWindow player)
                player.NotifyFullscreenChanged(false);
            else if (_view is CinemaPlayerView site)
                site.NotifyFullscreenChanged(false);
            FocusView();
        }

        private void MoveViewToFullscreenLayer()
        {
            if (_root == null || _fullscreenLayer != null || _view.Parent is not Panel currentHost)
                return;

            currentHost.Children.Remove(_view);
            _fullscreenLayer = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            _fullscreenLayer.SetResourceReference(Panel.BackgroundProperty, "InkBrush");
            Panel.SetZIndex(_fullscreenLayer, 5000);
            if (_root.RowDefinitions.Count > 1)
                Grid.SetRowSpan(_fullscreenLayer, _root.RowDefinitions.Count);
            if (_root.ColumnDefinitions.Count > 1)
                Grid.SetColumnSpan(_fullscreenLayer, _root.ColumnDefinitions.Count);
            _root.Children.Add(_fullscreenLayer);
            _fullscreenLayer.Children.Add(_view);

            if (_slot != null)
            {
                foreach (UIElement child in _root.Children)
                {
                    if (ReferenceEquals(child, _fullscreenLayer))
                        continue;
                    _fullscreenMuted.Add((child, child.IsHitTestVisible, child.IsEnabled));
                    child.IsHitTestVisible = false;
                    child.IsEnabled = false;
                }
            }
        }

        private void RestoreFullscreenMuted()
        {
            foreach (var item in _fullscreenMuted)
            {
                try
                {
                    item.Element.IsHitTestVisible = item.IsHitTestVisible;
                    item.Element.IsEnabled = item.IsEnabled;
                }
                catch
                {
                    // Элемент мог быть удалён страницей во время просмотра.
                }
            }

            _fullscreenMuted.Clear();
        }

        private void MoveViewBackToInlineHost()
        {
            if (_view.Parent is Panel parent)
                parent.Children.Remove(_view);
            if (_fullscreenLayer != null)
            {
                _fullscreenLayer.Children.Clear();
                if (_fullscreenLayer.Parent is Panel rootPanel)
                    rootPanel.Children.Remove(_fullscreenLayer);
                _fullscreenLayer = null;
            }

            RestoreFullscreenMuted();

            if (_slot != null)
            {
                if (!_slot.Children.Contains(_view))
                    _slot.Children.Add(_view);
            }
            else if (_root != null)
            {
                if (!_root.Children.Contains(_view))
                    _root.Children.Add(_view);
            }

            Panel.SetZIndex(_view, 2000);
            _view.HorizontalAlignment = HorizontalAlignment.Stretch;
            _view.VerticalAlignment = VerticalAlignment.Stretch;
        }

        private void RestoreOwnerBounds(WindowState state, PlayerNative.RECT rect, bool rectValid)
        {
            if (!_ownerBoundsTouched || _hwnd == IntPtr.Zero)
                return;

            PlayerNative.SetWindowLongPtr(_hwnd, PlayerNative.GWL_STYLE, _originalStyle);
            PlayerNative.SetWindowLongPtr(_hwnd, PlayerNative.GWL_EXSTYLE, _originalExStyle);

            if (state == WindowState.Normal)
            {
                if (_owner.WindowState != WindowState.Normal)
                    _owner.WindowState = WindowState.Normal;
                PlaceOwnerWindow(rect, rectValid);
            }
            else if (state == WindowState.Maximized)
            {
                if (_owner.WindowState == WindowState.Maximized)
                    _owner.WindowState = WindowState.Normal;
                PlaceOwnerWindow(rect, rectValid);
                _owner.WindowState = WindowState.Maximized;
            }
            else if (_owner.WindowState != state)
            {
                _owner.WindowState = state;
            }
        }

        private void PlaceOwnerWindow(PlayerNative.RECT rect, bool rectValid)
        {
            if (!rectValid)
                return;

            PlayerNative.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                rect.Left,
                rect.Top,
                rect.Width,
                rect.Height,
                PlayerNative.SWP_FRAMECHANGED |
                PlayerNative.SWP_NOZORDER |
                PlayerNative.SWP_NOACTIVATE |
                PlayerNative.SWP_NOOWNERZORDER);
        }

        private static bool IsRectOffscreen(PlayerNative.RECT rect)
        {
            if (rect.IsEmpty)
                return false;

            int left = PlayerNative.GetSystemMetrics(PlayerNative.SM_XVIRTUALSCREEN);
            int top = PlayerNative.GetSystemMetrics(PlayerNative.SM_YVIRTUALSCREEN);
            int width = PlayerNative.GetSystemMetrics(PlayerNative.SM_CXVIRTUALSCREEN);
            int height = PlayerNative.GetSystemMetrics(PlayerNative.SM_CYVIRTUALSCREEN);
            if (width <= 0 || height <= 0)
                return false;

            return rect.Right <= left ||
                   rect.Left >= left + width ||
                   rect.Bottom <= top ||
                   rect.Top >= top + height;
        }

        private void RestoreOriginalFocus()
        {
            var target = _originalFocus;
            if (target is FrameworkElement element && (!element.IsLoaded || !element.IsVisible || !element.IsEnabled))
                return;
            if (target is FrameworkElement blocked && !blocked.IsHitTestVisible)
                return;

            try
            {
                if (target is UIElement ui)
                    ui.Focus();
                Keyboard.Focus(target);
                if (!ReferenceEquals(Keyboard.FocusedElement, target))
                    FocusManager.SetFocusedElement(_owner, target);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("PlaybackHost focus restore failed: " + ex.Message);
            }
        }

        private void StopInternal(StopReason reason, bool restoreOwner, Exception? error = null)
        {
            if (!_owner.Dispatcher.CheckAccess())
            {
                if (!_owner.Dispatcher.HasShutdownStarted && !_owner.Dispatcher.HasShutdownFinished)
                {
                    _owner.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                        StopInternal(reason, restoreOwner, error)));
                }

                return;
            }

            if (_stopped)
                return;
            _stopped = true;

            try { _ctRegistration.Dispose(); } catch { /* ignore */ }
            try { _owner.PreviewKeyDown -= Owner_PreviewKeyDown; } catch { /* ignore */ }
            try { _owner.Closing -= Owner_Closing; } catch { /* ignore */ }
            try { _owner.Closed -= Owner_Closed; } catch { /* ignore */ }
            try
            {
                if (_slot != null)
                    _slot.IsVisibleChanged -= Slot_IsVisibleChanged;
            }
            catch
            {
                // ignore
            }

            UnhookOwnerSource();

            if (_view is PlayerWindow player)
            {
                player.CloseRequested -= OnViewCloseRequested;
                player.ClosePlayback();
            }

            DetachViewAndRestoreInlineState();

            if (!_isPlayerView && _view is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine("PlaybackHost view dispose failed: " + ex.Message);
                }
            }

            if (restoreOwner)
            {
                if (_ownerBoundsTouched)
                    RestoreOwnerBounds(_windowedState, _windowedRect, _windowedRectValid);
                RestoreOriginalFocus();
            }

            RemoveSession(this);
            Release();

            if (error != null)
                _completion.TrySetException(error);
            else if (reason == StopReason.Canceled)
                _completion.TrySetCanceled(_ct);
            else
                _completion.TrySetResult();
        }

        private void DetachViewAndRestoreInlineState()
        {
            try
            {
                if (_view.Parent is Panel parent)
                    parent.Children.Remove(_view);
            }
            catch
            {
                // ignore
            }

            if (_fullscreenLayer != null)
            {
                try { _fullscreenLayer.Children.Clear(); } catch { /* ignore */ }
                try
                {
                    if (_fullscreenLayer.Parent is Panel rootPanel)
                        rootPanel.Children.Remove(_fullscreenLayer);
                }
                catch
                {
                    // ignore
                }

                _fullscreenLayer = null;
            }

            try
            {
                if (_slot != null)
                    _slot.Visibility = Visibility.Collapsed;
            }
            catch
            {
                // ignore
            }

            RestoreMutedElements();
            RestoreFullscreenMuted();
            _fullscreenApplied = false;
            _isFullscreen = false;
        }

        private void Release()
        {
            _attached = false;
            _slot = null;
            _root = null;
            _originalFocus = null;
            _ownerSource = null;
            _hwnd = IntPtr.Zero;
        }
    }
}
