using System;
using System.Runtime.InteropServices;

namespace Runvoke.WinUI;

// Enforces the minimum window size through WM_GETMINMAXINFO so Windows clamps the
// drag itself. Correcting the size after the fact (AppWindow.Changed + Resize)
// lets the frame shrink first and then snap back, which flickers while dragging.
public sealed partial class MainWindow
{
    private const uint WmGetMinMaxInfo = 0x0024;
    private const uint WmEnterSizeMove = 0x0231;
    private const uint WmExitSizeMove = 0x0232;
    private const int MinWindowWidth = 840;
    private const int MinWindowHeight = 560;
    private static readonly UIntPtr MinSizeSubclassId = new(0x52564D53);

    private SubclassProc? _minSizeSubclassProc;

    private void InstallMinSizeConstraint(IntPtr handle)
    {
        if (_minSizeSubclassProc is not null) return;
        _minSizeSubclassProc = MinSizeSubclassProc;
        SetWindowSubclass(handle, _minSizeSubclassProc, MinSizeSubclassId, UIntPtr.Zero);
        Closed += (_, _) =>
        {
            if (_minSizeSubclassProc is null) return;
            RemoveWindowSubclass(handle, _minSizeSubclassProc, MinSizeSubclassId);
        };
    }

    private IntPtr MinSizeSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (message is WmEnterSizeMove or WmExitSizeMove)
            _companionWindow?.SetMainInteraction(message == WmEnterSizeMove);

        if (message == WmGetMinMaxInfo && lParam != IntPtr.Zero)
        {
            var scale = GetWindowScale(hwnd);
            var info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            info.MinTrackSize.X = (int)Math.Ceiling(MinWindowWidth * scale);
            info.MinTrackSize.Y = (int)Math.Ceiling(MinWindowHeight * scale);
            Marshal.StructureToPtr(info, lParam, false);
        }
        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePointInt
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePointInt Reserved;
        public NativePointInt MaxSize;
        public NativePointInt MaxPosition;
        public NativePointInt MinTrackSize;
        public NativePointInt MaxTrackSize;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id, UIntPtr data);
    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassProc callback, UIntPtr id);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
