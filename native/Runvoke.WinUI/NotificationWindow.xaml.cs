using System.Numerics;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Runvoke.WinUI.Core;
using WinRT.Interop;
using Windows.Foundation;

namespace Runvoke.WinUI;

/// <summary>
/// Transparent, top-most, non-activating notification canvas mirroring the Tauri
/// <c>NotificationWindow.vue</c> + <c>DesktopNotificationStack.vue</c>: up to three cards
/// in fixed slots (list mode) or a collapsible stack, each with its own countdown that
/// pauses on hover. Empty areas are hit-test transparent.
/// </summary>
public sealed partial class NotificationWindow : Window
{
    private const int MaxNotifications = 3;
    private const double SlotStep = 122;
    private const double Gutter = 18;
    // Same canvas as the Tauri window: 380 + gutter wide, three slots tall.
    private const double CanvasWidth = 380 + Gutter;
    private const double CanvasHeight = 132 + (MaxNotifications - 1) * SlotStep + Gutter;
    private static readonly TimeSpan DefaultDuration = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ExitDuration = TimeSpan.FromMilliseconds(360);
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(60);

    private readonly List<NotificationCard> _cards = [];
    private readonly HashSet<string> _hovered = [];
    private readonly Dictionary<string, DateTime> _recentKeys = [];
    private readonly TaskCompletionSource<bool> _readySignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _position = "bottom-right";
    private bool _stacking;
    private bool _reduceMotion;
    private bool _expanded;
    private bool _dark;
    private bool _ready;
    private bool _windowShown;
    private int _hideGeneration;
    private IDisposable? _hitTestHook;
    private IntPtr _ownerHandle;

    public bool IsReady => _ready;
    public Task ReadyTask => _readySignal.Task;

    public NotificationWindow()
    {
        InitializeComponent();
        Runvoke.WinUI.Controls.HandCursor.Attach(Root);
        Closed += (_, _) =>
        {
            _ready = false;
            _readySignal.TrySetCanceled();
            _hideGeneration++;
            foreach (var card in _cards) card.StopTimer();
            _cards.Clear();
            _hitTestHook?.Dispose();
            _hitTestHook = null;
        };
        Activated += (_, _) => NativeWindowStyles.SetNoActivate(WindowNative.GetWindowHandle(this));
    }

    public void SetOwnerHandle(IntPtr ownerHandle) => _ownerHandle = ownerHandle;

    public void Configure(string position, bool reduceMotion, bool stacking = false)
    {
        _position = NormalizePosition(position);
        _reduceMotion = reduceMotion;
        if (_stacking != stacking)
        {
            _stacking = stacking;
            _expanded = false;
        }
        if (_ready && _cards.Count > 0)
        {
            PlaceWindow();
            Layout(animate: false);
            ReconcilePause();
        }
    }

    public void SetTheme(ElementTheme theme)
    {
        if (Root.RequestedTheme != theme) Root.RequestedTheme = theme;
        _dark = theme == ElementTheme.Dark ||
            (theme == ElementTheme.Default && Application.Current.RequestedTheme == ApplicationTheme.Dark);
        foreach (var card in _cards) card.ApplyPalette(_dark);
    }

    public void Prepare(string position, bool reduceMotion, bool stacking = false)
    {
        Configure(position, reduceMotion, stacking);
        var hwnd = WindowNative.GetWindowHandle(this);
        var appWindow = GetAppWindow(hwnd);
        if (appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        appWindow.IsShownInSwitchers = false;
        NativeWindowStyles.MakeNotificationWindow(hwnd);
        NativeWindowStyles.MakeTransparentSurface(hwnd);
        _hitTestHook ??= NativeWindowStyles.InstallTransparentHitTest(hwnd, IsPointInsideCard);
        // Warm the window once so the first real notification renders immediately.
        ShowWithoutFocus();
        HideWindow();
        _ready = true;
        _readySignal.TrySetResult(true);
        DiagnosticLog.Info("Notification.Ready");
    }

    public void ShowNotification(DesktopNotification notification, bool reduceMotion, string? position = null)
    {
        if (!_ready) return;
        if (!string.IsNullOrWhiteSpace(notification.DedupeKey) && !TryRememberKey(notification.DedupeKey)) return;
        _reduceMotion = reduceMotion;
        if (!string.IsNullOrWhiteSpace(position)) _position = NormalizePosition(position);
        _hideGeneration++;

        var slot = ClaimSlot();
        var card = new NotificationCard(Guid.NewGuid().ToString("N"), notification, DefaultDuration) { Slot = slot };
        card.ApplyPalette(_dark);
        card.CloseRequested += (_, _) => Dismiss(card);
        card.Expired += (_, _) => Dismiss(card);
        card.ToggleRequested += (_, _) => ToggleExpanded();
        card.Tapped += (_, _) =>
        {
            if (IsStackActive && _cards.Count > 0 && _cards[^1] == card && !card.Closing) ToggleExpanded();
        };
        card.PointerEntered += (_, _) => { _hovered.Add(card.Id); ReconcilePause(); };
        card.PointerExited += (_, _) => { _hovered.Remove(card.Id); ReconcilePause(); };
        _cards.Add(card);
        Stage.Children.Add(card);

        PlaceWindow();
        Layout(animate: true);
        ShowWithoutFocus();
        _ = DiagnosticLog.ObserveAsync(PresentAsync(card), "Notification.Present");
    }

    private bool IsStackActive => _stacking && _cards.Count > 1;
    private bool IsStackCollapsed => IsStackActive && !_expanded;
    private bool IsTop => _position.StartsWith("top", StringComparison.Ordinal);

    private async Task PresentAsync(NotificationCard card)
    {
        // Let the off-screen starting frame render before sliding in.
        await Task.Delay(32);
        if (card.Closing || !_cards.Contains(card)) return;
        card.Rendered = true;
        card.Shown = true;
        Layout(animate: true);
        card.StartTimer();
        ReconcilePause();
    }

    private int ClaimSlot()
    {
        for (var slot = 0; slot < MaxNotifications; slot++)
            if (_cards.All(card => card.Slot != slot)) return slot;
        // All slots taken: the oldest card yields its slot immediately.
        var oldest = _cards[0];
        RemoveCard(oldest);
        return oldest.Slot;
    }

    private void Dismiss(NotificationCard card)
    {
        if (card.Closing || !_cards.Contains(card)) return;
        card.Closing = true;
        card.Shown = false;
        card.StopTimer();
        _hovered.Remove(card.Id);
        Layout(animate: true);
        var delay = _reduceMotion ? TimeSpan.Zero : ExitDuration;
        _ = DiagnosticLog.ObserveAsync(RemoveAfterAsync(card, delay), "Notification.Remove");
    }

    private async Task RemoveAfterAsync(NotificationCard card, TimeSpan delay)
    {
        if (delay > TimeSpan.Zero) await Task.Delay(delay);
        if (!_ready) return;
        RemoveCard(card);
        if (_cards.Count <= 1) _expanded = false;
        if (_cards.Count == 0)
        {
            var generation = ++_hideGeneration;
            await Task.Delay(20);
            if (_ready && generation == _hideGeneration && _cards.Count == 0) HideWindow();
            return;
        }
        Layout(animate: true);
        ReconcilePause();
    }

    private void RemoveCard(NotificationCard card)
    {
        card.StopTimer();
        _cards.Remove(card);
        _hovered.Remove(card.Id);
        Stage.Children.Remove(card);
    }

    private void ToggleExpanded()
    {
        if (!IsStackActive) return;
        _expanded = !_expanded;
        Layout(animate: true);
        ReconcilePause();
    }

    private void ReconcilePause()
    {
        var collapsed = IsStackCollapsed;
        var pauseAll = collapsed && _hovered.Count > 0;
        foreach (var card in _cards)
            card.SetPaused(pauseAll || (!collapsed && _hovered.Contains(card.Id)));
    }

    /// <summary>Applies the Tauri stack geometry: fixed slots in list mode; in stack mode
    /// depth-based offset/scale/opacity when collapsed and 122px steps when expanded.</summary>
    private void Layout(bool animate)
    {
        var count = _cards.Count;
        var stackActive = IsStackActive;
        var collapsed = IsStackCollapsed;
        var top = IsTop;
        var direction = top ? 1 : -1;
        var left = _position.EndsWith("left", StringComparison.Ordinal)
            ? 10 + Gutter
            : _position.EndsWith("center", StringComparison.Ordinal) ? 10 + Gutter / 2 : 10;

        for (var index = 0; index < count; index++)
        {
            var card = _cards[index];
            var isFront = index == count - 1;
            var offset = _stacking ? 0 : card.Slot * SlotStep;
            var y = top
                ? 8 + Gutter + offset
                : CanvasHeight - 10 - Gutter - offset - NotificationCard.CardHeight;
            Canvas.SetLeft(card, left);
            Canvas.SetTop(card, y);
            Canvas.SetZIndex(card, index + 1);
            card.CenterPoint = new Vector3((float)(NotificationCard.CardWidth / 2), top ? 0 : (float)NotificationCard.CardHeight, 0);

            double translateX = 0, translateY = 0, scale = 1, opacity = 1;
            if (!card.Shown)
            {
                (translateX, translateY) = HiddenOffset();
                opacity = 0;
            }
            else if (collapsed)
            {
                var depth = count - index - 1;
                translateY = direction * depth * 8;
                scale = 1 - depth * 0.035;
                opacity = 1 - depth * 0.12;
            }
            else if (stackActive)
            {
                translateY = direction * index * SlotStep;
            }

            // Reduced motion keeps the final geometry but drops every transition.
            var useTransitions = animate && !_reduceMotion && card.Rendered;
            var motion = TimeSpan.FromMilliseconds(collapsed ? 280 : 360);
            card.TranslationTransition = useTransitions ? new Vector3Transition { Duration = motion } : null;
            card.ScaleTransition = useTransitions ? new Vector3Transition { Duration = motion } : null;
            card.OpacityTransition = useTransitions ? new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) } : null;
            card.Translation = new Vector3((float)translateX, (float)translateY, 0);
            card.Scale = new Vector3((float)scale, (float)scale, 1);
            card.Opacity = opacity;
            card.IsHitTestVisible = card.Shown && !card.Closing && (!collapsed || isFront);
            card.SetStackToggle(stackActive && isFront, _expanded);
            card.HitBounds = new Rect(left + translateX, y + translateY, NotificationCard.CardWidth, NotificationCard.CardHeight);
        }
    }

    private (double X, double Y) HiddenOffset() => _position switch
    {
        "top-center" => (0, -(NotificationCard.CardHeight + 26)),
        "bottom-center" => (0, NotificationCard.CardHeight + 28),
        "top-left" or "bottom-left" => (-(NotificationCard.CardWidth + 28), 0),
        _ => (NotificationCard.CardWidth + 28, 0),
    };

    private bool IsPointInsideCard(int x, int y)
    {
        var scale = Root.XamlRoot?.RasterizationScale ?? 1;
        var point = new Point(x / scale, y / scale);
        return _cards.Any(card => card.IsHitTestVisible && card.HitBounds.Contains(point));
    }

    private bool TryRememberKey(string key)
    {
        var now = DateTime.UtcNow;
        foreach (var stale in _recentKeys.Where(pair => now - pair.Value > DedupeWindow).Select(pair => pair.Key).ToList())
            _recentKeys.Remove(stale);
        if (_recentKeys.ContainsKey(key)) return false;
        _recentKeys[key] = now;
        return true;
    }

    private void PlaceWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        NativeWindowStyles.PlaceInWorkArea(hwnd, CanvasWidth, CanvasHeight, _position, _ownerHandle);
    }

    private void ShowWithoutFocus()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        NativeWindowStyles.MakeNotificationWindow(hwnd);
        if (!_windowShown || !GetAppWindow(hwnd).IsVisible)
        {
            // Position before showing: the WinUI default placement (centered, 1280x745)
            // otherwise flashes on screen for a frame before the canvas moves to its corner.
            PlaceWindow();
            if (!GetAppWindow(hwnd).IsVisible) GetAppWindow(hwnd).Show();
        }
        _windowShown = true;
        DiagnosticLog.Info("Notification.Show", $"position={_position}; cards={_cards.Count}; stacking={_stacking}");
        PlaceWindow();
        NativeWindowStyles.SetNoActivate(hwnd);
    }

    private void HideWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        GetAppWindow(hwnd).Hide();
        DiagnosticLog.Info("Notification.Hide");
    }

    private static AppWindow GetAppWindow(IntPtr hwnd) =>
        AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));

    private static string NormalizePosition(string? position) => position switch
    {
        "top-left" or "top-center" or "top-right" or "bottom-left" or "bottom-center" or "bottom-right" => position,
        _ => "bottom-right",
    };
}
