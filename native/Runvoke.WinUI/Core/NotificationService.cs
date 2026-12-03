namespace Runvoke.WinUI.Core;

/// <summary>Content of one desktop notification card (mirrors the Tauri payload).</summary>
public sealed record DesktopNotification(string Title, string Message, string Meta, bool IsError = false, string? DedupeKey = null);

public sealed class NotificationService : IDisposable
{
    private Runvoke.WinUI.NotificationWindow? _window;

    public void Initialize(Runvoke.WinUI.NotificationWindow window, string position, bool reduceMotion, bool stacking = false, IntPtr ownerHandle = default)
    {
        try
        {
            window.SetOwnerHandle(ownerHandle);
            window.Prepare(position, reduceMotion, stacking);
            _window = window;
        }
        catch
        {
            try { window.Close(); }
            catch (Exception error) { DiagnosticLog.Error("Notification.Initialize.Cleanup", error); }
            throw;
        }
    }

    public void Configure(string position, bool reduceMotion, bool stacking = false) => _window?.Configure(position, reduceMotion, stacking);

    public void ShowAt(DesktopNotification notification, bool reduceMotion, string? position)
    {
        if (_window is null)
        {
            DiagnosticLog.Info("Notification.Unavailable");
            return;
        }
        try { _window.ShowNotification(notification, reduceMotion, position); }
        catch (Exception error) { DiagnosticLog.Error("Notification.Show", error); }
    }

    public void Dispose()
    {
        try { _window?.Close(); }
        catch (Exception error) { DiagnosticLog.Error("Notification.Close", error); }
        _window = null;
    }
}
