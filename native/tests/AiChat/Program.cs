using Runvoke.WinUI.Core;
using System.Net.Sockets;
using System.Text.Json.Nodes;

static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine(label); }
AiStreamChecks.Run();
Check(!AiOpenCode.IsUsableToolTitle("unknown") && !AiOpenCode.IsUsableToolTitle(" UNKNOWN ") &&
    !AiOpenCode.IsUsableToolTitle(null) && AiOpenCode.IsUsableToolTitle("read"), "ACP unknown tool titles are ignored");
AiAgentChecks.Workspace();
if (args.Contains("--large-workspace")) AiAgentChecks.LargeWorkspace();
static IEnumerable<string> Visible(string text, bool streaming) =>
    AiReplyLayout.Parse(text, streaming).Select(block => string.Concat(block.Spans.Select(s => s.Text)));
Check(Visible("说明\r\n\r\n```text\r\n语言：\r\n\r\n  目标：\r\n```\r\n\r\n比如：", false)
    .SequenceEqual(["说明", "语言：\r\n\r\n  目标：", "比如："]), "fences hide language and outer gaps but keep indentation and internal blank lines");
Check(new[] { "", "`", "``", "```", "```te", "```text\n" }.All(suffix =>
    Visible("说明\n\n" + suffix, true).SequenceEqual(["说明"])),
    "partial opening fence does not flash a language tag or reserve blank lines");
Check(Visible("```cs\n  var s = \"\u0060\u0060\u0060\";\n``", true)
    .SequenceEqual(["  var s = \"```\";"]), "inline backticks survive a fragmented closing fence");
Check(Visible("```\ntext\n```\n```js\n  x()", false)
    .SequenceEqual(["text", "  x()"]), "literal text and unfinished code remain visible");
var sample = """
    给你两个例子。

    ---

    ## 1. 猜数字

    ```python
    if __name__ == "__main__":
        print("**原样**")
    ```

    **运行**：`python game.py`

    ---

    ## 2. 词频

    ~~~python
    print("word")
    ~~~

    - 数据处理
      - Excel
    - Web
    """;
var reply = AiReplyLayout.Parse(sample, false);
Check(reply.Count == 11 && reply[1].Style.Rule && reply[5].Style.Rule &&
    reply[2].Style.Heading == 2 && reply[2].Spans.Single().Text == "1. 猜数字" &&
    reply[3].Style.CodeLanguage == "python" && reply[7].Style.CodeLanguage == "python" &&
    reply[3].Spans.Single().Text.EndsWith("    print(\"**原样**\")") &&
    reply[4].Spans.First().Style == AiTextStyle.Bold && reply[4].Spans.Last().Style == AiTextStyle.Code &&
    reply.Skip(8).Select(b => b.Style.Indent).SequenceEqual([1, 2, 1]), "Python examples, rules, headings and nested lists");
var quote = AiReplyLayout.Parse("> 3. ***一起*** ~~删除~~\n> 4. [x] 已完成", false);
Check(quote[0].Style is { Quote: 1, Marker: "3." } && quote[1].Style.Marker == "☑" &&
    quote[0].Spans[0].Style == (AiTextStyle.Bold | AiTextStyle.Italic) &&
    quote[0].Spans.Last().Style == AiTextStyle.Strike, "quoted ordered list, tasks and combined emphasis");
var rows = AiReplyLayout.Parse("|名称|数量|\n|---|---:|\n|**示例**|2|", false).Single().Rows!;
Check(rows.Count == 2 && rows[0][0].Header && rows[1][0].Spans.Single().Style == AiTextStyle.Bold &&
    rows[1][1].Alignment == Markdig.Extensions.Tables.TableColumnAlign.Right, "table headers, alignment and inline formatting");
var links = AiReplyLayout.Parse("[网页](https://example.org) [文件](file:///c:/temp) ![图](https://example.org/a.png) <script>", false).Single().Spans;
Check(links.Single(s => s.Link != null).Text == "网页" && links.Any(s => s.Text == "图") &&
    links.Any(s => s.Text.Contains("<script>")), "web links only, inert image alt and literal HTML");
Check(Visible(new string('>', 150) + "text", false).Single().EndsWith("text"), "excess nesting falls back to text");
Check(new[] { "**重点", "**重点*", "**重点**" }.All(t =>
    AiReplyLayout.Parse("看 " + t, true).Single().Spans.Last() == new AiSpan("重点", AiTextStyle.Bold)),
    "streamed bold text stays stable through a partial delimiter");
Check(AiReplyLayout.Parse("运行 `python", true).Single().Spans.Last() == new AiSpan("python", AiTextStyle.Code) &&
    Visible("运行 `python", false).Single() == "运行 `python" &&
    Visible(@"\*\*原样", true).Single() == "**原样", "inline preview preserves interrupted and escaped text");
using var ports = new TcpListener(IPAddress.Loopback, 0); ports.Start();
var port = ((IPEndPoint)ports.LocalEndpoint).Port; ports.Stop();
var root = $"http://127.0.0.1:{port}/gateway/v1";
using var listener = new HttpListener(); listener.Prefixes.Add($"http://127.0.0.1:{port}/"); listener.Start();
var directory = Directory.CreateTempSubdirectory("RunvokeChatTest");
var config = Path.Combine(directory.FullName, "settings.json");
var catalog = new AiCatalog(config,new AiCredentials());
var api = new AiTransport();
async Task Serve(Func<HttpListenerRequest,string> body, string contentType, int code = 200)
{
    var ctx = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(5));
    try { var data = Encoding.UTF8.GetBytes(body(ctx.Request)); ctx.Response.StatusCode = code; ctx.Response.ContentType = contentType; await ctx.Response.OutputStream.WriteAsync(data); }
    finally { ctx.Response.Close(); }
}
try
{
    var timingPath = Path.Combine(directory.FullName, "timings.json");
    string SearchKey(string project, string pattern, AgentAccess access = AgentAccess.Full) =>
        AiToolTimings.QueryKey(project, project, access, null, "glob", JsonSerializer.Serialize(new { pattern }))!;
    var timings = new AiToolTimings(timingPath);
    var glob = SearchKey(directory.FullName, "**/*windows*/**");
    var otherGlob = SearchKey(directory.FullName, "*.cs");
    var elapsed = TimeSpan.FromSeconds(5);
    timings.Record(glob, TimeSpan.FromSeconds(9));
    timings.Record(glob, TimeSpan.FromSeconds(10));
    Check(timings.Remaining(glob, elapsed) == null, "the local estimate waits for three comparable samples");
    timings.Record(glob, TimeSpan.FromSeconds(11));
    var reopenedTimings = new AiToolTimings(timingPath);
    Check(reopenedTimings.Remaining(glob, elapsed) == TimeSpan.FromSeconds(5) &&
        reopenedTimings.Remaining(otherGlob, elapsed) == null &&
        reopenedTimings.Remaining(SearchKey(directory.FullName, "**/*windows*/**", AgentAccess.Review), elapsed) == null &&
        reopenedTimings.Remaining(SearchKey(Path.Combine(directory.FullName, "other"), "**/*windows*/**"), elapsed) == null &&
        reopenedTimings.Remaining(glob, TimeSpan.FromSeconds(9)) == null,
        "local history persists, isolates projects, access and search patterns, and drops stale estimates");
    timings.Record(glob, TimeSpan.FromSeconds(45));
    Check(timings.Remaining(glob, elapsed) == null && !File.ReadAllText(timingPath).Contains("windows"),
        "unstable durations stay unknown and the local history stores no raw search pattern");
    File.Delete(timingPath);
    foreach (var protocol in Enum.GetValues<AiProtocol>())
    {
        var key = "test-only-" + Guid.NewGuid().ToString("N");
        var p = catalog.Save(null,protocol.ToString(),root+"/",protocol,key,["manual"]);
        Check(catalog.Key(p) == key && !File.ReadAllText(config).Contains(key), $"{protocol} isolated credential");
        var server = Serve(r => { if(r.Url!.AbsolutePath != "/gateway/v1/models") throw new Exception("model path"); return "{\"data\":[{\"id\":\"auto\"}]}"; },"application/json");
        var models = await api.ModelsAsync(p,key,default); await server; catalog.SetModels(p,models); p = catalog.Services.Single(s => s.Id == p.Id);
        Check(p.Models.SequenceEqual(new[]{"auto","manual"}),"discovered and manual models coexist");
        catalog.Select(p.Id,"manual");
        var chat = new AiConversation { Draft = "first" };
        var thinking = AiCatalog.DefaultThinking(protocol);
        var expectsThinking = false;
        var thinkingValue = "medium";
        var delta = protocol switch { AiProtocol.Responses => "{\"type\":\"response.output_text.delta\",\"delta\":\"hello\"}", AiProtocol.Anthropic => "{\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"hello\"}}", _ => "{\"choices\":[{\"delta\":{\"content\":\"hello\"}}]}" };
        var reasoning = protocol switch
        {
            AiProtocol.Responses => """{"type":"response.reasoning_summary_text.delta","item_id":"rs_test","delta":"检查测试。"}""",
            AiProtocol.Anthropic => """{"type":"content_block_delta","index":1,"delta":{"type":"thinking_delta","thinking":"检查测试。"}}""",
            _ => """{"choices":[{"delta":{"reasoning_content":"检查测试。"}}]}""",
        };
        var end = protocol switch { AiProtocol.Responses => "{\"type\":\"response.completed\"}", AiProtocol.Anthropic => "{\"type\":\"message_stop\"}", _ => "[DONE]" };
        string Reply(HttpListenerRequest r,int count,bool finish)
        {
            var path = protocol switch { AiProtocol.Responses => "responses", AiProtocol.Anthropic => "messages", _ => "chat/completions" };
            if (r.Url!.AbsolutePath != "/gateway/v1/" + path || r.HttpMethod != "POST") throw new Exception("wrong endpoint");
            if (protocol == AiProtocol.Anthropic ? r.Headers["x-api-key"] != key || r.Headers["anthropic-version"] != "2023-06-01" : r.Headers["Authorization"] != "Bearer "+key) throw new Exception("wrong credential");
            using var doc=JsonDocument.Parse(r.InputStream);
            var msg=doc.RootElement.GetProperty(protocol == AiProtocol.Responses ? "input" : "messages");
            if (msg.GetArrayLength()!=count || doc.RootElement.GetProperty("model").GetString()!="manual") throw new Exception("wrong history or model");
            if (msg.EnumerateArray().Any(item => item.GetProperty("role").GetString() == "system")) throw new Exception("unexpected system prompt");
            if (count == 1 && msg[0].GetProperty("content").GetString() != "first") throw new Exception("normal chat did not send the original text");
            if (expectsThinking)
            {
                var actual = doc.RootElement;
                foreach (var segment in thinking.ParameterPath.Split('.')) actual = actual.GetProperty(segment);
                if (actual.ToString() != thinkingValue) throw new Exception("thinking value was not sent");
                if (protocol == AiProtocol.Responses && doc.RootElement.GetProperty("reasoning").GetProperty("summary").GetString() != "auto") throw new Exception("reasoning summary was not requested");
                foreach (var line in thinking.AdditionalParameters)
                {
                    var separator = line.IndexOf('=');
                    var additional = doc.RootElement;
                    foreach (var segment in line[..separator].Split('.')) additional = additional.GetProperty(segment);
                    var expected = JsonNode.Parse(line[(separator + 1)..])!;
                    if (additional.GetRawText() != expected.ToJsonString()) throw new Exception("additional thinking parameter was not sent");
                }
            }
            else if (doc.RootElement.TryGetProperty("reasoning_effort", out _) || doc.RootElement.TryGetProperty("reasoning", out _) || doc.RootElement.TryGetProperty("output_config", out _))
                throw new Exception("disabled thinking was sent");
            return "data: "+reasoning+"\n\ndata: "+delta+"\n\n"+(finish ? "data: "+end+"\n\n" : "");
        }
        async Task Send(bool retry,int count,bool finish,bool useThinking = false)
        {
            expectsThinking = useThinking;
            var response=Serve(r=>Reply(r,count,finish),"text/event-stream");
            await chat.SendAsync(p,"manual",catalog,api,retry,()=>{},useThinking ? thinking : null,useThinking ? thinkingValue : null); await response;
        }
        await Send(false,1,true); Check(chat.Turns.Single().Answer.ToString()=="hello" && chat.Turns[0].Complete,"stream completed without disabled thinking parameters");
        Check(chat.Turns[0].Parts.First().Kind == AiPartKind.Thinking && chat.Turns[0].Parts.First().Text.ToString() == "检查测试。", "SSE thinking reaches the conversation timeline");
        if (protocol == AiProtocol.Responses)
        {
            const string suggestion = "src-tauri 里具体有哪些模块？";
            var suggestionResponse = Serve(_ => string.Concat(new[]
            {
                reasoning,
                """{"type":"response.output_text.delta","item_id":"msg_hint","content_index":0,"delta":"src-tauri 里"}""",
                """{"type":"response.output_text.delta","item_id":"msg_hint","content_index":0,"delta":"有哪些模块?"}""",
                """{"type":"response.output_text.done","item_id":"msg_hint","content_index":0,"text":"src-tauri 里具体有哪些模块？"}""",
                """{"type":"response.output_item.done","item":{"id":"msg_hint","type":"message","content":[{"type":"output_text","text":"src-tauri 里具体有哪些模块？"}]}}""",
                """{"type":"response.completed","response":{"output":[{"id":"msg_hint","type":"message","content":[{"type":"output_text","text":"src-tauri 里具体有哪些模块？"}]}]}}""",
            }.Select(json => $"data: {json}\n\n")), "text/event-stream");
            var text = await api.ReadTextAsync(p, key, "manual", [new("user", "下一条输入建议")], "只输出建议。", 2000, default);
            await suggestionResponse;
            Check(text == suggestion, "Responses suggestion uses the final text once and excludes thinking");
        }
        thinking = thinking with { Enabled = true };
        catalog.SaveThinking(p,"manual",thinking);
        p = catalog.Save(p.Id,p.Name,root,protocol,"",["manual"]);
        Check(catalog.ThinkingFor(p,"manual").Enabled,"model thinking settings persist when saving the service");
        chat.Draft="second"; await Send(false,3,false,true); Check(!chat.Turns[^1].Complete && chat.Turns[^1].Answer.ToString()=="hello","partial response retains default thinking request");
        thinkingValue = protocol == AiProtocol.Anthropic ? "8192" : "custom-value";
        thinking = thinking with
        {
            ParameterPath = protocol == AiProtocol.Anthropic ? "thinking.budget_tokens" : thinking.ParameterPath,
            Options = [new("自定义", thinkingValue)],
            SelectedValue = thinkingValue,
            AdditionalParameters = protocol == AiProtocol.Anthropic ? ["thinking.type=\"enabled\""] : [],
        };
        catalog.SaveThinking(p,"manual",thinking);
        p = catalog.Services.Single(s => s.Id == p.Id);
        await Send(true,3,true,true); Check(chat.Turns.Count==2 && chat.Turns[^1].Complete,"retry preserves unique turn");
        Check(chat.Turns[^1].Parts.Count == 2 && chat.Turns[^1].Parts[0].Text.ToString() == "检查测试。", "retry replaces old activity instead of duplicating it");
        expectsThinking = false;
        chat.Draft="stop"; var active=chat.SendAsync(p,"manual",catalog,api,false,()=>{}); var pending=await listener.GetContextAsync(); chat.Stop(); await active.WaitAsync(TimeSpan.FromSeconds(3)); pending.Response.Close();
        Check(!chat.Busy && chat.Turns[^1].Status=="已停止","stopped in flight");
        Check(chat.Turns[^1].Outcome == ReplyOutcome.Stopped && !chat.Turns[^1].Execution.IsRunning &&
            chat.Turns[^1].Execution.Elapsed > TimeSpan.Zero, "stopping finalizes the elapsed request time");
        Check(chat.Turns[^2].Outcome == ReplyOutcome.Success && chat.Turns[^2].Execution.Elapsed > TimeSpan.Zero &&
            !chat.Turns[^2].Execution.IsRunning, "retry records its own successful execution");
        var denied=Serve(_=>key,"text/plain",401);
        try { await api.ModelsAsync(p,key,default); throw new Exception("expected denial"); } catch(AiException error) { Check(!error.Message.Contains(key) && p.Models.Count()==2,"safe auth error preserves cached models"); } await denied;
        try { catalog.Save(p.Id,p.Name,"https://example.invalid/v1",protocol,"",[]); throw new Exception("unsafe key reuse"); } catch(AiException) { }
        var toolEvent = protocol switch
        {
            AiProtocol.Responses => """{"type":"response.output_item.done","item":{"id":"fc_test","type":"function_call","name":"search","arguments":"{}","status":"completed"}}""",
            AiProtocol.Anthropic => """{"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"tool_test","name":"search","input":{"q":"test"}}}""",
            _ => """{"choices":[{"delta":{"tool_calls":[{"index":0,"id":"tool_test","function":{"name":"search","arguments":"{}"}}]}}]}""",
        };
        chat.Draft = "tool request";
        var toolResponse = Serve(_ => "data: " + toolEvent + "\n\ndata: " + end + "\n\n", "text/event-stream");
        await chat.SendAsync(p, "manual", catalog, api, false, () => {}); await toolResponse;
        Check(chat.Turns[^1].Answer.Length == 0 && chat.Turns[^1].Parts.Single().State == AiPartState.Requested && chat.Turns[^1].Status.Contains("尚未接入"), "tool-only replies remain visible with an honest execution status");
    }
    var readBack=new AiCatalog(config,new AiCredentials());
    Check(readBack.Services.Count==3 && readBack.SelectedModel=="manual","same URL profiles and selection survive restart");
    Check(readBack.Services.All(service => readBack.ThinkingFor(service,"manual").Enabled && readBack.ThinkingFor(service,"manual").SelectedValue == (service.Protocol == AiProtocol.Anthropic ? "8192" : "custom-value")),"custom thinking options survive restart");
    var target = readBack.Services.First();
    var other = readBack.Services.Last();
    var previous = readBack.ThinkingFor(other, "manual").SelectedValue;
    var settings = readBack.ThinkingFor(target, "manual");
    const string effort = "second-level";
    readBack.SaveThinking(target, "manual", settings with { Options = [.. settings.Options, new("第二档", effort)] });
    readBack.Select(other.Id, "manual");
    readBack.SelectThinking(target.Id, "manual", effort);
    readBack.SelectThinking(target.Id, "manual", settings.SelectedValue!);
    Check(readBack.ThinkingFor(readBack.Services.First(), "manual").SelectedValue == settings.SelectedValue, "repeat selection uses current settings");
    readBack.SelectThinking(target.Id, "manual", effort);
    var reloaded = new AiCatalog(config, new AiCredentials());
    Check(reloaded.SelectedService == other.Id && reloaded.SelectedModel == "manual" &&
        reloaded.ThinkingFor(reloaded.Services.First(), "manual").SelectedValue == effort &&
        reloaded.ThinkingFor(reloaded.Services.Last(), "manual").SelectedValue == previous,
        "picking effort preserves active service and same-name model on another service");
    reloaded.Select(target.Id, "manual");
    Check(reloaded.SelectedService == target.Id && reloaded.ThinkingFor(reloaded.Services.First(), "manual").SelectedValue == effort,
        "explicit model selection retains its saved effort");
    var legacyJson = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
    foreach (var service in legacyJson["Services"]!.AsArray()) service!.AsObject().Remove("Thinking");
    File.WriteAllText(config, legacyJson.ToJsonString());
    var legacy = new AiCatalog(config,new AiCredentials());
    Check(legacy.Services.All(service => !legacy.ThinkingFor(service,"manual").Enabled),"older service settings default to no thinking options");
    if (args.Contains("--opencode")) await AiAgentChecks.Run(listener, root);
}
finally { foreach(var p in catalog.Services.ToArray()) catalog.Remove(p.Id); File.Delete(config); directory.Delete(); }
