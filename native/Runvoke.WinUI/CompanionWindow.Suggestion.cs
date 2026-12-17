using Microsoft.UI.Dispatching;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI;

public sealed partial class CompanionWindow
{
    private string? _suggestion;
    private DispatcherQueueTimer? _suggestionTimer;
    private CancellationTokenSource? _suggestionWork;

    private bool SuggestionAllowed() =>
        !_closed && _model != null && Profile != null && !Session.Busy &&
        (_agentFolder != null || Session.Turns.Any(turn => turn.Complete));

    private void ScheduleSuggestion()
    {
        if (_closed) return;
        _suggestionTimer?.Stop();
        CancelSuggestionWork();
        _suggestion = null;
        UpdatePlaceholder();
        if (!SuggestionAllowed()) return;
        if (_suggestionTimer is null)
        {
            _suggestionTimer = DispatcherQueue.CreateTimer();
            _suggestionTimer.Interval = TimeSpan.FromMilliseconds(900);
            _suggestionTimer.IsRepeating = false;
            _suggestionTimer.Tick += (_, _) => StartSuggestionWork();
        }
        _suggestionTimer.Start();
    }

    private void ClearSuggestion()
    {
        _suggestionTimer?.Stop();
        CancelSuggestionWork();
        _suggestion = null;
        UpdatePlaceholder();
    }

    private void DisposeSuggestion()
    {
        _suggestionTimer?.Stop();
        CancelSuggestionWork();
        _suggestion = null;
    }

    private void CancelSuggestionWork()
    {
        try { _suggestionWork?.Cancel(); } catch { }
        _suggestionWork = null;
    }

    private void StartSuggestionWork()
    {
        if (_closed || _suggestion != null || !SuggestionAllowed()) return;
        CancelSuggestionWork();
        var cancel = new CancellationTokenSource();
        _suggestionWork = cancel;
        _ = GenerateSuggestionAsync(cancel);
    }

    private async Task GenerateSuggestionAsync(CancellationTokenSource cancel)
    {
        try
        {
            if (_closed || Profile is not { } profile || _model is not { } model || Session.Busy) return;
            if (BuildSuggestionContext() is not { } history) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            var text = new StringBuilder();
            // No thinking settings are passed: the hint must stay cheap and fast.
            await foreach (var part in _api.Stream(profile, _catalog.Key(profile), model, history, deadline.Token,
                instructions: SuggestionInstructions()))
            {
                if (part.Kind != AiPartKind.Text) continue;
                text.Append(part.Text);
                if (text.Length >= 2000) break;
            }
            if (_closed || cancel.IsCancellationRequested || !ReferenceEquals(cancel, _suggestionWork)) return;
            _suggestion = SanitizeSuggestion(text.ToString());
            UpdatePlaceholder();
        }
        catch
        {
            // Placeholder hints are best effort; failures keep the default text.
        }
        finally
        {
            if (ReferenceEquals(cancel, _suggestionWork)) _suggestionWork = null;
            cancel.Dispose();
        }
    }

    private List<AiMessage>? BuildSuggestionContext()
    {
        var turns = Session.Turns.Where(turn => turn.Complete).TakeLast(3).ToList();
        if (turns.Count == 0 && _agentFolder == null) return null;
        var history = new List<AiMessage>();
        foreach (var turn in turns)
        {
            history.Add(new("user", Truncate(turn.Question, 300)));
            history.Add(new("assistant", Truncate(turn.Answer.ToString(), 600)));
        }
        history.Add(new("user", "请直接给出下一条输入建议。"));
        return history;
    }

    private string SuggestionInstructions()
    {
        var project = _agentFolder is { } folder
            ? $"当前对话关联本机项目目录「{FolderName(folder)}」。" : string.Empty;
        return "你是聊天输入建议助手。根据给出的对话，用用户的口吻猜测用户接下来最可能输入的一个问题或指令。" +
            "只输出这一句建议：单行中文，不超过30个字，不加引号、序号、前缀或解释，不要回答问题或续写对话。" + project;
    }

    private static string FolderName(string folder)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        return name.Length == 0 ? folder : name;
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private static string? SanitizeSuggestion(string raw)
    {
        var line = raw.Split(['\r', '\n']).Select(part => part.Trim()).FirstOrDefault(part => part.Length > 0);
        if (line is null) return null;
        line = line.Trim().Trim('"', '\'', '“', '”', '‘', '’', '「', '」', '`', '*', ' ');
        foreach (var prefix in (string[])["例如：", "例如:", "建议：", "建议:", "问题：", "问题:"])
        {
            if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
            line = line[prefix.Length..].TrimStart();
            break;
        }
        if (line.Length > 40) line = line[..40];
        line = line.TrimEnd('，', ',', '；', ';').Trim();
        if (line is "请直接给出下一条输入建议" or "请直接给出下一条输入建议。") return null;
        return line.Length == 0 ? null : line;
    }

    private void UpdatePlaceholder()
    {
        Composer.PlaceholderText = _suggestion is { Length: > 0 } suggestion
            ? $"{suggestion}（Tab 填入）" : "有什么可以帮你？";
    }

    private bool TryAcceptSuggestion()
    {
        if (_suggestion is not { Length: > 0 } suggestion || Composer.Text.Length != 0 || Session.Busy) return false;
        _suggestion = null;
        Composer.Text = suggestion;
        Composer.SelectionStart = Composer.Text.Length;
        UpdatePlaceholder();
        return true;
    }
}
