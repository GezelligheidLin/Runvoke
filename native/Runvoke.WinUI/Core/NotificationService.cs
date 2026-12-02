namespace Runvoke.WinUI.Core;

/// <summary>Content of one desktop notification card (mirrors the Tauri payload).</summary>
public sealed record DesktopNotification(string Title, string Message, string Meta, bool IsError = false, string? DedupeKey = null);

public sealed class NotificationService : IDisposable
{
    private Runvoke.WinUI.NotificationWindow? _window;

    public void Initialize(Runvoke.WinUI.NotificationWindow window, string position, bool reduceMotion, bool stacking = false, IntPtr ownerHandle = default)
    {
        _window = window;
        _window.SetOwnerHandle(ownerHandle);
        _window.Prepare(position, reduceMotion, stacking);
    }

    public void Configure(string position, bool reduceMotion, bool stacking = false) => _window?.Configure(position, reduceMotion, stacking);

    public void ShowAt(DesktopNotification notification, bool reduceMotion, string? position)
    {
        if (_window is null) return;
        if (_window.IsReady)
            _window.ShowNotification(notification, reduceMotion, position);
        else
            _ = ShowWhenReadyAsync(_window, notification, reduceMotion, position);
    }

    private static async Task ShowWhenReadyAsync(Runvoke.WinUI.NotificationWindow window, DesktopNotification notification, bool reduceMotion, string? position)
    {
        try
        {
            await window.ReadyTask.ConfigureAwait(true);
            window.DispatcherQueue.TryEnqueue(() => window.ShowNotification(notification, reduceMotion, position));
        }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        try { _window?.Close(); } catch { }
        _window = null;
    }
}
