using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Runvoke.WinUI;

public sealed partial class CompanionWindow : Window
{
    private readonly WindowDocking _docking;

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
}
