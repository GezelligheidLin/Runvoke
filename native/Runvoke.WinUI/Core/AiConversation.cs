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
    internal const int ToolTimingThresholdSeconds = 5;
    public long? ToolStartedAt { get; set; }
    public string? ToolTimingKey { get; set; }
    public bool ToolTimingExcluded { get; set; }
    private string? _toolCompletionHint;
    public string? ToolCompletionHint
    {
        get => State == AiPartState.Working ? _toolCompletionHint : null;
        set => _toolCompletionHint = value;
    }

    internal static string FormatToolCompletionHint(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return "完成时间待定";
        var seconds = (int)Math.Ceiling(remaining.TotalSeconds);
        var minutes = seconds / 60;
        var duration = minutes > 0 ? $"{minutes} 分 {seconds % 60} 秒" : $"{seconds} 秒";
        return $"预计约 {duration}后完成";
    }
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
    public AiReplyPart? Apply(AiStreamUpdate update)
    {
        var part = Parts.FirstOrDefault(item => item.Id == update.Id && item.Kind == update.Kind);
        if (part is null)
        {
            if (update.Kind != AiPartKind.Tool && update.Text.Length == 0) return null;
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
        return part;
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
            void RefreshStream()
            {
                if (lastUpdate.ElapsedMilliseconds >= 40) { changed(); lastUpdate.Restart(); }
            }
            void Receive(AiStreamUpdate part)
            {
                cancel.Token.ThrowIfCancellationRequested();
                turn.Apply(part);
                RefreshStream();
            }
            if (agent != null)
            {
                turn.Status = agent.Access == AgentAccess.Full ? "正在打开项目…" : "正在准备项目副本…";
                changed();
                var key = catalog.Key(service);
                using var timing = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                var timingToken = timing.Token;
                string? workingDirectory = null;
                int? snapshotFileCount = null;
                try
                {
                    turn.Scope = await AiOpenCode.Run(service, model, key, history, agent, update =>
                    {
                        turn.Status = "正在处理…";
                        if (update.Kind != AiPartKind.Tool || !update.Id.StartsWith("acp-tool-", StringComparison.Ordinal))
                        {
                            Receive(update);
                            return;
                        }
                        cancel.Token.ThrowIfCancellationRequested();
                        var part = turn.Apply(update)!;
                        if (update.ToolNeedsApproval)
                        {
                            part.ToolTimingExcluded = true;
                            part.ToolTimingKey = null;
                            part.ToolCompletionHint = null;
                        }
                        var started = part.ToolStartedAt == null && update.ToolStarted && part.State == AiPartState.Working;
                        if (started) part.ToolStartedAt = Stopwatch.GetTimestamp();
                        if (part.ToolStartedAt is not { } start)
                        {
                            RefreshStream();
                            return;
                        }
                        if (!part.ToolTimingExcluded && workingDirectory != null && part.Name.Length > 0 &&
                            (update.Snapshot || update.Name != null || started))
                            part.ToolTimingKey = AiToolTimings.QueryKey(agent.Directory, workingDirectory, agent.Access,
                                snapshotFileCount, part.Name, part.Text.ToString());
                        if (part.State != AiPartState.Working)
                        {
                            part.ToolStartedAt = null;
                            var duration = Stopwatch.GetElapsedTime(start);
                            if (part.State == AiPartState.Complete && part.ToolTimingKey is { } timingKey)
                                catalog.ToolTimings.Record(timingKey, duration);
                            if (duration.TotalSeconds >= AiReplyPart.ToolTimingThresholdSeconds)
                            {
                                changed();
                                lastUpdate.Restart();
                                return;
                            }
                        }
                        else if (started)
                            _ = ObserveToolTimingAsync(part, start, catalog.ToolTimings, changed, timingToken);
                        RefreshStream();
                    }, cancel.Token, turn.Execution, thinking, thinkingValue, (directory, count) =>
                    {
                        workingDirectory = directory;
                        snapshotFileCount = count;
                    });
                }
                finally { timing.Cancel(); }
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

    private static async Task ObserveToolTimingAsync(AiReplyPart part, long start,
        AiToolTimings timings, Action changed, CancellationToken token)
    {
        try
        {
            var threshold = TimeSpan.FromSeconds(AiReplyPart.ToolTimingThresholdSeconds);
            await Task.Delay(threshold, token);
            while (part.State == AiPartState.Working && !token.IsCancellationRequested)
            {
                var remaining = part.ToolTimingKey is { } key ? timings.Remaining(key, Stopwatch.GetElapsedTime(start)) : null;
                var hint = AiReplyPart.FormatToolCompletionHint(remaining ?? TimeSpan.Zero);
                if (part.ToolCompletionHint != hint)
                {
                    part.ToolCompletionHint = hint;
                    changed();
                }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
