using System.Runtime.InteropServices;

namespace Runvoke.WinUI;

// Fills the native window with the theme canvas color until the first XAML frame is presented;
// otherwise Windows erases the client area with the default white brush and flashes white.
internal sealed class BackdropBrushHook : IDisposable
{
    private const uint WmEraseBkgnd = 0x0014;
    private const uint ColorLight = 0x00F1F5F7; // COLORREF 0x00BBGGRR -> #F7F5F1
    private const uint ColorDark = 0x00181A17;  // #171A18

    private readonly IntPtr _hwnd;
    private readonly SubclassProc _callback;
    private readonly UIntPtr _id;
    private IntPtr _brush;
    private bool _installed;

    internal BackdropBrushHook(IntPtr hwnd, bool dark)
    {
        _hwnd = hwnd;
        _brush = CreateSolidBrush(dark ? ColorDark : ColorLight);
        _callback = WndProc;
        _id = new UIntPtr(0x52564F42);
        if (_brush != IntPtr.Zero && SetWindowSubclass(hwnd, _callback, _id, UIntPtr.Zero)) _installed = true;
    }

    internal void SetDark(bool dark)
    {
        var brush = CreateSolidBrush(dark ? ColorDark : ColorLight);
        if (brush == IntPtr.Zero) return;
        var previous = _brush;
        _brush = brush;
        if (previous != IntPtr.Zero) DeleteObject(previous);
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message == WmEraseBkgnd && _brush != IntPtr.Zero && wParam != IntPtr.Zero)
        {
            if (GetClientRect(hwnd, out var rect)) FillRect(wParam, ref rect, _brush);
            return new IntPtr(1);
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_installed)
        {
            RemoveWindowSubclass(_hwnd, _callback, _id);
            _installed = false;
        }
        if (_brush != IntPtr.Zero)
        {
            DeleteObject(_brush);
            _brush = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);
}
