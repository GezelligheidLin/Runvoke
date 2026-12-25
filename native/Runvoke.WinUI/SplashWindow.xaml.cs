using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Runvoke.WinUI.Core;
using WinRT.Interop;

namespace Runvoke.WinUI;

public sealed partial class SplashWindow : Window
{
    private readonly bool _reduceMotion;
    private BackdropBrushHook? _backdrop;
    private IntPtr _backgroundBrush;
    private IntPtr _previousBackgroundBrush;
    private bool _painted;
    private int _renderFrames;
    private bool _brandMarkLoaded;
    private bool _entranceStarted;

    internal event Action? Painted;

    internal void BeginHandoff(Action completed)
    {
        if (_reduceMotion)
        {
            completed();
            return;
        }

        var fade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };
        Storyboard.SetTarget(fade, Body);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) => completed();
        storyboard.Begin();
    }

    internal SplashWindow(bool dark, bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        InitializeComponent();
        Root.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        var handle = WindowNative.GetWindowHandle(this);
        _backdrop = new BackdropBrushHook(handle, dark);
        StartupPlacement.Apply(handle, widthDip: 440, heightDip: 320);
        try
        {
            NativeWindowStyles.MakeSplashWindow(handle);
            var appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle));
            appWindow.IsShownInSwitchers = false;
            SetStartupBackground(handle, dark);
            var round = 2;
            DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
        }
        catch (Exception error) { DiagnosticLog.Error("Splash.WindowStyle", error); }
        Closed += (_, _) =>
        {
            CompositionTarget.Rendering -= OnRendering;
            _backdrop?.Dispose();
            _backdrop = null;
            if (_backgroundBrush != IntPtr.Zero)
            {
                SetClassLongPtr(handle, -10, _previousBackgroundBrush);
                DeleteObject(_backgroundBrush);
                _backgroundBrush = IntPtr.Zero;
            }
        };
        Root.Loaded += (_, _) =>
        {
            CompositionTarget.Rendering += OnRendering;
            var loadFallback = DispatcherQueue.CreateTimer();
            loadFallback.Interval = TimeSpan.FromMilliseconds(750);
            loadFallback.IsRepeating = false;
            loadFallback.Tick += (_, _) =>
            {
                loadFallback.Stop();
                _brandMarkLoaded = true;
                AnimateEntrance();
                TryMarkPainted();
            };
            loadFallback.Start();
        };
    }

    private void BrandMarkImage_ImageOpened(object sender, RoutedEventArgs args)
    {
        _brandMarkLoaded = true;
        AnimateEntrance();
        TryMarkPainted();
    }

    private void SetStartupBackground(IntPtr handle, bool dark)
    {
        var color = dark ? 0x00181A17u : 0x00F1F5F7u;
        _backgroundBrush = CreateSolidBrush(color);
        if (_backgroundBrush == IntPtr.Zero) return;
        _previousBackgroundBrush = SetClassLongPtr(handle, -10, _backgroundBrush);
    }

    private void AnimateEntrance()
    {
        if (_entranceStarted) return;
        _entranceStarted = true;
        if (_reduceMotion)
        {
            Body.Opacity = 1;
            ContentOffset.Y = 0;
            return;
        }

        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, Body);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var rise = new DoubleAnimation
        {
            From = 8,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(rise, ContentOffset);
        Storyboard.SetTargetProperty(rise, "Y");
        storyboard.Children.Add(rise);
        storyboard.Begin();
    }

    private void OnRendering(object? sender, object args)
    {
        if (_renderFrames < 2) _renderFrames++;
        TryMarkPainted();
    }

    private void TryMarkPainted()
    {
        if (!_brandMarkLoaded || _renderFrames < 2 || _painted) return;
        _painted = true;
        CompositionTarget.Rendering -= OnRendering;
        Painted?.Invoke();
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateSolidBrush(uint colorRef);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetClassLongPtrW", SetLastError = true)]
    private static extern IntPtr SetClassLongPtr(IntPtr handle, int index, IntPtr value);
}
