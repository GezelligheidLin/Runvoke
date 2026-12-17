using System.Drawing;

namespace Runvoke.WinUI;

internal sealed partial class WindowDocking
{
    private const uint WmMoving = 0x0216;
    private const uint WmSizing = 0x0214;
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmSysCommand = 0x0112;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmSettingChange = 0x001A;
    private const int ScMinimize = 0xF020;
    private const int ScMaximize = 0xF030;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int HtBorder = 18;
    private const int DwmExtendedFrameBounds = 9;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const int GwlpHwndParent = -8;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private static readonly UIntPtr SubclassId = new(0x5256444B);
    private IntPtr _previewHandle;
    private Rectangle? _previewFrame;

    private void SetNativeOwner()
    {
        // GWLP_HWNDPARENT assigns the owner of a top-level HWND while preserving its screen coordinates.
        var previous = SetWindowLongPtr(_handle, GwlpHwndParent, _mainHandle);
        var error = Marshal.GetLastWin32Error();
        if (previous == IntPtr.Zero && error != 0) throw new Win32Exception(error);
    }

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        try
        {
            switch (message)
            {
                case WmEnterSizeMove:
                    BeginInteraction();
                    break;
                case WmMoving when _interacting:
                case WmSizing when _interacting:
                    var insets = GetFrameInsets(_handle, out _);
                    var proposed = insets.VisibleFrame(Marshal.PtrToStructure<NativeRect>(lParam).ToRectangle());
                    var result = message == WmMoving ? MoveDuringInteraction(proposed) : ResizeDuringInteraction(proposed);
                    Marshal.StructureToPtr(new NativeRect(insets.WindowRect(result)), lParam, false);
                    return new IntPtr(1);
                case WmExitSizeMove:
                    EndInteraction();
                    break;
                case WmNcHitTest when _docked is { } side:
                    var hit = DefSubclassProc(hwnd, message, wParam, lParam);
                    var edge = hit.ToInt32();
                    if (edge < HtLeft || edge > HtBottomRight) return hit;
                    if (side == Side.Left && edge is HtLeft or HtTopLeft or HtBottomLeft) return new IntPtr(HtLeft);
                    if (side == Side.Right && edge is HtRight or HtTopRight or HtBottomRight) return new IntPtr(HtRight);
                    return new IntPtr(HtBorder);
                case WmSysCommand when (wParam.ToInt64() & 0xFFF0) is ScMaximize or ScMinimize:
                    return IntPtr.Zero;
                case WmDisplayChange:
                case WmSettingChange:
                    _main.DispatcherQueue.TryEnqueue(Synchronize);
                    break;
            }
        }
        catch (Exception error)
        {
            Core.DiagnosticLog.Error("CompanionWindow.Docking", error);
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void Place(Rectangle visibleFrame)
    {
        if (visibleFrame.IsEmpty || GetFrame(_handle) == visibleFrame) return;
        _placing = true;
        try
        {
            var originalScale = GetScale(_handle);
            SetFrame(visibleFrame);
            // A per-monitor DPI transition can apply a new system frame during SetWindowPos.
            if (originalScale != GetScale(_handle) && GetFrame(_handle) != visibleFrame)
                SetFrame(visibleFrame);
        }
        finally { _placing = false; }
    }

    private void SetFrame(Rectangle visibleFrame)
    {
        var insets = GetFrameInsets(_handle, out _);
        var windowRect = insets.WindowRect(visibleFrame);
        SetWindowPos(_handle, IntPtr.Zero, windowRect.X, windowRect.Y, windowRect.Width, windowRect.Height,
            SwpNoZOrder | SwpNoActivate);
    }

    private void SetPreview(Rectangle? frame)
    {
        if (_previewFrame == frame) return;
        _previewFrame = frame;
        if (frame is not { } target)
        {
            if (_previewHandle != IntPtr.Zero) ShowWindow(_previewHandle, SwHide);
            return;
        }
        if (_previewHandle == IntPtr.Zero)
        {
            const uint layeredToolWindow = 0x00080000 | 0x00000080 | 0x08000000 | 0x00000020;
            const uint popupGrayRect = 0x80000000 | 0x00000005;
            _previewHandle = CreateWindowEx(layeredToolWindow, "STATIC", null, popupGrayRect,
                0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_previewHandle == IntPtr.Zero) return;
            SetLayeredWindowAttributes(_previewHandle, 0, 60, 0x00000002);
        }
        SetWindowPos(_previewHandle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height,
            SwpNoActivate | SwpShowWindow);
    }

    private static Rectangle GetFrame(IntPtr hwnd)
    {
        var insets = GetFrameInsets(hwnd, out var rect);
        return insets.VisibleFrame(rect);
    }

    private static FrameInsets GetFrameInsets(IntPtr hwnd, out Rectangle rect)
    {
        GetWindowRect(hwnd, out var windowRect);
        rect = windowRect.ToRectangle();
        if (DwmGetWindowAttribute(hwnd, DwmExtendedFrameBounds, out var frame, Marshal.SizeOf<NativeRect>()) != 0)
            return default;
        var visible = frame.ToRectangle();
        if (visible.IsEmpty || !rect.Contains(visible)) return default;
        return new FrameInsets(visible.Left - rect.Left, visible.Top - rect.Top,
            rect.Right - visible.Right, rect.Bottom - visible.Bottom);
    }

    private static double GetScale(IntPtr handle) => Math.Max(96u, GetDpiForWindow(handle)) / 96d;

    private static Rectangle GetWorkArea(Rectangle frame, out double scale, bool nearest = true)
    {
        const uint monitorDefaultToNearest = 2;
        var rect = new NativeRect(frame);
        var monitor = MonitorFromRect(ref rect, nearest ? monitorDefaultToNearest : 0);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        scale = 1;
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return Rectangle.Empty;
        if (GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0) scale = dpi / 96d;
        // Work and frame are both in virtual screen pixels, including negative monitor origins.
        return info.Work.ToRectangle();
    }

    private readonly record struct FrameInsets(int Left, int Top, int Right, int Bottom)
    {
        public Rectangle VisibleFrame(Rectangle rect) =>
            Rectangle.FromLTRB(rect.Left + Left, rect.Top + Top, rect.Right - Right, rect.Bottom - Bottom);

        public Rectangle WindowRect(Rectangle frame) =>
            Rectangle.FromLTRB(frame.Left - Left, frame.Top - Top, frame.Right + Right, frame.Bottom + Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeRect(Rectangle rect)
    {
        public readonly int Left = rect.Left;
        public readonly int Top = rect.Top;
        public readonly int Right = rect.Right;
        public readonly int Bottom = rect.Bottom;
        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Bounds;
        public NativeRect Work;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll", SetLastError = true)] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("Shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint x, out uint y);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out NativeRect rect, int size);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string? title,
        uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
}
