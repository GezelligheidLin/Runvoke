using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI.Controls;

public sealed partial class ChatTurnView : UserControl
{
    private readonly ChatTurn _turn;
    private readonly Func<Task> _retry;
    private readonly Func<bool> _reduceMotion;
    private readonly Action<ChatTurn> _edit;
    private readonly List<AiReplyPart> _rendered = [];
    private readonly Dictionary<AiReplyPart, ChatStreamText> _text = [];
    private readonly ScalarTransition _questionActionsFade = new() { Duration = TimeSpan.FromMilliseconds(160) };
    private bool _generating;
    private bool _questionHovered;

    internal ChatTurnView(ChatTurn turn, Func<Task> retry, Func<bool> reduceMotion, Action<ChatTurn> edit)
    {
        InitializeComponent();
        _turn = turn;
        _retry = retry;
        _reduceMotion = reduceMotion;
        _edit = edit;
        Question.Text = turn.Question;
        SizeChanged += (_, args) => Bubble.MaxWidth = Math.Max(1, args.NewSize.Width * 0.85);
    }

    internal void Update(bool generating, bool canRetry, bool busy, bool restoring = false)
    {
        var animate = !restoring && (generating || (_generating && _turn.Complete)) && !_reduceMotion();
        if (generating != _generating || restoring) UpdateExecution();
        _generating = generating;
        if (_rendered.Count > _turn.Parts.Count || !_rendered.SequenceEqual(_turn.Parts.Take(_rendered.Count)))
        {
            Reply.Children.Clear();
            _rendered.Clear();
            _text.Clear();
        }
        // Each text block ends the preceding group, keeping the stream's original order.
        var child = 0;
        for (var index = 0; index < _turn.Parts.Count; child++)
        {
            var part = _turn.Parts[index];
            if (part.Kind == AiPartKind.Text)
            {
                if (!_text.TryGetValue(part, out var text))
                {
                    text = new ChatStreamText();
                    _text.Add(part, text);
                    Reply.Children.Add(text.Panel);
                }
                var last = index == _turn.Parts.Count - 1;
                text.Update(part, generating && last, animate && last);
                index++;
                continue;
            }
            var start = index;
            while (index < _turn.Parts.Count && _turn.Parts[index].Kind != AiPartKind.Text) index++;
            if (child == Reply.Children.Count) Reply.Children.Add(new ChatActivityGroup(_reduceMotion));
            ((ChatActivityGroup)Reply.Children[child]).Update(_turn.Parts, start, index);
        }
        while (_rendered.Count < _turn.Parts.Count) _rendered.Add(_turn.Parts[_rendered.Count]);
        Status.Text = _turn.Status;
        Status.Visibility = Status.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Copy.IsEnabled = _turn.Answer.Length > 0;
        Retry.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
        QuestionEdit.IsEnabled = !busy;
        TimeLabel.Text = generating ? "正在回复…" : _turn.FinishedAt?.ToLocalTime().ToString("HH:mm") ?? string.Empty;
    }

    private void ShowExecution(object sender, RoutedEventArgs args) => UpdateExecution();

    private void UpdateExecution()
    {
        ExecutionModel.Text = _turn.Model;
        SuccessBadge.Visibility = _turn.Complete ? Visibility.Visible : Visibility.Collapsed;
        OtherOutcome.Text = _turn.Outcome switch
        {
            ReplyOutcome.Running => "进行中",
            ReplyOutcome.Stopped => "已停止",
            ReplyOutcome.Incomplete => "未完成",
            ReplyOutcome.Failed => "失败",
            _ => ""
        };
        var elapsed = _turn.Execution.Elapsed;
        ElapsedLabel.Text = _turn.IsProject ? "项目执行耗时" : "模型请求耗时";
        ElapsedValue.Text = FormatElapsed(elapsed);
        CallsLabel.Text = _turn.IsProject ? "工具调用" : "模型请求";
        var count = _turn.IsProject
            ? _turn.Parts.Count(part => part.Kind == AiPartKind.Tool && !part.Id.StartsWith("publish:", StringComparison.Ordinal))
            : elapsed == TimeSpan.Zero ? 0 : 1;
        CallsValue.Text = $"{count} 次";
        ScopeLabel.Text = _turn.Scope;
        ScopeLabel.Visibility = _turn.Scope.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed == TimeSpan.Zero ? "未开始" :
        elapsed.TotalSeconds < 1 ? $"{Math.Ceiling(elapsed.TotalMilliseconds)} 毫秒" :
        elapsed.TotalHours >= 1 ? $"{(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分 {elapsed.Seconds} 秒" :
        elapsed.TotalMinutes >= 1 ? $"{elapsed.Minutes} 分 {elapsed.Seconds} 秒" :
        $"{elapsed.TotalSeconds:0.#} 秒";

    private void ShowQuestionActions(object sender, PointerRoutedEventArgs args)
    {
        _questionHovered = true;
        UpdateQuestionActions();
    }

    private void HideQuestionActions(object sender, PointerRoutedEventArgs args)
    {
        _questionHovered = false;
        UpdateQuestionActions();
    }

    private void QuestionActionFocusChanged(object sender, RoutedEventArgs args) => UpdateQuestionActions();

    private void UpdateQuestionActions()
    {
        var visible = _questionHovered || QuestionCopy.FocusState == FocusState.Keyboard || QuestionEdit.FocusState == FocusState.Keyboard;
        QuestionActions.OpacityTransition = _reduceMotion() ? null : _questionActionsFade;
        QuestionActions.Opacity = visible ? 1 : 0;
        QuestionActions.IsHitTestVisible = visible;
    }

    private async void CopyQuestion(object sender, RoutedEventArgs args) => await QuestionFeedback.CopyAsync(_turn.Question);

    private void EditQuestionClick(object sender, RoutedEventArgs args) => _edit(_turn);

    private async void CopyAnswer(object sender, RoutedEventArgs args) => await Feedback.CopyAsync(_turn.Answer.ToString());

    private async void RetryAnswer(object sender, RoutedEventArgs args) => await _retry();

}
