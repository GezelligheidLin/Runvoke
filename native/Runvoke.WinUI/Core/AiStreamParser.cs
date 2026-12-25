namespace Runvoke.WinUI.Core;

internal enum AiPartKind { Text, Thinking, Tool }
internal enum AiPartState { Working, Complete, Requested, Failed, Interrupted }

internal sealed record AiStreamUpdate(AiPartKind Kind, string Id, string Text = "", string? Name = null,
    AiPartState? State = null, bool Snapshot = false, bool ServerTool = false, string? Result = null,
    bool ToolStarted = false, bool ToolNeedsApproval = false);

/// <summary>Normalizes public streaming content; opaque reasoning signatures are deliberately ignored.</summary>
internal sealed class AiStreamParser(AiProtocol protocol)
{
    private readonly Dictionary<string, (string Name, bool Server)> _tools = [];
    private readonly Dictionary<string, string> _blocks = [];
    private string? _chatKind;
    private int _chatRun;
    public bool Complete { get; private set; }
    private static string? S(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object &&
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Index(JsonElement e, string name) => e.TryGetProperty(name, out var value) ? value.ToString() : "0";
    private static string Raw(JsonElement e, string name) => e.TryGetProperty(name, out var value) ? value.GetRawText() : string.Empty;
    private string ChatId(string kind)
    {
        if (_chatKind != kind) { _chatKind = kind; _chatRun++; }
        return $"chat:{kind}:{_chatRun}";
    }

    public IEnumerable<AiStreamUpdate> Read(JsonElement e)
    {
        var type = S(e, "type") ?? string.Empty;
        if (e.TryGetProperty("error", out _) || type is "error" or "response.failed" or "response.incomplete")
            throw new AiException("服务中断了回复，可以重试。");
        var updates = protocol switch
        {
            AiProtocol.Responses => Responses(e, type),
            AiProtocol.Anthropic => Anthropic(e, type),
            _ => Chat(e),
        };
        foreach (var update in updates)
        {
            if (_tools.Count > 512) throw new AiException("回复中的工具调用过多。");
            yield return update;
        }
    }

    private IEnumerable<AiStreamUpdate> Chat(JsonElement e)
    {
        if (!e.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) yield break;
        var choice = choices[0];
        if (choice.TryGetProperty("delta", out var delta))
        {
            var thinking = S(delta, "reasoning_content") ?? S(delta, "reasoning");
            if (!string.IsNullOrEmpty(thinking)) yield return new(AiPartKind.Thinking, ChatId("thinking"), thinking);
            if (S(delta, "content") is { Length: > 0 } text) yield return new(AiPartKind.Text, ChatId("text"), text);
            if (delta.TryGetProperty("tool_calls", out var tools) && tools.ValueKind == JsonValueKind.Array)
            {
                _chatKind = "tool";
                foreach (var tool in tools.EnumerateArray())
                {
                    var id = "chat:tool:" + Index(tool, "index");
                    tool.TryGetProperty("function", out var function);
                    var name = S(function, "name");
                    if (name is not null) _tools[id] = (name, false);
                    yield return new(AiPartKind.Tool, id, S(function, "arguments") ?? "", name, ServerTool: false);
                }
            }
            // Older compatible endpoints still emit a single function_call.
            if (delta.TryGetProperty("function_call", out var legacy))
            {
                _chatKind = "tool";
                yield return new(AiPartKind.Tool, "chat:legacy", S(legacy, "arguments") ?? "", S(legacy, "name"));
            }
        }
    }

    private IEnumerable<AiStreamUpdate> Responses(JsonElement e, string type)
    {
        var id = S(e, "item_id") ?? "response:" + Index(e, "output_index");
        if (type is "response.output_text.delta" or "response.refusal.delta")
            yield return new(AiPartKind.Text, id + ":text:" + Index(e, "content_index"), S(e, "delta") ?? "");
        else if (type is "response.output_text.done" or "response.refusal.done")
            yield return new(AiPartKind.Text, id + ":text:" + Index(e, "content_index"), S(e, "text") ?? S(e, "refusal") ?? "", Snapshot: true);
        else if (type is "response.reasoning_summary_text.delta" or "response.reasoning_text.delta")
            yield return new(AiPartKind.Thinking, id + ":" + (type.Contains("summary") ? "summary:" + Index(e, "summary_index") : "reasoning"), S(e, "delta") ?? "");
        else if (type is "response.reasoning_summary_text.done" or "response.reasoning_text.done")
            yield return new(AiPartKind.Thinking, id + ":" + (type.Contains("summary") ? "summary:" + Index(e, "summary_index") : "reasoning"), S(e, "text") ?? "", State: AiPartState.Complete, Snapshot: true);
        else if ((type is "response.output_item.added" or "response.output_item.done") && e.TryGetProperty("item", out _))
        {
            foreach (var update in ResponseItem(e.GetProperty("item"), type.EndsWith(".done", StringComparison.Ordinal))) yield return update;
        }
        else if (type is "response.function_call_arguments.delta" or "response.function_call_arguments.done" or
            "response.mcp_call_arguments.delta" or "response.mcp_call_arguments.done")
        {
            _tools.TryGetValue(id, out var tool);
            yield return new(AiPartKind.Tool, id, S(e, type.EndsWith(".done", StringComparison.Ordinal) ? "arguments" : "delta") ?? "",
                tool.Name, type.EndsWith(".done", StringComparison.Ordinal) && !tool.Server ? AiPartState.Requested : null,
                Snapshot: type.EndsWith(".done", StringComparison.Ordinal), ServerTool: tool.Server);
        }
        else if (type.StartsWith("response.", StringComparison.Ordinal) && _tools.TryGetValue(id, out var known) && known.Server)
        {
            var phase = type.Split('.').Last();
            yield return new(AiPartKind.Tool, id, Name: known.Name, ServerTool: true,
                State: phase == "completed" ? AiPartState.Complete : phase == "failed" ? AiPartState.Failed : AiPartState.Working);
        }
        if (type == "response.completed")
        {
            if (e.TryGetProperty("response", out var response) && response.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                foreach (var item in output.EnumerateArray())
                    foreach (var update in ResponseItem(item, true)) yield return update;
            Complete = true;
        }
    }

    private IEnumerable<AiStreamUpdate> ResponseItem(JsonElement item, bool done)
    {
        var id = S(item, "id");
        var type = S(item, "type") ?? string.Empty;
        if (id is null) yield break;
        if (type == "reasoning" && item.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var part in summary.EnumerateArray())
                yield return new(AiPartKind.Thinking, id + ":summary:" + index++, S(part, "text") ?? "", State: done ? AiPartState.Complete : null, Snapshot: true);
        }
        else if (type == "message" && done && item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var part in content.EnumerateArray())
            {
                var text = S(part, "text") ?? S(part, "refusal");
                if (text is not null) yield return new(AiPartKind.Text, id + ":text:" + index, text, Snapshot: true);
                index++;
            }
        }
        else if (type == "function_call" || type.EndsWith("_call", StringComparison.Ordinal))
        {
            var server = type != "function_call";
            var name = S(item, "name") ?? type;
            _tools[id] = (name, server);
            var state = S(item, "status") switch
            {
                "failed" => AiPartState.Failed,
                "incomplete" => AiPartState.Interrupted,
                "in_progress" => AiPartState.Working,
                "completed" => server ? AiPartState.Complete : AiPartState.Requested,
                _ => done ? server ? AiPartState.Complete : AiPartState.Requested : AiPartState.Working,
            };
            var args = S(item, "arguments") ?? (item.TryGetProperty("action", out var action) ? action.GetRawText() : "");
            yield return new(AiPartKind.Tool, id, args, name, state, Snapshot: true, ServerTool: server,
                Result: item.TryGetProperty("output", out var output) ? output.GetRawText() : null);
        }
    }

    private IEnumerable<AiStreamUpdate> Anthropic(JsonElement e, string type)
    {
        var id = "anthropic:" + Index(e, "index");
        if (type == "content_block_start" && e.TryGetProperty("content_block", out var block))
        {
            var kind = S(block, "type") ?? string.Empty;
            if (_blocks.Count >= 512) throw new AiException("回复的内容分段过多。");
            _blocks[id] = kind;
            if (kind == "thinking") yield return new(AiPartKind.Thinking, id, S(block, "thinking") ?? "");
            else if (kind == "redacted_thinking") yield return new(AiPartKind.Thinking, id, "服务未公开此段思考内容。", State: AiPartState.Complete);
            else if (kind == "text") yield return new(AiPartKind.Text, id, S(block, "text") ?? "");
            else if (kind is "tool_use" or "server_tool_use")
            {
                var name = S(block, "name") ?? "工具";
                var server = kind == "server_tool_use";
                _tools[id] = (name, server);
                // Initial input is usually {}, with the actual JSON arriving as deltas.
                var input = Raw(block, "input");
                yield return new(AiPartKind.Tool, id, input == "{}" ? "" : input, name, ServerTool: server);
                if (S(block, "id") is { } callId) _tools[callId] = (id, server);
            }
            else if (kind.EndsWith("_tool_result", StringComparison.Ordinal) && S(block, "tool_use_id") is { } callId && _tools.TryGetValue(callId, out var link))
            {
                var result = Raw(block, "content");
                var failed = result.Contains("\"error_code\"", StringComparison.Ordinal) || block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
                yield return new(AiPartKind.Tool, link.Name, State: failed ? AiPartState.Failed : AiPartState.Complete, ServerTool: true, Result: result);
            }
        }
        else if (type == "content_block_delta" && e.TryGetProperty("delta", out var delta))
        {
            var kind = S(delta, "type");
            if (kind == "text_delta") yield return new(AiPartKind.Text, id, S(delta, "text") ?? "");
            else if (kind == "thinking_delta") yield return new(AiPartKind.Thinking, id, S(delta, "thinking") ?? "");
            else if (kind == "input_json_delta")
            {
                _tools.TryGetValue(id, out var tool);
                yield return new(AiPartKind.Tool, id, S(delta, "partial_json") ?? "", tool.Name, ServerTool: tool.Server);
            }
        }
        else if (type == "content_block_stop")
        {
            if (_tools.TryGetValue(id, out var tool))
                yield return new(AiPartKind.Tool, id, Name: tool.Name, State: tool.Server ? AiPartState.Working : AiPartState.Requested, ServerTool: tool.Server);
            else if (_blocks.GetValueOrDefault(id) is "thinking" or "redacted_thinking")
                yield return new(AiPartKind.Thinking, id, State: AiPartState.Complete);
        }
        Complete = type == "message_stop";
    }
}
