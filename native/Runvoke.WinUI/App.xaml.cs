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
            MainWindow ??= new MainWindow();
            MainWindow.Activate();
            Core.DiagnosticLog.Info("MainWindow.Activated");
        }
        catch (Exception error)
        {
            Core.DiagnosticLog.Fatal("App.OnLaunched", error);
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
