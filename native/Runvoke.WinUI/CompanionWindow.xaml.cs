using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Runvoke.WinUI;

public sealed partial class CompanionWindow : Window
{
    private readonly WindowDocking _docking;
    private CancellationTokenSource? _themeCts;
    private Image? _themeSnapshot;
    private ElementTheme? _preparedTheme;
    private long _themeGeneration;

    internal CompanionWindow(MainWindow owner, AppWindow ownerAppWindow)
    {
        _owner = owner;
        _catalog = owner.AiServices;
        InitializeComponent();
        Controls.HandCursor.Attach(Canvas);
        Controls.HandCursor.Attach(AccessOptions);
        if (Actions.Flyout is Microsoft.UI.Xaml.Controls.MenuFlyout menu)
            foreach (var item in menu.Items) Controls.HandCursor.Attach(item);
        Composer.AddHandler(
            UIElement.PreviewKeyDownEvent,
            new Microsoft.UI.Xaml.Input.KeyEventHandler(Composer_KeyDown),
            handledEventsToo: true);
        var handle = WindowNative.GetWindowHandle(this);
        var appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle));
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Runvoke.ico");
        if (File.Exists(iconPath)) appWindow.SetIcon(iconPath);
        try { _docking = new WindowDocking(owner, ownerAppWindow, this, appWindow); }
        catch
        {
            Close();
            throw;
        }
        InitializeChat();
        Closed += (_, _) => { CloseChat(); _docking.Dispose(); };
        Activated += (_, args) => IsActive = args.WindowActivationState != WindowActivationState.Deactivated;
    }

    internal bool IsActive { get; private set; }

    internal void SetMainInteraction(bool interacting) => _docking.SetMainInteraction(interacting);

    internal void Show()
    {
        _docking.PrepareToShow();
        Activate();
    }

    internal void SetTheme(ElementTheme theme)
    {
        Canvas.RequestedTheme = theme;
        _docking.SetTheme(theme == ElementTheme.Dark);
    }

    internal async Task PrepareThemeTransitionAsync(ElementTheme theme)
    {
        _themeGeneration++;
        _themeCts?.Cancel();
        RemoveThemeTransition();
        _preparedTheme = null;
        var generation = _themeGeneration;
        if (Canvas.ActualWidth < 1 || Canvas.ActualHeight < 1 || Canvas.ActualTheme == theme)
            return;
        var cts = new CancellationTokenSource();
        _themeCts = cts;
        try
        {
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(Canvas, Math.Max(1, (int)Canvas.ActualWidth), Math.Max(1, (int)Canvas.ActualHeight));
            if (cts.IsCancellationRequested) return;
            var snapshot = new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
            _themeSnapshot = snapshot;
            ThemeFrame.Children.Insert(0, snapshot);
            _preparedTheme = theme;
        }
        catch (Exception error)
        {
            Core.DiagnosticLog.Error("Companion.Theme.Reveal", error);
        }
        if (ReferenceEquals(_themeCts, cts))
        {
            _themeCts = null;
            cts.Dispose();
        }
    }

    internal void StartThemeTransition(ElementTheme theme)
    {
        if (_preparedTheme != theme)
        {
            Canvas.RequestedTheme = theme;
            _docking.SetTheme(theme == ElementTheme.Dark);
            return;
        }
        _preparedTheme = null;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Canvas);
        var compositor = visual.Compositor;
        var geometry = compositor.CreateEllipseGeometry();
        var center = new System.Numerics.Vector2(_docking.ThemeOriginAtLeft ? 0 : (float)Canvas.ActualWidth, (float)Canvas.ActualHeight / 2);
        var radius = (float)Math.Sqrt(Math.Pow(Math.Max(center.X, Canvas.ActualWidth - center.X), 2) + Math.Pow(Math.Max(center.Y, Canvas.ActualHeight - center.Y), 2)) + 2;
        geometry.Center = center;
        geometry.Radius = System.Numerics.Vector2.Zero;
        visual.Clip = compositor.CreateGeometricClip(geometry);
        Canvas.RequestedTheme = theme;
        var grow = compositor.CreateVector2KeyFrameAnimation();
        grow.InsertKeyFrame(1, new System.Numerics.Vector2(radius), compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(.45f, 0), new System.Numerics.Vector2(.2f, 1)));
        grow.Duration = TimeSpan.FromMilliseconds(620);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
        batch.Completed += (_, _) => finished.TrySetResult();
        geometry.StartAnimation("Radius", grow);
        batch.End();
        _ = CompleteThemeRevealAsync(theme, finished.Task, _themeGeneration);
    }

    private async Task CompleteThemeRevealAsync(ElementTheme theme, Task finished, long generation)
    {
        await Task.WhenAny(finished, Task.Delay(1200));
        if (generation != _themeGeneration) return;
        RemoveThemeTransition();
        CompleteThemeTransition(theme);
    }

    internal void CompleteThemeTransition(ElementTheme theme)
    {
        Canvas.RequestedTheme = theme;
        _docking.SetTheme(theme == ElementTheme.Dark);
    }

    internal void SetTitleBarBackground(Windows.UI.Color color) =>
        MainWindow.ApplyTitleBarBackground(_docking.AppWindow, color);

    private void RemoveThemeTransition()
    {
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Canvas);
        visual.Clip = null;
        if (_themeSnapshot is not null)
        {
            ThemeFrame.Children.Remove(_themeSnapshot);
            _themeSnapshot = null;
        }
        _preparedTheme = null;
    }
}
