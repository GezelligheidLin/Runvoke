namespace Runvoke.WinUI.Core;

internal sealed class AiReplyPart(AiStreamUpdate update)
{
    public AiPartKind Kind { get; } = update.Kind;
    public string Id { get; } = update.Id;
    public string Name { get; set; } = string.Empty;
    public bool ServerTool { get; set; }
    public StringBuilder Text { get; } = new();
    public string Result { get; set; } = string.Empty;
    public AiPartState State { get; set; } = AiPartState.Working;
    public int Version { get; set; }
}

internal enum ReplyOutcome { Running, Success, Stopped, Incomplete, Failed }

internal sealed class ChatTurn(string question, string model)
{
    public string Question { get; } = question;
    public string Model { get; set; } = model;
    public StringBuilder Answer { get; } = new();
    public List<AiReplyPart> Parts { get; } = [];
    public string Status { get; set; } = string.Empty;
    public DateTimeOffset? FinishedAt { get; set; }
    public ReplyOutcome Outcome { get; set; }
    public bool Complete => Outcome == ReplyOutcome.Success;
    public Stopwatch Execution { get; } = new();
    public bool IsProject { get; set; }
    public string Scope { get; set; } = string.Empty;

    /// <summary>Keeps stream order and reconciles final snapshots without duplicating deltas.</summary>
    public void Apply(AiStreamUpdate update)
    {
        var part = Parts.FirstOrDefault(item => item.Id == update.Id && item.Kind == update.Kind);
        if (part is null)
        {
            if (update.Kind != AiPartKind.Tool && update.Text.Length == 0) return;
            if (Parts.Count >= 512) throw new AiException("回复的内容分段过多。");
            part = new(update);
            Parts.Add(part);
            foreach (var previous in Parts.Where(item => item.Kind == AiPartKind.Thinking && item != part && item.State == AiPartState.Working))
            {
                previous.State = AiPartState.Complete;
                previous.Version++;
            }
        }
        var nextLength = update.Snapshot ? update.Text.Length : part.Text.Length + update.Text.Length;
        var total = Parts.Sum(item => item.Text.Length + item.Result.Length) - part.Text.Length + nextLength - part.Result.Length + (update.Result?.Length ?? part.Result.Length);
        if (total > 4_000_000) throw new AiException("回复内容过长，已保留收到的内容。");
        if (update.Snapshot) part.Text.Clear();
        part.Text.Append(update.Text);
        if (update.Name is { Length: > 0 }) part.Name = update.Name;
        part.ServerTool |= update.ServerTool;
        if (update.Result is not null) part.Result = update.Result;
        if (update.State is { } state) part.State = state;
        part.Version++;
        if (part.Kind == AiPartKind.Text)
        {
            if (!update.Snapshot && part == Parts[^1]) Answer.Append(update.Text);
            else
            {
                Answer.Clear();
                foreach (var text in Parts.Where(item => item.Kind == AiPartKind.Text)) Answer.Append(text.Text);
            }
        }
    }

    public void FinishParts(bool success)
    {
        foreach (var part in Parts.Where(part => part.State == AiPartState.Working))
        {
            part.State = !success ? AiPartState.Interrupted : part.Kind == AiPartKind.Tool
                ? part.ServerTool ? AiPartState.Interrupted : AiPartState.Requested : AiPartState.Complete;
            part.Version++;
        }
    }
}

internal sealed class AiConversation
{
    public string Draft { get; set; } = string.Empty;
    public ChatTurn? EditingTurn { get; set; }
    public List<ChatTurn> Turns { get; } = [];
    public bool Busy => _request is not null;
    private CancellationTokenSource? _request;
    public void Stop() => _request?.Cancel();

    public async Task SendAsync(AiService service, string model, AiCatalog catalog, AiTransport api, bool retry, Action changed,
        AiThinkingSettings? thinking = null, string? thinkingValue = null, AgentRequest? agent = null)
    {
        if (Busy || !service.Models.Contains(model)) return;
        ChatTurn turn;
        if (retry)
        {
            if (Turns.Count == 0 || Turns[^1].Complete) return;
            turn = Turns[^1]; turn.Answer.Clear(); turn.Parts.Clear(); turn.Status = string.Empty; turn.Model = model;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Draft)) return;
            turn = new(Draft.Trim(), model); Turns.Add(turn); Draft = string.Empty;
        }
        using var cancel = new CancellationTokenSource();
        turn.FinishedAt = null;
        turn.Outcome = ReplyOutcome.Running;
        turn.Execution.Reset();
        turn.IsProject = agent != null;
        turn.Scope = string.Empty;
        _request = cancel;
        var streamFinished = false;
        changed();
        try
        {
            var history = new List<AiMessage>();
            foreach (var old in Turns.Where(t => t.Complete))
            {
                history.Add(new("user", old.Question)); history.Add(new("assistant", old.Answer.ToString()));
            }
            history.Add(new("user", turn.Question));
            var lastUpdate = Stopwatch.StartNew();
            void Receive(AiStreamUpdate part)
            {
                cancel.Token.ThrowIfCancellationRequested();
                turn.Apply(part);
                if (lastUpdate.ElapsedMilliseconds >= 40) { changed(); lastUpdate.Restart(); }
            }
            if (agent != null)
            {
                turn.Status = agent.Access == AgentAccess.Full ? "正在打开项目…" : "正在准备项目副本…";
                changed();
                turn.Scope = await AiOpenCode.Run(service, model, catalog.Key(service), history, agent, part =>
                {
                    turn.Status = "正在处理…";
                    Receive(part);
                }, cancel.Token, turn.Execution, thinking, thinkingValue);
                turn.Status = string.Empty;
            }
            else
            {
                await foreach (var part in api.Stream(service, catalog.Key(service), model, history, cancel.Token, thinking, thinkingValue, turn.Execution))
                    Receive(part);
            }
            cancel.Token.ThrowIfCancellationRequested();
            streamFinished = true;
            turn.Outcome = ReplyOutcome.Incomplete;
            if (turn.Parts.Any(part => part.Kind == AiPartKind.Tool && !part.ServerTool))
                turn.Status = "模型请求调用工具，当前尚未接入本地工具执行。";
            else if (turn.Answer.Length == 0) turn.Status = "已结束，服务未返回正文。";
            else turn.Outcome = ReplyOutcome.Success;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { turn.Outcome = ReplyOutcome.Stopped; turn.Status = "已停止"; }
        catch (Exception error) { turn.Outcome = ReplyOutcome.Failed; turn.Status = AiTransport.Describe(error); }
        finally
        {
            turn.Execution.Stop();
            var published = turn.Parts.Count(part => part.Id.StartsWith("publish:") && part.Name == "已写入项目");
            if (published > 0)
                turn.Status += turn.Status.Length == 0 ? $"已写入 {published} 个文件" : $"（已写入 {published} 个文件）";
            turn.FinishParts(streamFinished);
            turn.FinishedAt = DateTimeOffset.Now;
            _request = null;
            changed();
        }
    }
}
