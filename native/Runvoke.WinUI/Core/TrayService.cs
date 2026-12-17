using System.Runtime.InteropServices;

namespace Runvoke.WinUI.Core;

public sealed class TrayService : IDisposable
{
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NimAdd = 0x00000000;
    private const uint NimDelete = 0x00000002;
    private const uint WmNull = 0x0000;
    private const uint WmTray = 0x500;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WsPopup = 0x80000000;
    private const uint MenuShow = 1001;
    private const uint MenuStopAll = 1002;
    private const uint MenuExit = 1003;
    private const string MessageWindowClass = "Runvoke.TrayMessageWindow";
    private bool _visible;
    private readonly IntPtr _messageWindow;
    private readonly IntPtr _instance;
    private readonly Action _activate;
    private readonly Func<Task> _stopAll;
    private readonly Action _exit;
    private readonly WndProc _wndProc;
    private IntPtr _icon;

    public TrayService(Action activate, Func<Task> stopAll, Action exit)
    {
        _activate = activate;
        _stopAll = stopAll;
        _exit = exit;
        _wndProc = WindowProc;
        _instance = GetModuleHandle(null);
        var windowClass = new WindowClassEx
        {
            CbSize = (uint)Marshal.SizeOf<WindowClassEx>(),
            LpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            HInstance = _instance,
            LpszClassName = MessageWindowClass,
        };
        RegisterClassEx(ref windowClass);
        // The tray icon and its popup menu are owned by a hidden top-level window so the
        // mandatory SetForegroundWindow before TrackPopupMenu never activates the main window.
        _messageWindow = CreateWindowEx(0, MessageWindowClass, string.Empty, WsPopup, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, _instance, IntPtr.Zero);
        _icon = LoadAppIcon();
    }

    private IntPtr LoadAppIcon()
    {
        var candidate = Path.Combine(AppContext.BaseDirectory, "Assets", "Runvoke.ico");
        return File.Exists(candidate)
            ? LoadImage(IntPtr.Zero, candidate, 1, 32, 32, 0x10)
            : IntPtr.Zero;
    }

    public void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        var data = CreateData();
        Shell_NotifyIcon(visible ? NimAdd : NimDelete, ref data);
    }

    private NotifyIconData CreateData() => new()
    {
        CbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        HWnd = _messageWindow,
        Uid = 1,
        UFlags = NifMessage | NifIcon | NifTip,
        UCallbackMessage = WmTray,
        HIcon = _icon != IntPtr.Zero ? _icon : LoadIcon(IntPtr.Zero, (IntPtr)32512),
        SzTip = "Runvoke",
    };

    private IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmTray)
        {
            try
            {
                var eventCode = unchecked((uint)lParam.ToInt64());
                if (eventCode == WmLButtonDblClk) _activate();
                else if (eventCode == WmRButtonUp) ShowMenu();
            }
            catch (Exception error) { DiagnosticLog.Error("Tray.WndProc", error); }
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        if (!GetCursorPos(out var point)) return;
        var menu = CreatePopupMenu();
        AppendMenu(menu, 0, (UIntPtr)MenuShow, "显示 Runvoke");
        AppendMenu(menu, 0, (UIntPtr)MenuStopAll, "停止全部任务");
        AppendMenu(menu, 0x00000800, UIntPtr.Zero, null);
        AppendMenu(menu, 0, (UIntPtr)MenuExit, "退出");
        SetForegroundWindow(_messageWindow);
        var command = TrackPopupMenu(menu, 0x0100, point.X, point.Y, 0, _messageWindow, IntPtr.Zero);
        DestroyMenu(menu);
        PostMessage(_messageWindow, WmNull, IntPtr.Zero, IntPtr.Zero);
        if (command == MenuShow) _activate();
        else if (command == MenuStopAll) _ = DiagnosticLog.ObserveAsync(_stopAll(), "Tray.StopAll");
        else if (command == MenuExit) _exit();
    }

    public void Dispose()
    {
        SetVisible(false);
        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
        if (_messageWindow != IntPtr.Zero)
        {
            DestroyWindow(_messageWindow);
            UnregisterClass(MessageWindowClass, _instance);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadIcon(IntPtr instance, IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int cx, int cy, uint load);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClassEx windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string className, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? moduleName);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClassEx
    {
        public uint CbSize; public uint Style; public IntPtr LpfnWndProc; public int CbClsExtra; public int CbWndExtra;
        public IntPtr HInstance; public IntPtr HIcon; public IntPtr HCursor; public IntPtr HbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? LpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string LpszClassName;
        public IntPtr HIconSm;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint CbSize; public IntPtr HWnd; public uint Uid; public uint UFlags; public uint UCallbackMessage; public IntPtr HIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string SzTip;
        public uint DwState; public uint DwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string SzInfo;
        public uint UTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string SzInfoTitle;
        public uint DwInfoFlags; public Guid GuidItem; public IntPtr HBalloonIcon;
    }
}
