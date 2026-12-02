using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Runvoke.WinUI;

/// <summary>
/// Fully transparent system backdrop so only the notification cards are painted;
/// the rest of the notification window shows (and passes clicks to) what lies beneath.
/// </summary>
internal sealed class TransparentBackdrop : SystemBackdrop
{
    private static Windows.UI.Composition.Compositor? _compositor;
    private static IntPtr _dispatcherQueueController;

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        connectedTarget.SystemBackdrop = GetCompositor().CreateColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        disconnectedTarget.SystemBackdrop = null;
        base.OnTargetDisconnected(disconnectedTarget);
    }

    private static Windows.UI.Composition.Compositor GetCompositor()
    {
        if (_compositor is not null) return _compositor;
        // System composition needs a Windows.System.DispatcherQueue on this thread; WinUI only
        // provides the Microsoft.UI one, so create the system queue once and keep it alive.
        if (Windows.System.DispatcherQueue.GetForCurrentThread() is null && _dispatcherQueueController == IntPtr.Zero)
        {
            var options = new DispatcherQueueOptions
            {
                Size = Marshal.SizeOf<DispatcherQueueOptions>(),
                ThreadType = 2,
                ApartmentType = 2,
            };
            CreateDispatcherQueueController(options, out _dispatcherQueueController);
        }
        _compositor = new Windows.UI.Composition.Compositor();
        return _compositor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int Size;
        public int ThreadType;
        public int ApartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr dispatcherQueueController);
}
