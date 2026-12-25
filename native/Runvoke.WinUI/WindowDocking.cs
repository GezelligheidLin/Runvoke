using System.Drawing;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Runvoke.WinUI;

internal sealed partial class WindowDocking : IDisposable
{
    private enum Side { Left, Right }

    private const int SnapDistance = 14;
    private const int DetachDistance = 36;
    private const int MinimumDockWidth = 240;
    private const int MinimumVisibleWidth = 96;
    private const int MinimumVisibleHeight = 48;

    private readonly MainWindow _main;
    private readonly AppWindow _mainWindow;
    private readonly AppWindow _window;
    private readonly IntPtr _mainHandle;
    private readonly IntPtr _handle;
    private readonly SubclassProc _subclass;
    private readonly DispatcherQueueTimer _frameTimer;
    private Side? _docked;
    private Side? _resumeDock;
    private Side? _dragPreview;
    private Side? _draggedFrom;
    private Rectangle _floatingFrame;
    private double _floatingScale;
    private double _dockWidth;
    private Rectangle _dragStartFrame;
    private Rectangle? _lastDragFrame;
    private Rectangle? _dragFreeFrame;
    private Point _dragStartPointer;
    private long _dragDetachedAt;
    private bool _wasSized;
    private bool _interacting;
    private bool _mainInteracting;
    private bool _placing;
    private bool _hiddenWithMain;
    private bool _opened;
    private bool _disposed;

    internal WindowDocking(MainWindow main, AppWindow mainWindow, Window companion, AppWindow window)
    {
        _main = main;
        _mainWindow = mainWindow;
        _window = window;
        _mainHandle = WindowNative.GetWindowHandle(main);
        _handle = WindowNative.GetWindowHandle(companion);
        SetNativeOwner();
        _window.IsShownInSwitchers = false;
        if (_window.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMinimizable = false;
            presenter.IsMaximizable = false;
        }
        _frameTimer = _main.DispatcherQueue.CreateTimer();
        _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
        _frameTimer.IsRepeating = true;
        _frameTimer.Tick += AnimationTick;
        _subclass = WindowProc;
        if (!SetWindowSubclass(_handle, _subclass, SubclassId, UIntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        _mainWindow.Changed += MainChanged;
        _main.Activated += MainActivated;
        _window.Changed += CompanionChanged;
    }

    internal void PrepareToShow()
    {
        if (_opened) return;
        _opened = true;
        var mainFrame = GetFrame(_mainHandle);
        var scale = GetScale(_mainHandle);
        var area = GetWorkArea(mainFrame, out _);
        if (area.IsEmpty) return;
        var width = Math.Max(Pixels(MinimumDockWidth, scale), (int)Math.Round(mainFrame.Width * 0.32));
        var height = Pixels(440, scale);
        var gap = Pixels(28, scale);
        var x = mainFrame.Right + gap + width <= area.Right ? mainFrame.Right + gap : area.Right - width - gap;
        Place(ConstrainToArea(new Rectangle(x, mainFrame.Top + gap, width, height), area));
    }

    internal void SetTheme(bool dark) => MainWindow.ApplyTitleBarTheme(_window, dark);

    internal bool ThemeOriginAtLeft => _docked != Side.Left;
    internal AppWindow AppWindow => _window;

    internal void SetMainInteraction(bool interacting) => _mainInteracting = interacting;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelTransition();
        _frameTimer.Tick -= AnimationTick;
        _mainWindow.Changed -= MainChanged;
        _main.Activated -= MainActivated;
        _window.Changed -= CompanionChanged;
        RemoveWindowSubclass(_handle, _subclass, SubclassId);
        if (_previewHandle != IntPtr.Zero) DestroyWindow(_previewHandle);
    }

    private void MainChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange || args.DidSizeChange || args.DidVisibilityChange || args.DidPresenterChange)
            Synchronize();
    }

    private void MainActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != WindowActivationState.Deactivated) Synchronize();
    }

    private void Synchronize()
    {
        if (_disposed || !_opened || _placing) return;
        if (!IsWindowVisible(_mainHandle) || IsIconic(_mainHandle))
        {
            if (!_hiddenWithMain)
            {
                _hiddenWithMain = true;
                ShowWindow(_handle, SwHide);
                if (_transition is { } transition) CompleteTransition(transition);
            }
            return;
        }
        if (_hiddenWithMain)
        {
            _hiddenWithMain = false;
            ShowWindow(_handle, SwShowNoActivate);
        }
        if (_interacting) return;

        if (_docked is { } side)
        {
            if (IsNormal(_mainHandle) && DockFrame(side, _dockWidth) is { } frame)
            {
                var animate = !_mainInteracting && (_transition.HasValue || GetFrame(_handle).Size != frame.Size);
                MoveTo(frame, animate);
                return;
            }
            _docked = null;
            _resumeDock = side;
            RestoreFloatingFrame();
        }
        else if (_resumeDock is { } paused && IsNormal(_mainHandle) && IsNormal(_handle) &&
            DockFrame(paused, _dockWidth) is { } target)
        {
            _resumeDock = null;
            _docked = paused;
            MoveTo(target, animate: true);
        }
    }

    private void CompanionChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (_placing || _interacting || _hiddenWithMain || _transition.HasValue) return;
        if (_resumeDock.HasValue && (args.DidSizeChange || args.DidPositionChange) &&
            GetFrame(_handle) != _floatingFrame)
        {
            _resumeDock = null;
        }
    }

    private void BeginInteraction()
    {
        _interacting = true;
        CancelTransition();
        _wasSized = false;
        _dragStartFrame = GetFrame(_handle);
        _lastDragFrame = null;
        _dragFreeFrame = null;
        GetCursorPos(out _dragStartPointer);
    }

    private Rectangle MoveDuringInteraction(Rectangle proposed)
    {
        var scale = GetScale(_handle);
        if (_docked is { } docked)
        {
            GetCursorPos(out var pointer);
            if (Math.Max(Math.Abs(pointer.X - _dragStartPointer.X), Math.Abs(pointer.Y - _dragStartPointer.Y)) <
                Pixels(DetachDistance, scale))
                return GetFrame(_handle);

            _draggedFrom = docked;
            _dragDetachedAt = CanAnimate ? Stopwatch.GetTimestamp() : 0;
            _docked = null;
        }
        _resumeDock = null;
        if (_draggedFrom.HasValue)
        {
            GetCursorPos(out var pointer);
            var width = Pixels(_floatingFrame.Width / _floatingScale, scale);
            var height = Pixels(_floatingFrame.Height / _floatingScale, scale);
            var horizontalGrip = Math.Clamp((double)(_dragStartPointer.X - _dragStartFrame.Left) / _dragStartFrame.Width, 0, 1);
            var verticalGrip = Math.Clamp(_dragStartPointer.Y - _dragStartFrame.Top, 0, Pixels(32, scale));
            Rectangle AtPointer(int w, int h) =>
                new(pointer.X - (int)(w * horizontalGrip), pointer.Y - verticalGrip, w, h);
            _dragFreeFrame = AtPointer(width, height);
            var progress = EaseProgress(_dragDetachedAt);
            proposed = AtPointer(Interpolate(_dragStartFrame.Width, width, progress),
                Interpolate(_dragStartFrame.Height, height, progress));
        }

        _lastDragFrame = proposed;
        var candidate = FindCandidate(proposed, scale);
        _dragPreview = candidate?.Side;
        SetPreview(candidate?.Frame);
        return proposed;
    }

    private Rectangle ResizeDuringInteraction(Rectangle proposed)
    {
        _wasSized = true;
        _resumeDock = null;
        if (_docked is not { } side) return proposed;
        var width = proposed.Width / GetScale(_handle);
        return DockFrame(side, Math.Max(MinimumDockWidth, width), clampWidth: true) ?? GetFrame(_handle);
    }

    private void EndInteraction()
    {
        _interacting = false;
        SetPreview(null);
        var frame = GetFrame(_handle);
        if (_docked.HasValue && _wasSized)
        {
            _dockWidth = frame.Width / GetScale(_handle);
        }
        else if (IsNormal(_handle))
        {
            // Escape restores the starting frame of the native move loop.
            if (frame == _dragStartFrame && _lastDragFrame != frame)
                _docked ??= _draggedFrom;
            else if (_dragPreview.HasValue && FindCandidate(frame, GetScale(_handle)) is { } candidate)
            {
                RememberFloatingFrame(frame);
                _dockWidth = Math.Max(MinimumDockWidth, frame.Width / _floatingScale);
                _docked = candidate.Side;
                MoveTo(candidate.Frame, animate: true);
            }
            else if (_dragFreeFrame is { } floating)
            {
                MoveTo(floating, animate: true);
            }
        }
        _dragPreview = null;
        _draggedFrom = null;
        Synchronize();
    }

    private (Side Side, Rectangle Frame)? FindCandidate(Rectangle moving, double scale)
    {
        if (!IsNormal(_mainHandle)) return null;
        var main = GetFrame(_mainHandle);
        var overlap = Math.Min(main.Bottom, moving.Bottom) - Math.Max(main.Top, moving.Top);
        if (overlap < Math.Min(main.Height, moving.Height) / 3) return null;
        var leftGap = Math.Abs(moving.Right - main.Left);
        var rightGap = Math.Abs(moving.Left - main.Right);
        var side = leftGap < rightGap ? Side.Left : Side.Right;
        if (Math.Min(leftGap, rightGap) > Pixels(SnapDistance, scale)) return null;
        var docked = DockFrame(side, Math.Max(MinimumDockWidth, moving.Width / scale));
        return docked.HasValue ? (side, docked.Value) : null;
    }

    private Rectangle? DockFrame(Side side, double widthDip, bool clampWidth = false)
    {
        var main = GetFrame(_mainHandle);
        var edge = side == Side.Left ? main.Left : main.Right;
        Rectangle FrameAtEdge(int width) => new(side == Side.Left ? edge - width : edge, main.Top, width, main.Height);

        // Select the monitor by where the companion would land. The seam itself can
        // lie in a gap or on the other monitor while most of the companion is visible.
        var estimate = FrameAtEdge(Pixels(widthDip, GetScale(_mainHandle)));
        var area = GetWorkArea(estimate, out var scale, nearest: false);
        if (area.IsEmpty) return null;
        var width = Pixels(widthDip, scale);
        if (clampWidth)
        {
            var available = side == Side.Left ? edge - area.Left : area.Right - edge;
            width = Math.Min(width, Math.Max(Pixels(_dockWidth, scale), available));
        }

        var frame = FrameAtEdge(width);
        var visible = Rectangle.Intersect(frame, area);
        return visible.Width >= Pixels(MinimumVisibleWidth, scale) &&
            visible.Height >= Pixels(MinimumVisibleHeight, scale) ? frame : null;
    }

    private void RememberFloatingFrame(Rectangle frame)
    {
        _floatingFrame = frame;
        _floatingScale = GetScale(_handle);
    }

    private void RestoreFloatingFrame()
    {
        var frame = _floatingFrame;
        var area = GetWorkArea(frame, out var scale);
        if (area.IsEmpty) return;
        frame.Width = Pixels(frame.Width / _floatingScale, scale);
        frame.Height = Pixels(frame.Height / _floatingScale, scale);
        MoveTo(ConstrainToArea(frame, area), animate: true, rememberFloating: true);
    }

    private static Rectangle ConstrainToArea(Rectangle frame, Rectangle area)
    {
        var width = Math.Min(frame.Width, area.Width);
        var height = Math.Min(frame.Height, area.Height);
        return new Rectangle(Math.Clamp(frame.Left, area.Left, area.Right - width),
            Math.Clamp(frame.Top, area.Top, area.Bottom - height), width, height);
    }

    private static bool IsNormal(IntPtr handle) => IsWindowVisible(handle) && !IsZoomed(handle) && !IsIconic(handle);

    private static int Pixels(double dip, double scale) => (int)Math.Round(dip * scale);
}
