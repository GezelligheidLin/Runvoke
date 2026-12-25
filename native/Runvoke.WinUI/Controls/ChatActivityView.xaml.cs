using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatActivityView : UserControl
{
    private readonly AiReplyPart _part;
    private readonly ChatReveal _reveal;
    private int _version = -1;
    private string? _completionHint;

    internal ChatActivityView(AiReplyPart part, Func<bool> reduceMotion)
    {
        InitializeComponent();
        _part = part;
        _reveal = new ChatReveal(Reveal, reduceMotion);
        Preview.IsTextTrimmedChanged += (_, _) => UpdateTooltip();
    }

    internal void Update()
    {
        var partChanged = _version != _part.Version;
        var hint = _part.ToolCompletionHint;
        if (!partChanged && _completionHint == hint) return;
        _version = _part.Version;
        _completionHint = hint;
        var thinking = _part.Kind == AiPartKind.Thinking;
        Heading.Text = thinking ? _part.State switch
        {
            AiPartState.Working => "正在思考",
            AiPartState.Complete => "已思考",
            _ => "思考已中断",
        } : ToolStateText();
        ActivityIcon.Glyph = _part.State switch
        {
            AiPartState.Complete => "\uE930",
            AiPartState.Failed or AiPartState.Interrupted => "\uE783",
            _ => thinking ? "\uEA80" : "\uE90F",
        };
        var summary = thinking ? Regex.Replace(_part.Text.ToString(), @"\s+", " ").Trim() : _part.Name;
        if (hint is not null)
            summary = summary.Length == 0 ? hint : $"{hint} · {summary}";
        Preview.Text = summary.Length == 0 ? string.Empty : "· " + summary;
        if (!thinking) ToolState.Text = hint is null ? Heading.Text : $"{Heading.Text} · {hint}";
        UpdateTooltip();
        if (partChanged && _reveal.Expanded) UpdateBody();
        UpdateName();
    }

    private void UpdateBody()
    {
        var thinking = _part.Kind == AiPartKind.Thinking;
        Body.Visibility = thinking ? Visibility.Visible : Visibility.Collapsed;
        ToolDetails.Visibility = thinking ? Visibility.Collapsed : Visibility.Visible;
        if (thinking)
        {
            var text = _part.Text.ToString();
            if (Body.Text != text) Body.Text = text;
            return;
        }

        var name = AiOpenCode.IsUsableToolTitle(_part.Name) ? _part.Name! : "工具名称暂不可用";
        var args = _part.Text.Length == 0
            ? _part.State == AiPartState.Working ? "等待服务返回参数…" : "无参数"
            : FormatJson(_part.Text.ToString());
        var result = _part.Result.Length > 0 ? FormatJson(_part.Result) : _part.State switch
        {
            AiPartState.Working when _part.ServerTool => "等待工具返回…",
            AiPartState.Working => "正在生成调用请求，尚未执行。",
            AiPartState.Requested => "未执行。当前普通对话不会自动执行本地工具。",
            AiPartState.Interrupted => "调用已中断，未收到完整结果。",
            AiPartState.Failed => "调用失败，服务未返回详细结果。",
            _ => "调用已完成，服务未提供返回内容。",
        };
        ToolName.Text = name;
        ToolId.Text = _part.Id;
        Parameters.Text = args;
        Result.Text = result;
    }

    private string ToolStateText() => _part.State switch
    {
        AiPartState.Requested => "仅生成请求，未执行",
        AiPartState.Complete => _part.ServerTool ? "执行完成" : "已生成调用请求",
        AiPartState.Failed => "执行失败",
        AiPartState.Interrupted => "执行中断",
        _ => _part.ServerTool ? "正在执行" : "正在生成请求",
    };
    private void UpdateTooltip() =>
        ToolTipService.SetToolTip(Toggle, Preview.IsTextTrimmed ? Preview.Text.TrimStart('·', ' ') : null);

    private void UpdateName() => AutomationProperties.SetName(Toggle,
        $"{Heading.Text} {(_part.Kind == AiPartKind.Tool ? Preview.Text.TrimStart('·', ' ') : "")}，{(_reveal.Expanded ? "收起" : "展开")}详情");

    private void ToggleDetails(object sender, RoutedEventArgs args)
    {
        if (!_reveal.Expanded) UpdateBody();
        _reveal.SetExpanded(!_reveal.Expanded, ActualWidth);
        UpdateName();
    }

    internal void Collapse()
    {
        if (!_reveal.Expanded) return;
        _reveal.SetExpanded(false, ActualWidth, animate: false);
        UpdateName();
    }

    private static string FormatJson(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }
        catch (JsonException) { return value; } // Streaming arguments may still be incomplete JSON.
    }
}
