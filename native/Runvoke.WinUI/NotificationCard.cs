using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Runvoke.WinUI.Core;
using Windows.Foundation;
using Windows.UI;

namespace Runvoke.WinUI;

/// <summary>
/// Native counterpart of the Tauri <c>DesktopNotificationStack.vue</c> card: brand icon,
/// eyebrow/time header, title, message, meta footer, close button, countdown bar and
/// the stack toggle. Built in code so the window can drive slot, stack and slide motion.
/// </summary>
internal sealed class NotificationCard : Grid
{
    public const double CardWidth = 360;
    public const double CardHeight = 114;

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Microsoft YaHei UI");
    private static readonly string ChevronDown = ((char)0xE70D).ToString();
    private static readonly string ChevronUp = ((char)0xE70E).ToString();
    private readonly Border _frame;
    private readonly Border _iconFrame;
    private readonly TextBlock _eyebrow;
    private readonly TextBlock _time;
    private readonly TextBlock _title;
    private readonly TextBlock _message;
    private readonly TextBlock _meta;
    private readonly Ellipse _dotRing;
    private readonly Ellipse _dot;
    private readonly Border _closeButton;
    private readonly TextBlock _closeGlyph;
    private readonly Border _timerTrack;
    private readonly Border _timerFill;
    private readonly ScaleTransform _timerScale = new() { ScaleX = 1 };
    private readonly Border _toggleButton;
    private readonly FontIcon _toggleIcon;
    private readonly Storyboard _timerStoryboard = new();
    private bool _dark;
    private bool _closeHover;
    private bool _toggleHover;
    private bool _timerStarted;

    public NotificationCard(string id, DesktopNotification notification, TimeSpan duration)
    {
        Id = id;
        IsError = notification.IsError;
        Width = CardWidth;
        Height = CardHeight;

        _iconFrame = new Border
        {
            Width = 38,
            Height = 38,
            Padding = new Thickness(5),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Image { Source = new BitmapImage(new Uri("ms-appx:///Assets/BrandMark.png")), Stretch = Stretch.Uniform },
        };

        _eyebrow = new TextBlock { Text = "RUNVOKE", FontFamily = MonoFont, FontSize = 9, FontWeight = FontWeights.SemiBold, CharacterSpacing = 80 };
        _time = new TextBlock { Text = "刚刚", FontFamily = MonoFont, FontSize = 9, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right };
        var header = new Grid();
        header.Children.Add(_eyebrow);
        header.Children.Add(_time);

        _title = CreateTrimmedText(notification.Title, 13, FontWeights.Bold, new Thickness(0, 5, 0, 0));
        _message = CreateTrimmedText(notification.Message, 11, FontWeights.Normal, new Thickness(0, 4, 0, 0));
        _meta = CreateTrimmedText(notification.Meta, 9, FontWeights.Normal, new Thickness(0));
        _meta.VerticalAlignment = VerticalAlignment.Center;

        _dotRing = new Ellipse { Width = 9, Height = 9 };
        _dot = new Ellipse { Width = 5, Height = 5 };
        var dotHost = new Grid { Width = 9, Height = 9, VerticalAlignment = VerticalAlignment.Center };
        dotHost.Children.Add(_dotRing);
        dotHost.Children.Add(_dot);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 7, 0, 0) };
        footer.Children.Add(dotHost);
        footer.Children.Add(_meta);
        footer.Visibility = string.IsNullOrWhiteSpace(notification.Meta) ? Visibility.Collapsed : Visibility.Visible;

        var content = new StackPanel { MinWidth = 0 };
        content.Children.Add(header);
        content.Children.Add(_title);
        if (!string.IsNullOrWhiteSpace(notification.Message)) content.Children.Add(_message);
        content.Children.Add(footer);

        _closeGlyph = new TextBlock { Text = "×", FontSize = 16, LineHeight = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0) };
        _closeButton = new Border
        {
            Width = 24,
            Height = 24,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            VerticalAlignment = VerticalAlignment.Top,
            Child = _closeGlyph,
        };
        AutomationProperties.SetName(_closeButton, "关闭通知");
        ToolTipService.SetToolTip(_closeButton, "关闭通知");
        _closeButton.PointerEntered += (_, _) => { _closeHover = true; ApplyPalette(_dark); };
        _closeButton.PointerExited += (_, _) => { _closeHover = false; ApplyPalette(_dark); };
        _closeButton.Tapped += (_, args) =>
        {
            args.Handled = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        };

        var layout = new Grid { Margin = new Thickness(14, 13, 11, 11), ColumnSpacing = 11 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        layout.Children.Add(_iconFrame);
        SetColumn(content, 1);
        layout.Children.Add(content);
        SetColumn(_closeButton, 2);
        layout.Children.Add(_closeButton);

        _timerFill = new Border { RenderTransform = _timerScale, RenderTransformOrigin = new Point(0, 0.5) };
        _timerTrack = new Border
        {
            Height = 2,
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = _timerFill,
        };

        _toggleIcon = new FontIcon { Glyph = ChevronDown, FontSize = 9 };
        _toggleButton = new Border
        {
            Width = 22,
            Height = 18,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 42, 7),
            Visibility = Visibility.Collapsed,
            Child = _toggleIcon,
        };
        AutomationProperties.SetName(_toggleButton, "展开通知");
        _toggleButton.PointerEntered += (_, _) => { _toggleHover = true; ApplyPalette(_dark); };
        _toggleButton.PointerExited += (_, _) => { _toggleHover = false; ApplyPalette(_dark); };
        _toggleButton.Tapped += (_, args) =>
        {
            args.Handled = true;
            ToggleRequested?.Invoke(this, EventArgs.Empty);
        };

        var body = new Grid();
        body.Children.Add(layout);
        body.Children.Add(_timerTrack);
        body.Children.Add(_toggleButton);
        _frame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = body,
        };
        Children.Add(_frame);

        var countdown = new DoubleAnimation { From = 1, To = 0, Duration = new Duration(duration) };
        Storyboard.SetTarget(countdown, _timerScale);
        Storyboard.SetTargetProperty(countdown, "ScaleX");
        _timerStoryboard.Children.Add(countdown);
        _timerStoryboard.Completed += (_, _) => Expired?.Invoke(this, EventArgs.Empty);

        AutomationProperties.SetName(this, $"{notification.Title} {notification.Message}");
        AutomationProperties.SetLiveSetting(this, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
    }

    public event EventHandler? CloseRequested;
    public event EventHandler? ToggleRequested;
    public event EventHandler? Expired;

    public string Id { get; }
    public bool IsError { get; }
    public int Slot { get; set; }
    public bool Shown { get; set; }
    public bool Rendered { get; set; }
    public bool Closing { get; set; }
    public bool Paused { get; private set; }
    public Rect HitBounds { get; set; }

    public void SetStackToggle(bool visible, bool expanded)
    {
        _toggleButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        _toggleIcon.Glyph = expanded ? ChevronUp : ChevronDown;
        var label = expanded ? "收起通知" : "展开通知";
        AutomationProperties.SetName(_toggleButton, label);
        ToolTipService.SetToolTip(_toggleButton, label);
    }

    public void StartTimer()
    {
        if (_timerStarted) return;
        _timerStarted = true;
        _timerStoryboard.Begin();
        if (Paused) _timerStoryboard.Pause();
    }

    public void SetPaused(bool paused)
    {
        if (Paused == paused || Closing) return;
        Paused = paused;
        if (!_timerStarted) return;
        if (paused) _timerStoryboard.Pause();
        else _timerStoryboard.Resume();
    }

    public void StopTimer() => _timerStoryboard.Stop();

    public void ApplyPalette(bool dark)
    {
        _dark = dark;
        var surface = ThemeColor(dark, "RunvokeSurfaceBrush");
        var surfaceMuted = ThemeColor(dark, "RunvokeSurfaceMutedBrush");
        var line = ThemeColor(dark, "RunvokeLineBrush");
        var lineStrong = ThemeColor(dark, "RunvokeLineStrongBrush");
        var ink = ThemeColor(dark, "RunvokeInkBrush");
        var muted = ThemeColor(dark, "RunvokeMutedBrush");
        var subtle = ThemeColor(dark, "RunvokeSubtleBrush");
        var accent = ThemeColor(dark, IsError ? "RunvokeDangerBrush" : "RunvokeAccentBrush");
        var accentStrong = ThemeColor(dark, IsError ? "RunvokeDangerBrush" : "RunvokeAccentStrongBrush");
        var accentSoft = ThemeColor(dark, IsError ? "RunvokeDangerSoftBrush" : "RunvokeAccentSoftBrush");

        _frame.BorderBrush = new SolidColorBrush(WithAlpha(lineStrong, 0.78));
        _frame.Background = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops =
            {
                new GradientStop { Color = Mix(accentSoft, surface, 0.25), Offset = 0 },
                new GradientStop { Color = surface, Offset = 0.48 },
                // Opaque blend of the muted surface: a translucent end stop lets the
                // desktop bleed through the transparent notification window.
                new GradientStop { Color = Mix(surfaceMuted, surface, 0.72), Offset = 1 },
            },
        };
        _iconFrame.BorderBrush = new SolidColorBrush(line);
        _iconFrame.Background = new SolidColorBrush(surfaceMuted);
        _eyebrow.Foreground = new SolidColorBrush(accentStrong);
        _time.Foreground = new SolidColorBrush(subtle);
        _title.Foreground = new SolidColorBrush(ink);
        _message.Foreground = new SolidColorBrush(muted);
        _meta.Foreground = new SolidColorBrush(subtle);
        _dotRing.Fill = new SolidColorBrush(accentSoft);
        _dot.Fill = new SolidColorBrush(accent);
        _timerTrack.Background = new SolidColorBrush(WithAlpha(accentSoft, 0.52));
        _timerFill.Background = new SolidColorBrush(accent);
        ApplyButtonPalette(_closeButton, _closeGlyph, _closeHover, line, surfaceMuted, ink, subtle);
        _toggleButton.BorderBrush = new SolidColorBrush(_toggleHover ? line : Colors.Transparent);
        _toggleButton.Background = new SolidColorBrush(_toggleHover ? surfaceMuted : Colors.Transparent);
        _toggleIcon.Foreground = new SolidColorBrush(_toggleHover ? ink : subtle);
    }

    private static void ApplyButtonPalette(Border button, TextBlock glyph, bool hover, Color line, Color surfaceMuted, Color ink, Color subtle)
    {
        button.BorderBrush = new SolidColorBrush(hover ? line : Colors.Transparent);
        button.Background = new SolidColorBrush(hover ? surfaceMuted : Colors.Transparent);
        glyph.Foreground = new SolidColorBrush(hover ? ink : subtle);
    }

    private static TextBlock CreateTrimmedText(string text, double size, Windows.UI.Text.FontWeight weight, Thickness margin)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight,
            Margin = margin,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        // Ellipsized text exposes its full value only when it actually overflows.
        block.IsTextTrimmedChanged += (sender, _) =>
            ToolTipService.SetToolTip(sender, sender.IsTextTrimmed ? sender.Text : null);
        return block;
    }

    private static Color ThemeColor(bool dark, string key)
    {
        var dictionaries = Application.Current.Resources.ThemeDictionaries;
        if (dictionaries.TryGetValue(dark ? "Dark" : "Light", out var value) &&
            value is ResourceDictionary dictionary &&
            dictionary.TryGetValue(key, out var brush) &&
            brush is SolidColorBrush solid)
            return solid.Color;
        return dark ? Color.FromArgb(255, 0x25, 0x2A, 0x27) : Color.FromArgb(255, 0xFF, 0xFD, 0xF9);
    }

    private static Color Mix(Color first, Color second, double firstWeight)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a * firstWeight + b * (1 - firstWeight));
        return Color.FromArgb(255, Channel(first.R, second.R), Channel(first.G, second.G), Channel(first.B, second.B));
    }

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(255 * alpha), color.R, color.G, color.B);
}
