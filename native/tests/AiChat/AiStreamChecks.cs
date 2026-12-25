using Runvoke.WinUI.Core;

internal static class AiStreamChecks
{
    private static void Check(bool ok, string label)
    {
        if (!ok) throw new Exception(label);
        Console.WriteLine(label);
    }

    private static ChatTurn Decode(AiProtocol protocol, params string[] events)
    {
        var parser = new AiStreamParser(protocol);
        var turn = new ChatTurn("fixture", "fixture-model");
        foreach (var json in events)
        {
            using var document = JsonDocument.Parse(json);
            foreach (var update in parser.Read(document.RootElement)) turn.Apply(update);
        }
        return turn;
    }

    internal static void Run()
    {
        var chat = Decode(AiProtocol.ChatCompletions,
            """{"choices":[{"delta":{"reasoning_content":"先检查"}}]}""",
            """{"choices":[{"delta":{"reasoning_content":"数据。"}}]}""",
            """{"choices":[{"delta":{"content":"正在查询。"}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_a","function":{"name":"search","arguments":"{\"q\":"}},{"index":1,"id":"call_b","function":{"name":"read","arguments":"{}"}}]}}]}""",
            """{"choices":[{"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"test\"}"}}]}}]}""",
            """{"choices":[{"delta":{"reasoning":"继续检查。"}}]}""");
        chat.FinishParts(true);
        Check(chat.Parts.Select(part => part.Kind).SequenceEqual(new[] { AiPartKind.Thinking, AiPartKind.Text, AiPartKind.Tool, AiPartKind.Tool, AiPartKind.Thinking }), "compatible timeline preserves thinking/text/parallel tools order");
        Check(chat.Answer.ToString() == "正在查询。" && chat.Parts[0].Text.ToString() == "先检查数据。", "thinking stays out of answer and copied text");
        Check(chat.Parts[2].Name == "search" && chat.Parts[2].Text.ToString() == "{\"q\":\"test\"}" && chat.Parts[2].State == AiPartState.Requested, "fragmented client tool arguments are assembled without claiming execution");

        var responses = Decode(AiProtocol.Responses,
            """{"type":"response.reasoning_summary_text.delta","item_id":"rs_1","summary_index":0,"delta":"检查来源。"}""",
            """{"type":"response.reasoning_summary_text.done","item_id":"rs_1","summary_index":0,"text":"检查来源。"}""",
            """{"type":"response.output_item.added","item":{"id":"ws_1","type":"web_search_call","status":"in_progress"}}""",
            """{"type":"response.web_search_call.searching","item_id":"ws_1"}""",
            """{"type":"response.output_item.done","item":{"id":"ws_1","type":"web_search_call","status":"completed","action":{"type":"search","query":"test"}}}""",
            """{"type":"response.output_text.delta","item_id":"msg_1","content_index":0,"delta":"结果。"}""",
            """{"type":"response.output_text.done","item_id":"msg_1","content_index":0,"text":"结果。"}""",
            """{"type":"response.completed","response":{"output":[{"id":"rs_1","type":"reasoning","summary":[{"type":"summary_text","text":"检查来源。"}]},{"id":"ws_1","type":"web_search_call","status":"completed","action":{"type":"search","query":"test"}},{"id":"msg_1","type":"message","content":[{"type":"output_text","text":"结果。"}]}]}}""");
        Check(responses.Parts.Count == 3 && responses.Answer.ToString() == "结果。" && responses.Parts[0].Text.ToString() == "检查来源。", "Responses final snapshots do not duplicate streaming content");
        Check(responses.Parts[1].ServerTool && responses.Parts[1].State == AiPartState.Complete && responses.Parts[1].Text.ToString().Contains("test"), "Responses hosted tool retains action and completed status");
        var function = Decode(AiProtocol.Responses,
            """{"type":"response.output_item.added","item":{"id":"fc_1","type":"function_call","name":"lookup","arguments":""}}""",
            """{"type":"response.function_call_arguments.delta","item_id":"fc_1","delta":"{\"id\":1}"}""",
            """{"type":"response.function_call_arguments.done","item_id":"fc_1","arguments":"{\"id\":1}"}""",
            """{"type":"response.output_item.done","item":{"id":"fc_1","type":"function_call","name":"lookup","arguments":"{\"id\":1}","status":"completed"}}""");
        Check(function.Parts.Count == 1 && function.Parts[0].Text.ToString() == "{\"id\":1}" && function.Parts[0].State == AiPartState.Requested, "Responses completed function item is a request, not an execution");

        var anthropic = Decode(AiProtocol.Anthropic,
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"检查资料。"}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"opaque-not-for-display"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"server_tool_use","id":"srv_1","name":"web_search","input":{}}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"query\":\"test\"}"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"web_search_tool_result","tool_use_id":"srv_1","content":[{"type":"web_search_result","title":"fixture"}]}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"content_block_start","index":3,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":3,"delta":{"type":"text_delta","text":"结论。"}}""",
            """{"type":"content_block_stop","index":3}""",
            """{"type":"message_stop"}""");
        Check(anthropic.Parts.Count == 3 && anthropic.Answer.ToString() == "结论。" && anthropic.Parts[0].Text.ToString() == "检查资料。", "Anthropic text/thinking blocks stay separate and signatures remain hidden");
        Check(anthropic.Parts[1].Text.ToString() == "{\"query\":\"test\"}" && anthropic.Parts[1].Result.Contains("fixture") && anthropic.Parts[1].State == AiPartState.Complete, "Anthropic server tool correlates streamed input and results");
        var stopped = Decode(AiProtocol.Anthropic,
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"尚未结束"}}""");
        stopped.FinishParts(false);
        Check(stopped.Parts.Single().State == AiPartState.Interrupted && stopped.Answer.Length == 0, "stopping preserves partial thinking and marks it interrupted");
        var hidden = Decode(AiProtocol.Anthropic,
            """{"type":"content_block_start","index":0,"content_block":{"type":"redacted_thinking","data":"opaque-hidden"}}""");
        Check(!hidden.Parts.Single().Text.ToString().Contains("opaque-hidden"), "redacted thinking displays only an availability notice");
        Check(AiReplyPart.FormatToolCompletionHint(TimeSpan.FromSeconds(79.5)) == "预计约 1 分 20 秒后完成" &&
            AiReplyPart.FormatToolCompletionHint(TimeSpan.FromSeconds(8)) == "预计约 8 秒后完成" &&
            AiReplyPart.FormatToolCompletionHint(TimeSpan.FromMilliseconds(1)) == "预计约 1 秒后完成" &&
            AiReplyPart.FormatToolCompletionHint(TimeSpan.Zero) == "完成时间待定",
            "remaining time displays minutes and seconds and returns to unknown when the estimate expires");
        var runningTool = new AiReplyPart(new(AiPartKind.Tool, "tool", ServerTool: true))
        { ToolCompletionHint = "预计约 8 秒后完成" };
        Check(runningTool.ToolCompletionHint != null, "running tool displays the completion estimate");
        foreach (var state in new[] { AiPartState.Complete, AiPartState.Failed, AiPartState.Interrupted })
        {
            runningTool.State = state;
            Check(runningTool.ToolCompletionHint == null, $"the completion estimate disappears when the tool is {state}");
        }
    }
}
