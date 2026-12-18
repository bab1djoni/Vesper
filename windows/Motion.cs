using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Vesper;

internal static class Motion
{
    public const double HoverMs = 150;
    public const double FocusMs = 150;
    public const double ToggleMs = 160;
    public const double PosterMs = 220;
    public const double SectionMs = 210;
    public const double SectionShift = 10;
    public const double GridMs = 190;
    public const double GridShift = 8;
    public const double DetailOpenOverlayMs = 180;
    public const double DetailOpenCardMs = 210;
    public const double DetailCloseMs = 170;
    public const double DetailShift = 12;
    private const int MaxPosterReveals = 24;

    private static readonly CubicEase EaseOut = CreateEaseOut();
    private static readonly object PosterWindowGate = new();
    private static long _posterWindowStart;
    private static int _posterWindowCount;
    private static bool _hooksRegistered;
    private static readonly ConditionalWeakTable<Button, CardParts> Cards = new();

    private sealed class CardParts
    {
        public bool Prepared;
        public FrameworkElement? Poster;
        public UIElement? HoverShade;
        public UIElement? FocusRing;
    }

    public static bool Enabled => SystemParameters.ClientAreaAnimation;

    private static CubicEase CreateEaseOut()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static DoubleAnimation Make(double from, double to, double ms)
    {
        return new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = EaseOut,
            FillBehavior = FillBehavior.HoldEnd,
        };
    }

    private static void SnapOpacity(UIElement? target, double value)
    {
        if (target is null)
            return;
        target.BeginAnimation(UIElement.OpacityProperty, null);
        target.Opacity = value;
    }

    private static void FadeTo(UIElement? target, double value, double ms)
    {
        if (target is null)
            return;
        if (!Enabled)
        {
            SnapOpacity(target, value);
            return;
        }

        var from = target.Opacity;
        if (Math.Abs(from - value) < 0.001)
        {
            // A fast enter/leave can reverse before the first animation frame.
            SnapOpacity(target, value);
            return;
        }

        target.BeginAnimation(UIElement.OpacityProperty, Make(from, value, ms), HandoffBehavior.SnapshotAndReplace);
    }

    private static TranslateTransform EnsureTranslate(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
            return existing;
        var created = new TranslateTransform();
        element.RenderTransform = created;
        return created;
    }

    private static ScaleTransform EnsureScale(UIElement element)
    {
        if (element.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            return existing;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        var created = new ScaleTransform(1, 1);
        element.RenderTransform = created;
        return created;
    }

    public static void RevealWithShift(UIElement element, double shift, double ms)
    {
        var transform = EnsureTranslate(element);
        if (!Enabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
            return;
        }

        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;
        element.BeginAnimation(UIElement.OpacityProperty, Make(0, 1, ms), HandoffBehavior.SnapshotAndReplace);

        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.Y = 0;
        transform.BeginAnimation(TranslateTransform.YProperty, Make(shift, 0, ms), HandoffBehavior.SnapshotAndReplace);
    }

    public static void ResetPoster(UIElement image)
    {
        image.BeginAnimation(UIElement.OpacityProperty, null);
        image.Opacity = 0;
        if (image.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
    }

    public static void RevealPoster(UIElement image)
    {
        var scale = EnsureScale(image);
        if (!TryBeginPosterReveal())
        {
            SnapOpacity(image, 1);
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.ScaleX = 1;
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleY = 1;
            return;
        }

        image.BeginAnimation(UIElement.OpacityProperty, null);
        image.Opacity = 1;
        image.BeginAnimation(UIElement.OpacityProperty, Make(0, 1, PosterMs), HandoffBehavior.SnapshotAndReplace);

        const double fromScale = 1.018;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.ScaleX = 1;
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        scale.ScaleY = 1;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Make(fromScale, 1, PosterMs), HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Make(fromScale, 1, PosterMs), HandoffBehavior.SnapshotAndReplace);
    }

    private static bool TryBeginPosterReveal()
    {
        if (!Enabled)
            return false;
        var now = Environment.TickCount64;
        lock (PosterWindowGate)
        {
            if (now - _posterWindowStart >= (long)PosterMs)
            {
                _posterWindowStart = now;
                _posterWindowCount = 0;
            }
            if (_posterWindowCount >= MaxPosterReveals)
                return false;
            _posterWindowCount++;
            return true;
        }
    }

    public static void PlayDetailOpen(UIElement overlay, FrameworkElement card, bool continueFromCurrent)
    {
        if (!Enabled)
        {
            overlay.BeginAnimation(UIElement.OpacityProperty, null);
            overlay.Opacity = 1;
            ResetCardTranslate(card);
            return;
        }

        double fromOpacity;
        double fromY;
        TranslateTransform transform;
        if (continueFromCurrent)
        {
            fromOpacity = Math.Clamp(overlay.Opacity, 0d, 1d);
            transform = EnsureTranslate(card);
            fromY = double.IsNaN(transform.Y) ? 0 : Math.Clamp(transform.Y, 0d, DetailShift);
        }
        else
        {
            fromOpacity = 0;
            fromY = DetailShift;
            transform = new TranslateTransform(0, DetailShift);
            card.RenderTransform = transform;
        }

        overlay.BeginAnimation(UIElement.OpacityProperty, null);
        overlay.Opacity = 1;
        overlay.BeginAnimation(UIElement.OpacityProperty, Make(fromOpacity, 1, DetailOpenOverlayMs), HandoffBehavior.SnapshotAndReplace);

        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.Y = 0;
        transform.BeginAnimation(TranslateTransform.YProperty, Make(fromY, 0, DetailOpenCardMs), HandoffBehavior.SnapshotAndReplace);
    }

    public static bool PlayDetailClose(UIElement overlay, FrameworkElement card, Action completed)
    {
        if (!Enabled)
        {
            overlay.BeginAnimation(UIElement.OpacityProperty, null);
            overlay.Opacity = 1;
            ResetCardTranslate(card);
            return false;
        }

        var fromOpacity = Math.Clamp(overlay.Opacity, 0d, 1d);
        var transform = EnsureTranslate(card);
        var fromY = double.IsNaN(transform.Y) ? 0 : Math.Max(0, transform.Y);

        overlay.BeginAnimation(UIElement.OpacityProperty, null);
        overlay.Opacity = 1;
        var fade = Make(fromOpacity, 0, DetailCloseMs);
        fade.Completed += (_, _) => completed();
        overlay.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);

        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.Y = 0;
        transform.BeginAnimation(TranslateTransform.YProperty, Make(fromY, fromY + 8, DetailCloseMs), HandoffBehavior.SnapshotAndReplace);
        return true;
    }

    private static void ResetCardTranslate(FrameworkElement card)
    {
        if (card.RenderTransform is TranslateTransform transform)
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        }
    }

    public static void EnsureHooks()
    {
        if (_hooksRegistered)
            return;
        _hooksRegistered = true;

        EventManager.RegisterClassHandler(typeof(Control), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnControlLoaded));
        EventManager.RegisterClassHandler(typeof(Control), Mouse.MouseEnterEvent,
            new MouseEventHandler(OnControlMouseEnter));
        EventManager.RegisterClassHandler(typeof(Control), Mouse.MouseLeaveEvent,
            new MouseEventHandler(OnControlMouseLeave));
        EventManager.RegisterClassHandler(typeof(Control), Keyboard.GotKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnControlGotKeyboardFocus));
        EventManager.RegisterClassHandler(typeof(Control), Keyboard.LostKeyboardFocusEvent,
            new KeyboardFocusChangedEventHandler(OnControlLostKeyboardFocus));
        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.CheckedEvent,
            new RoutedEventHandler(OnToggleChanged));
        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.UncheckedEvent,
            new RoutedEventHandler(OnToggleChanged));
        EventManager.RegisterClassHandler(typeof(ToggleButton), ToggleButton.IndeterminateEvent,
            new RoutedEventHandler(OnToggleChanged));
    }

    private static void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Control control)
            return;

        if (control is ToggleButton toggle)
            UpdateToggleState(toggle, animate: false);

        if (control is Button button && IsCardButton(button))
            PrepareCard(button);

        var hover = GetPart(control, "MotionHover");
        if (hover is not null)
            SnapOpacity(hover, control.IsEnabled && control.IsMouseOver ? 1 : 0);
        var focus = GetFocusPart(control);
        if (focus is not null)
            SnapOpacity(focus, control.IsKeyboardFocusWithin ? 1 : 0);
    }

    private static void OnControlMouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Control control && control.IsEnabled)
            SetControlHover(control, true, animate: true);
    }

    private static void OnControlMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Control control)
            SetControlHover(control, false, animate: true);
    }

    private static void SetControlHover(Control control, bool hovered, bool animate)
    {
        var part = GetPart(control, "MotionHover");
        if (part is not null)
        {
            if (animate)
                FadeTo(part, hovered ? 1 : 0, HoverMs);
            else
                SnapOpacity(part, hovered ? 1 : 0);
            return;
        }

        if (control is Button button && IsCardButton(button))
        {
            var parts = PrepareCard(button);
            if (parts.Poster is { } poster)
            {
                var scale = EnsureScale(poster);
                var from = scale.ScaleX;
                var to = hovered && Enabled ? 1.015 : 1;
                scale.ScaleX = scale.ScaleY = to;
                var zoom = animate && Enabled ? Make(from, to, 180) : null;
                if (zoom != null) zoom.FillBehavior = FillBehavior.Stop;
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
            }
            if (parts.HoverShade is null)
                return;
            parts.HoverShade.SetValue(UIElement.VisibilityProperty, Visibility.Visible);
            if (animate)
                FadeTo(parts.HoverShade, hovered ? 1 : 0, HoverMs);
            else
                SnapOpacity(parts.HoverShade, hovered ? 1 : 0);
        }
    }

    private static void OnControlGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Control control && control.IsKeyboardFocusWithin)
            SetControlFocus(control, true, animate: true);
    }

    private static void OnControlLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is Control control && !control.IsKeyboardFocusWithin)
            SetControlFocus(control, false, animate: true);
    }

    private static void SetControlFocus(Control control, bool focused, bool animate)
    {
        var part = GetFocusPart(control);
        if (part is not null)
        {
            if (animate)
                FadeTo(part, focused ? 1 : 0, FocusMs);
            else
                SnapOpacity(part, focused ? 1 : 0);
            return;
        }

        if (control is Button button && IsCardButton(button))
        {
            var parts = PrepareCard(button);
            if (parts.FocusRing is null)
                return;
            parts.FocusRing.SetValue(UIElement.VisibilityProperty, Visibility.Visible);
            if (animate)
                FadeTo(parts.FocusRing, focused ? 1 : 0, FocusMs);
            else
                SnapOpacity(parts.FocusRing, focused ? 1 : 0);
        }
    }

    private static void OnToggleChanged(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton toggle)
            UpdateToggleState(toggle, animate: true);
    }

    private static void UpdateToggleState(ToggleButton toggle, bool animate)
    {
        var state = toggle.IsChecked;
        ApplyTogglePart(toggle, "MotionSelected", state == true ? 1 : 0, animate);
        ApplyTogglePart(toggle, "MotionExcluded", state is null ? 1 : 0, animate);
        ApplyTogglePart(toggle, "Accent", state == true ? 1 : 0, animate);
        ApplyTogglePart(toggle, "Underline", state == true ? 1 : 0, animate);
        ApplyTogglePart(toggle, "CheckMark", state == true ? 1 : 0, animate);
        ApplyTogglePart(toggle, "CrossMark", state is null ? 1 : 0, animate);
    }

    private static void ApplyTogglePart(Control control, string name, double target, bool animate)
    {
        var part = GetPart(control, name);
        if (part is null)
            return;
        if (animate)
            FadeTo(part, target, ToggleMs);
        else
            SnapOpacity(part, target);
    }

    private static FrameworkElement? GetFocusPart(Control control)
    {
        return GetPart(control, "MotionFocus") ?? GetPart(control, "FocusRing");
    }

    private static FrameworkElement? GetPart(Control control, string name)
    {
        try
        {
            var template = control.Template;
            return template?.FindName(name, control) as FrameworkElement;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsCardButton(Button button)
    {
        return string.Equals(button.Name, "CardButton", StringComparison.Ordinal);
    }

    private static CardParts PrepareCard(Button card)
    {
        var parts = Cards.GetOrCreateValue(card);
        if (parts.Prepared)
            return parts;

        parts.Poster = FindNamed<FrameworkElement>(card, "PosterBox");
        parts.HoverShade = FindNamed<FrameworkElement>(card, "HoverShade");
        parts.FocusRing = FindNamed<FrameworkElement>(card, "FocusRing");
        if (parts.HoverShade is not null)
        {
            parts.HoverShade.SetValue(UIElement.VisibilityProperty, Visibility.Visible);
            SnapOpacity(parts.HoverShade, card.IsMouseOver ? 1 : 0);
        }
        if (parts.FocusRing is not null)
        {
            parts.FocusRing.SetValue(UIElement.VisibilityProperty, Visibility.Visible);
            SnapOpacity(parts.FocusRing, card.IsKeyboardFocusWithin ? 1 : 0);
        }
        parts.Prepared = parts.HoverShade is not null || parts.FocusRing is not null;
        return parts;
    }

    private static T? FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && string.Equals(match.Name, name, StringComparison.Ordinal))
            return match;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindNamed<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null)
                return found;
        }
        return null;
    }
}

public partial class MainWindow
{
    private bool _detailClosing;
    private bool _detailOpenContinues;
    private int _detailMotionVersion;
    private bool _suppressGridReveal;

    private void InitializeMotion()
    {
        Motion.EnsureHooks();
        ScrollMotion.Attach(MainScroll);
        ScrollMotion.Attach(DetailScroll);
        BrowseToolbar.IsVisibleChanged += BrowseToolbar_MotionIsVisibleChanged;
        PreviewMouseDown += MainWindow_MotionPreviewMouseDown;
        Closed += (_, _) =>
        {
            _detailMotionVersion++;
            _detailClosing = false;
        };
    }

    private void BrowseToolbar_MotionIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_isClosing)
            return;
        if (BrowseToolbar.Visibility != Visibility.Collapsed)
            return;
        if (!string.Equals(_currentSection, "favorites", StringComparison.Ordinal))
            return;
        if (SectionView.Visibility != Visibility.Visible)
            return;
        Motion.RevealWithShift(SectionView, Motion.SectionShift, Motion.SectionMs);
    }

    private void MainWindow_MotionPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.XButton1 || _isClosing)
            return;
        if (DetailOverlay.Visibility != Visibility.Visible || _detailClosing)
            return;
        CloseDetail();
        e.Handled = true;
    }

    private void BeginDetailCloseMotion()
    {
        if (DetailOverlay.Visibility != Visibility.Visible || _detailClosing)
            return;

        _detailClosing = true;
        var version = ++_detailMotionVersion;
        _detailOpenVersion++;
        CancelDetailOperations();
        CancelDetailGalleryLoad();

        DetailOverlay.IsHitTestVisible = false;
        ShellGrid.IsEnabled = true;
        _detailFilm = null;

        var preferred = _detailReturnFocus;
        _detailReturnFocus = null;
        if (_currentSection == "favorites")
        {
            ShowFavoritesSection();
            _ = Dispatcher.BeginInvoke(new Action(FocusAfterFavoritesChange), DispatcherPriority.Input);
        }
        else
        {
            _ = Dispatcher.BeginInvoke(new Action(() => RestoreFocusAfterDetail(preferred)), DispatcherPriority.Input);
        }

        if (!Motion.PlayDetailClose(DetailOverlay, DetailCard, () => FinishDetailClose(version)))
            FinishDetailClose(version);
    }

    private void FinishDetailClose(int version)
    {
        if (version != _detailMotionVersion || !_detailClosing)
            return;

        _detailClosing = false;
        DetailOverlay.Visibility = Visibility.Collapsed;
        DetailOverlay.IsHitTestVisible = true;
        DetailOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        DetailOverlay.Opacity = 1;
        if (DetailCard.RenderTransform is TranslateTransform transform)
            transform.BeginAnimation(TranslateTransform.YProperty, null);
        DetailCard.RenderTransform = Transform.Identity;

        _onlineOptions.Clear();
        _filteredOnline = Array.Empty<StreamOption>();
        _onlineRows.Clear();
        _torrentRows.Clear();
        DetailPoster.SourceUrl = string.Empty;
        DetailBackdrop.SourceUrl = string.Empty;
        DetailBackdropAmbient.SourceUrl = string.Empty;
        ResetDetailGallery();
    }

    private void CancelDetailCloseMotion()
    {
        _detailMotionVersion++;
        _detailClosing = false;
        DetailOverlay.IsHitTestVisible = true;
    }
}
