using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatActivityGroup : UserControl
{
    private readonly ChatReveal _reveal;
    private readonly Func<bool> _reduceMotion;
    private readonly List<AiReplyPart> _parts = [];

    internal ChatActivityGroup(Func<bool> reduceMotion)
    {
        InitializeComponent();
        _reduceMotion = reduceMotion;
        _reveal = new ChatReveal(GroupReveal, reduceMotion);
        _reveal.Collapsed += () =>
        {
            foreach (ChatActivityView row in Rows.Children) row.Collapse();
        };
    }

    internal void Update(IReadOnlyList<AiReplyPart> parts, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (i - start == _parts.Count)
            {
                _parts.Add(parts[i]);
                Rows.Children.Add(new ChatActivityView(parts[i], _reduceMotion));
            }
            ((ChatActivityView)Rows.Children[i - start]).Update();
        }
        var tools = _parts.Count(p => p.Kind == AiPartKind.Tool);
        var failed = _parts.Count(p => p.State == AiPartState.Failed);
        Count.Text = tools.ToString();
        Title.Text = tools == 0
            ? _parts.Any(p => p.State == AiPartState.Working) ? "处理中" :
              _parts.Any(p => p.State == AiPartState.Interrupted) ? "已中断" : "已处理"
            : _parts.Any(p => p.Kind == AiPartKind.Tool && !p.ServerTool)
                ? $"工具请求 {tools} 次" : $"执行工具 {tools} 次";
        if (failed > 0) Title.Text += $"，其中 {failed} 次失败";
        UpdateName();
    }

    private void ToggleGroup(object sender, RoutedEventArgs args)
    {
        _reveal.SetExpanded(!_reveal.Expanded, ActualWidth);
        UpdateName();
    }

    private void UpdateName() => AutomationProperties.SetName(GroupToggle,
        $"{Title.Text}，{(_reveal.Expanded ? "收起" : "展开")}过程");
}
