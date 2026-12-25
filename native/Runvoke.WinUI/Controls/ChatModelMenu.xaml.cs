using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Input;
using Microsoft.UI.Content;
using Microsoft.UI.Xaml.Hosting;
using Runvoke.WinUI.Core;
using Windows.System;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatModelMenu : UserControl
{
    private readonly List<Button> _models = [];
    private readonly List<Button> _options = [];
    private Button? _preview;
    private Button? _selectedLevel;
    private Action? _manage;
    private readonly Microsoft.UI.Composition.Visual _menuVisual;

    public ChatModelMenu()
    {
        InitializeComponent();
        // Create the visual before the first hover so it is already attached to the popup island.
        _menuVisual = ElementCompositionPreview.GetElementVisual(Layout);
        SetActionCursor(Manage);
        Layout.PointerExited += (_, _) => HideDetail();
        Scroll.ViewChanged += (_, _) => PlaceDetail();
        Detail.SizeChanged += (_, _) => PlaceDetail();
        Manage.PointerEntered += (_, _) => HideDetail();
        Manage.GotFocus += (_, _) => HideDetail();
    }

    internal void Populate(AiCatalog catalog, Guid current, string? selected,
        Func<AiService, string, string?, bool> choose, Action manage)
    {
        HideDetail();
        _manage = manage;
        Rows.Children.Clear();
        _models.Clear();
        var previewHeight = 82;
        Action<bool>? markCurrent = null;
        var entries = from service in catalog.Services from model in service.Models select (service, model);
        foreach (var group in entries.GroupBy(item => item.service.BaseUrl))
        {
            if (_models.Count > 0) Rows.Children.Add(new Border { Height = 1, Margin = new Thickness(8, 3, 8, 3),
                Style = (Style)Resources["MenuSurface"] });
            foreach (var (service, model) in group)
            {
                var settings = catalog.ThinkingFor(service, model);
                var enabled = settings.Enabled && settings.Options.Length > 0;
                if (enabled)
                    previewHeight = Math.Max(previewHeight, 122 + 40 * ((settings.Options.Length + 5) / 6));
                var label = $"{model}({service.Name})";
                var active = service.Id == current && model == selected;
                var row = new Button { Style = (Style)Resources["ModelRow"] };
                var contents = new Grid { ColumnSpacing = 9, IsHitTestVisible = false };
                contents.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                contents.ColumnDefinitions.Add(new ColumnDefinition());
                var icon = new FontIcon { FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
                contents.Children.Add(icon);
                var text = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(text, 1);
                contents.Children.Add(text);
                row.Content = contents;
                void Mark(bool isCurrent)
                {
                    icon.Glyph = isCurrent ? "\uE73E" : "\uE945";
                    AutomationProperties.SetName(row, label + (isCurrent ? "，当前模型" : ""));
                }
                Mark(active);
                if (active) markCurrent = Mark;
                bool Select(string? effort)
                {
                    if (!choose(service, model, effort)) return false;
                    if (effort != null)
                    {
                        settings = settings with { SelectedValue = effort };
                        return true;
                    }
                    markCurrent?.Invoke(false);
                    Mark(true);
                    markCurrent = Mark;
                    return true;
                }
                SetActionCursor(row);
                void Preview() => ShowDetail(row, service, model, enabled ? settings : null, Select);
                row.PointerEntered += (_, _) => Preview();
                row.GotFocus += (_, _) => { if (row.FocusState == FocusState.Keyboard) Preview(); };
                row.Click += (_, _) => { if (Select(null)) Preview(); };
                _models.Add(row);
                Rows.Children.Add(row);
            }
        }
        // Reserve the preview area so changing the hovered model never moves the list.
        var hasModels = _models.Count > 0;
        ManageSeparator.BorderThickness = hasModels ? new Thickness(0, 1, 0, 0) : new Thickness(0);
        ManageSeparator.Margin = hasModels ? new Thickness(0, 4, 0, 0) : new Thickness(0);
        Layout.Width = _models.Count > 0 ? 590 : 280;
        Layout.Height = Math.Clamp(56 + 36 * _models.Count + 7 * (catalog.Services.Count - 1), previewHeight, 410);
        Scroll.ChangeView(null, 0, null, true);
    }

    private void HideDetail()
    {
        _preview = _selectedLevel = null;
        _options.Clear();
        Levels.Children.Clear();
        Detail.Visibility = Visibility.Collapsed;
    }

    private void ShowDetail(Button row, AiService service, string model, AiThinkingSettings? settings,
        Func<string?, bool> select)
    {
        if (_preview == row) return;
        HideDetail();
        _preview = row;
        Title.Text = model;
        Subtitle.Text = $"{service.Label} · {service.Name}";
        ToolTipService.SetToolTip(Subtitle, service.BaseUrl);
        ThinkingSection.Visibility = settings == null ? Visibility.Collapsed : Visibility.Visible;
        if (settings != null) AddLevels(settings, select);
        Detail.Visibility = Visibility.Visible;
        DetailScroll.ChangeView(null, 0, null, true);
        PlaceDetail();
    }

    private void AddLevels(AiThinkingSettings settings, Func<string?, bool> select)
    {
        var selected = settings.Options.FirstOrDefault(o => o.Value == settings.SelectedValue) ?? settings.Options[0];
        StackPanel? line = null;
        double used = 0;
        Action<bool>? markCurrent = null;
        foreach (var option in settings.Options)
        {
            var current = option == selected;
            var button = new Button { Style = (Style)Resources[current ? "CurrentLevel" : "Level"], MaxWidth = 264 };
            var content = new Grid { IsHitTestVisible = false, Padding = new Thickness(0, 7, 0, 7) };
            content.Children.Add(new TextBlock { Text = option.Label, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            var dot = new TextBlock { Text = "●", FontSize = 7, Height = 9, Margin = new Thickness(0, 0, 0, -8),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom };
            content.Children.Add(dot);
            button.Content = content;
            SetActionCursor(button);
            void Mark(bool isCurrent)
            {
                dot.Opacity = isCurrent ? 1 : 0;
                button.Style = (Style)Resources[isCurrent ? "CurrentLevel" : "Level"];
                AutomationProperties.SetName(button, $"思考强度 {option.Label}" + (isCurrent ? "，已选中" : ""));
            }
            Mark(current);
            button.Click += (_, _) =>
            {
                if (!select(option.Value)) return;
                markCurrent?.Invoke(false);
                Mark(true);
                markCurrent = Mark;
                _selectedLevel = button;
            };
            if (current) { _selectedLevel = button; markCurrent = Mark; }
            button.Measure(new Windows.Foundation.Size(264, double.PositiveInfinity));
            if (line == null || used + button.DesiredSize.Width > 268)
            {
                line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
                Levels.Children.Add(line);
                used = 0;
            }
            used += button.DesiredSize.Width + 2;
            line.Children.Add(button);
            _options.Add(button);
        }
    }

    private void PlaceDetail()
    {
        if (_preview == null || !_preview.IsLoaded) return;
        var y = _preview.TransformToVisual(Layout).TransformPoint(default).Y;
        if (y + _preview.ActualHeight <= 0 || y > Layout.ActualHeight) { HideDetail(); return; }
        // Offsetting the border with a margin reduces its available height on lower rows.
        DetailOffset.Y = Math.Clamp(y, 0, Math.Max(0, Layout.ActualHeight - Detail.ActualHeight));
    }

    private void Navigate(object sender, KeyRoutedEventArgs args)
    {
        if (args.OriginalSource is not Button button) return;
        Button? target = null;
        var model = _models.IndexOf(button);
        var level = _options.IndexOf(button);
        if (model >= 0)
        {
            if (args.Key == VirtualKey.Left) target = _selectedLevel;
            if (args.Key == VirtualKey.Up && model > 0) target = _models[model - 1];
            if (args.Key == VirtualKey.Down) target = model + 1 < _models.Count ? _models[model + 1] : Manage;
        }
        else if (button == Manage && args.Key == VirtualKey.Up) target = _models.LastOrDefault();
        else if (level >= 0)
        {
            if (args.Key == VirtualKey.Left && level > 0) target = _options[level - 1];
            if (args.Key == VirtualKey.Right) target = level + 1 < _options.Count ? _options[level + 1] : _preview;
            if (args.Key == VirtualKey.Escape) target = _preview;
        }
        if (target != null) args.Handled = target.Focus(FocusState.Keyboard);
    }

    private void ManageClick(object sender, RoutedEventArgs args) => _manage?.Invoke();

    private static readonly InputCursor Hand = InputSystemCursor.Create(InputSystemCursorShape.Hand);
    private static readonly InputCursor Arrow = InputSystemCursor.Create(InputSystemCursorShape.Arrow);

    private void SetActionCursor(Button button)
    {
        button.PointerEntered += (_, args) => SetPointer(args, Hand);
        button.PointerExited += (_, args) => SetPointer(args, Arrow);
        void SetPointer(PointerRoutedEventArgs args, InputCursor cursor)
        {
            if (args.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!Layout.IsLoaded) return;
                var island = ContentIsland.GetByVisual(_menuVisual);
                if (island != null) InputPointerSource.GetForIsland(island).Cursor = cursor;
            });
        }
    }
}
