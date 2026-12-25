using Microsoft.UI.Windowing;

namespace Runvoke.WinUI;

// Center the main and splash windows at the Tauri baseline size before they are shown, so the
// frame never jumps from WinUI's default placement after activation.
internal static class StartupPlacement
{
    internal static void Apply(IntPtr handle, double widthDip = 1020, double heightDip = 820)
    {
        var appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle));
        var scale = GetScale(handle);
        var area = DisplayArea.GetFromWindowId(
            Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle),
            DisplayAreaFallback.Primary).WorkArea;
        var width = Math.Min((int)(widthDip * scale), area.Width);
        var height = Math.Min((int)(heightDip * scale), area.Height);
        appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            area.X + Math.Max(0, (area.Width - width) / 2),
            area.Y + Math.Max(0, (area.Height - height) / 2),
            width,
            height));
    }

    private static double GetScale(IntPtr handle)
    {
        var dpi = GetDpiForWindow(handle);
        return dpi > 0 ? dpi / 96.0 : 1;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr handle);
}
