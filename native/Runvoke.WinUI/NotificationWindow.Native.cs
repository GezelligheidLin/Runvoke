using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;

namespace Runvoke.WinUI;

internal static class NativeWindowStyles
{
    private const int GwlExStyle = -20;
    private const int GwlStyle = -16;
    private const long WsCaption = 0x00C00000;
    private const long WsThickFrame = 0x00040000;
    private const long WsSysMenu = 0x00080000;
    private const long WsMinimizeBox = 0x00020000;
    private const long WsMaximizeBox = 0x00010000;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private const long WsExAppWindow = 0x00040000;
    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const int GwlWndProc = -4;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmEraseBkgnd = 0x0014;
    private const int BlackBrush = 4;
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    private static readonly IntPtr HtTransparent = new(-1);

    public static void MakeNotificationWindow(IntPtr hwnd)
    {
        var windowStyle = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        windowStyle &= ~(WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
        SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(windowStyle));
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        style |= WsExToolWindow | WsExNoActivate;
        style &= ~WsExAppWindow;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
        SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, 0x0020 | 0x0001 | 0x0002 | 0x0020);
    }

    /// <summary>Borderless, top-most splash frame applied through Win32 styles; the
    /// presenter SetBorderAndTitleBar/IsAlwaysOnTop calls each block the UI thread for
    /// ~110ms right at startup, delaying the first splash frame.</summary>
    public static void MakeSplashWindow(IntPtr hwnd)
    {
        var windowStyle = GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        windowStyle &= ~(WsCaption | WsThickFrame | WsSysMenu | WsMinimizeBox | WsMaximizeBox);
        SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(windowStyle));
        var style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        style |= WsExToolWindow;
        style &= ~WsExAppWindow;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
        SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0020);
    }

    public static IDisposable InstallTransparentHitTest(IntPtr hwnd, Func<int, int, bool> isInside)
    {
        var hook = new HitTestHook(hwnd, isInside);
        hook.Install();
        return hook;
    }

    public static void SetNoActivate(IntPtr hwnd) =>
        SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoActivate | 0x0001 | 0x0002);

    /// <summary>
    /// Places the notification canvas flush against the requested corner or edge of the
    /// display work area (the card gutter lives inside the canvas, as in the Tauri window),
    /// sizing it in physical pixels for that display's DPI so it never covers the taskbar.
    /// </summary>
    public static void PlaceInWorkArea(IntPtr hwnd, double widthDip, double heightDip, string position, IntPtr displayHwnd = default)
    {
        var reference = displayHwnd == IntPtr.Zero ? hwnd : displayHwnd;
        var id = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(reference);
        var work = DisplayArea.GetFromWindowId(id, DisplayAreaFallback.Primary).WorkArea;
        var dpi = GetDpiForWindow(reference);
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        var width = Math.Min((int)Math.Round(widthDip * scale), work.Width);
        var height = Math.Min((int)Math.Round(heightDip * scale), work.Height);
        var x = position.EndsWith("left", StringComparison.OrdinalIgnoreCase)
            ? work.X
            : position.EndsWith("center", StringComparison.OrdinalIgnoreCase)
                ? work.X + (work.Width - width) / 2
                : work.X + work.Width - width;
        var y = position.StartsWith("top", StringComparison.OrdinalIgnoreCase) ? work.Y : work.Y + work.Height - height;
        SetWindowPos(hwnd, HwndTopMost, x, y, width, height, SwpNoActivate | SwpShowWindow);
    }

    /// <summary>Removes the Windows 11 frame border, rounded clip and DWM shadow, and lets
    /// composition alpha show through so only the cards themselves are visible.</summary>
    public static void MakeTransparentSurface(IntPtr hwnd)
    {
        var cornerPreference = 1; // DWMWCP_DONOTROUND
        DwmSetWindowAttribute(hwnd, 33, ref cornerPreference, sizeof(int));
        var borderColor = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(int));
        var region = CreateRectRgn(-2, -2, -1, -1);
        if (region == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var blur = new DwmBlurBehind { Flags = 0x1 | 0x2, Enable = true, BlurRegion = region };
            Marshal.ThrowExceptionForHR(DwmEnableBlurBehindWindow(hwnd, ref blur));
        }
        finally { DeleteObject(region); }
    }

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DwmBlurBehind blurBehind);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmBlurBehind
    {
        public uint Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Enable;
        public IntPtr BlurRegion;
        [MarshalAs(UnmanagedType.Bool)] public bool TransitionOnMaximized;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint point);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    private sealed class HitTestHook : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly Func<int, int, bool> _isInside;
        private readonly NativeWndProc _callback;
        private IntPtr _previous;
        private bool _installed;

        public HitTestHook(IntPtr hwnd, Func<int, int, bool> isInside)
        {
            _hwnd = hwnd;
            _isInside = isInside;
            _callback = WndProc;
        }

        public void Install()
        {
            if (_installed) return;
            _previous = SetWindowLongPtr(_hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_callback));
            if (_previous == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            _installed = true;
        }

        private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (message == WmEraseBkgnd)
            {
                // With blur-behind enabled, black GDI pixels are fully transparent; the default
                // white class brush would otherwise fill everything outside the cards.
                if (GetClientRect(hwnd, out var rect)) FillRect(wParam, ref rect, GetStockObject(BlackBrush));
                return new IntPtr(1);
            }
            if (message == WmNcHitTest)
            {
                try
                {
                    var point = new NativePoint((short)(lParam.ToInt64() & 0xffff), (short)((lParam.ToInt64() >> 16) & 0xffff));
                    if (ScreenToClient(hwnd, ref point) && !_isInside(point.X, point.Y)) return HtTransparent;
                }
                catch (Exception error)
                {
                    Core.DiagnosticLog.Error("Notification.WndProc.HitTest", error);
                    return HtTransparent;
                }
            }
            return CallWindowProc(_previous, hwnd, message, wParam, lParam);
        }

        public void Dispose()
        {
            if (!_installed) return;
            SetWindowLongPtr(_hwnd, GwlWndProc, _previous);
            _installed = false;
        }
    }

    private delegate IntPtr NativeWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint
    {
        public NativePoint(int x, int y) { X = x; Y = y; }
        public int X;
        public int Y;
    }
}
