using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatCopyFeedback : UserControl
{
    private int _attempt;
    public ChatCopyFeedback() => InitializeComponent();

    internal async Task CopyAsync(string text)
    {
        var attempt = ++_attempt;
        var copied = false;
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            copied = Clipboard.SetContentWithOptions(data, new ClipboardContentOptions());
        }
        catch { /* Clipboard access can be denied or temporarily unavailable. */ }
        Original.Visibility = copied ? Visibility.Collapsed : Visibility.Visible;
        Done.Visibility = copied ? Visibility.Visible : Visibility.Collapsed;
        Error.Visibility = copied ? Visibility.Collapsed : Visibility.Visible;
        await Task.Delay(copied ? 1500 : 3000);
        if (attempt != _attempt) return;
        Original.Visibility = Visibility.Visible;
        Done.Visibility = Error.Visibility = Visibility.Collapsed;
    }
}
