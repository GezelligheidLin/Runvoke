using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Runvoke.WinUI.Core;
using Windows.System;
using Windows.UI.Core;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatReplyBlock : UserControl
{
    private readonly AiBlockStyle _style;
    private readonly ChatTextBlock? _text;
    private readonly List<ChatTextBlock> _cells = [];
    private readonly bool _table;
    private string _code = "";

    internal ChatReplyBlock(AiReplyBlock block, int gap)
    {
        InitializeComponent();
        _style = block.Style;
        _table = block.Rows != null;
        Margin = new Thickness(Math.Clamp(_style.Indent - 1, 0, 5) * 18, gap, 0, 0);
        if (_style.Quote > 0)
        {
            Quote.BorderThickness = new Thickness(3, 0, 0, 0);
            Quote.Padding = new Thickness(Math.Min(_style.Quote, 4) * 10, 0, 0, 0);
        }
        if (_style.Indent > 0)
        {
            Marker.Text = _style.Marker;
            if (_style.Marker is "☑" or "☐")
                Marker.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Symbol");
            Marker.MinWidth = 16;
            Marker.Margin = new Thickness(0, 0, 5, 0);
        }
        if (_style.Rule) FindName(nameof(Rule));
        else if (_table)
        {
            FindName(nameof(TableScroll));
            Cells.AddHandler(UIElement.PointerWheelChangedEvent,
                new PointerEventHandler((_, args) => Wheel(args, TableScroll)), true);
        }
        else
        {
            _text = new ChatTextBlock(_style);
            if (_style.CodeLanguage is { } language)
            {
                FindName(nameof(Code));
                LanguageLabel.Text = language.Length > 0 ? language : "代码";
                CodeBody.Content = _text;
                _text.AddHandler(UIElement.PointerWheelChangedEvent,
                    new PointerEventHandler((_, args) => Wheel(args, CodeBody)), true);
            }
            else Body.Content = _text;
        }
    }

    internal bool Matches(AiReplyBlock block) => _style == block.Style && _table == (block.Rows != null);

    internal void Update(AiReplyBlock block, bool animate)
    {
        if (block.Rows != null) UpdateTable(block.Rows, animate);
        else if (_text != null)
        {
            if (_style.CodeLanguage != null) _code = block.Spans[0].Text;
            _text.Update(block.Spans, animate);
        }
    }

    internal void Finish()
    {
        _text?.Finish();
        foreach (var cell in _cells) cell.Finish();
    }

    private void UpdateTable(List<List<AiCell>> rows, bool animate)
    {
        var columns = rows.Max(row => row.Count);
        if (Cells.ColumnDefinitions.Count != columns || rows.Count < Cells.RowDefinitions.Count)
        {
            Cells.Children.Clear();
            Cells.ColumnDefinitions.Clear();
            Cells.RowDefinitions.Clear();
            _cells.Clear();
            for (var c = 0; c < columns; c++)
                Cells.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        for (var r = 0; r < rows.Count; r++)
        {
            if (r == Cells.RowDefinitions.Count)
                Cells.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < columns; c++)
            {
                var cell = c < rows[r].Count ? rows[r][c] : new AiCell([], null, false);
                var index = r * columns + c;
                if (index == _cells.Count)
                {
                    var view = new ChatTextBlock(_style, cell);
                    Grid.SetRow(view, r);
                    Grid.SetColumn(view, c);
                    Cells.Children.Add(view);
                    _cells.Add(view);
                }
                _cells[index].Update(cell.Spans, animate && r == rows.Count - 1 && c == columns - 1);
            }
        }
    }

    private void Wheel(PointerRoutedEventArgs args, ScrollViewer scroller)
    {
        var delta = args.GetCurrentPoint(scroller).Properties.MouseWheelDelta;
        if (delta == 0) return;
        // Intercept at the content so the horizontal-only viewer never maps plain wheel to sideways scrolling.
        args.Handled = true;
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        if (shift && scroller.ScrollableWidth > 0)
        {
            scroller.ChangeView(scroller.HorizontalOffset - delta / 2.0, null, null, true);
            return;
        }
        for (DependencyObject? current = scroller; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ScrollViewer outer && !ReferenceEquals(outer, scroller))
            {
                outer.ChangeView(null, outer.VerticalOffset - delta / 2.0, null, true);
                return;
            }
        }
    }

    private async void CopyCode(object sender, RoutedEventArgs args) => await Feedback.CopyAsync(_code);
}
