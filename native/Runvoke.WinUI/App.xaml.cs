using Microsoft.UI.Xaml;
using System.Runtime.InteropServices;
using System.Threading;

namespace Runvoke.WinUI;

public partial class App : Application
{
    [ModuleInitializer]
    internal static void InitializeDiagnostics() => Core.DiagnosticLog.Initialize();

    private Mutex? _instanceMutex;
    public Window? MainWindow { get; private set; }
    private SplashWindow? _splash;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _startupFallback;
    private bool _splashPainted;
    private bool _splashMinimumElapsed;

    public App()
    {
        UnhandledException += (_, args) => Core.DiagnosticLog.Fatal("Application.UnhandledException", args.Exception);
        try { InitializeComponent(); }
        catch (Exception error)
        {
            Core.DiagnosticLog.Fatal("App.InitializeComponent", error);
            throw;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _instanceMutex = new Mutex(true, InstanceName(), out var createdNew);
        if (!createdNew)
        {
            ActivateExistingWindow();
            Environment.Exit(0);
            return;
        }
        Core.DiagnosticLog.BeginSession();
        try
        {
            var (dark, reduceMotion) = new Core.SettingsStoreService().ReadStartupPreferences();
            var splash = new SplashWindow(dark, reduceMotion);
            _splash = splash;
            splash.Closed += (_, _) =>
            {
                if (ReferenceEquals(_splash, splash)) _splash = null;
            };
            splash.Activate();
            Core.DiagnosticLog.Info("Splash.Show");

            _startupFallback = splash.DispatcherQueue.CreateTimer();
            _startupFallback.Interval = TimeSpan.FromMilliseconds(1800);
            _startupFallback.IsRepeating = false;
            _startupFallback.Tick += (_, _) =>
            {
                _startupFallback?.Stop();
                _splashMinimumElapsed = true;
                TryShowMainWindow(splash);
            };
            _startupFallback.Start();
            splash.Painted += () => splash.DispatcherQueue.TryEnqueue(() =>
            {
                _splashPainted = true;
                TryShowMainWindow(splash);
            });
        }
        catch (Exception error)
        {
            Core.DiagnosticLog.Fatal("App.OnLaunched", error);
            throw;
        }
    }

    private void TryShowMainWindow(SplashWindow splash)
    {
        if (_splashPainted && _splashMinimumElapsed) ShowMainWindow(splash);
    }

    private void ShowMainWindow(SplashWindow splash)
    {
        if (MainWindow is not null) return;
        try
        {
            var window = new MainWindow();
            MainWindow = window;
            window.StartupReadyForHandoff += () =>
            {
                splash.BeginHandoff(() =>
                {
                    try { splash.Close(); }
                    catch (Exception error) { Core.DiagnosticLog.Error("Splash.Close", error); }
                });
            };
            window.Activate();
            Core.DiagnosticLog.Info("MainWindow.Activated");
        }
        catch (Exception error)
        {
            Core.DiagnosticLog.Fatal("App.ShowMainWindow", error);
            try { splash.Close(); }
            catch (Exception closeError) { Core.DiagnosticLog.Error("Splash.Close", closeError); }
            throw;
        }
    }

    private static string InstanceName()
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if (!Path.GetFileName(directory).Contains("Preview", StringComparison.OrdinalIgnoreCase))
            return "Local\\Runvoke.SingleInstance";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)))[..16];
        return "Local\\Runvoke.Preview." + hash;
    }

    private static void ActivateExistingWindow()
    {
        var handle = IntPtr.Zero;
        for (var attempt = 0; attempt < 40 && handle == IntPtr.Zero; attempt++)
        {
            handle = FindWindow(null, "Runvoke");
            if (handle == IntPtr.Zero) Thread.Sleep(50);
        }
        if (handle == IntPtr.Zero) return;
        if (IsIconic(handle)) ShowWindow(handle, 9);
        SetForegroundWindow(handle);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);
}
