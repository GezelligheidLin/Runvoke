using System.Text.Json.Nodes;
using System.Formats.Tar;
using System.IO.Compression;

namespace Runvoke.WinUI.Core;

/// <summary>One ACP child per turn. The child has no Runvoke RPC tools or inherited provider configuration.</summary>
internal static class AiOpenCode
{
    internal const string Version = "1.19.6";
    internal static readonly string BundledExecutable = Path.Combine(AppContext.BaseDirectory, "tools", "opencode.exe");
    internal static readonly string Executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Runvoke", "tools", "opencode-" + Version, "node_modules", "opencode-windows-x64", "bin", "opencode.exe");
    private const string Checksum = "9A735720499BFAED8FC62DB6F45123AEBFF929F33AF885038068E8068DA51CF5";

    internal static bool IsUsableToolTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title) && !string.Equals(title.Trim(), "unknown", StringComparison.OrdinalIgnoreCase);

    internal static async Task Install()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Executable)!);
        var file = Executable + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (File.Exists(BundledExecutable))
            {
                await using (var source = File.OpenRead(BundledExecutable))
                await using (var destination = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    if (source.Length != 213026184) throw new AiException("随应用提供的项目工具长度不正确。");
                    await source.CopyToAsync(destination);
                    destination.Position = 0;
                    if (Convert.ToHexString(await SHA256.HashDataAsync(destination)) != Checksum)
                        throw new AiException("随应用提供的项目工具校验失败。");
                }
                File.Move(file, Executable, true);
                return;
            }
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var token = timeout.Token;
            var url = $"https://registry.npmjs.org/opencode-windows-x64/-/opencode-windows-x64-{Version}.tgz";
            await using var payload = await client.GetStreamAsync(url, token);
            await using var gzip = new GZipStream(payload, CompressionMode.Decompress);
            await using var archive = new TarReader(gzip);
            while (await archive.GetNextEntryAsync(false, token) is { } entry)
            {
                if (entry.Name != "package/bin/opencode.exe" || entry.DataStream == null) continue;
                if (entry.Length != 213026184) break;
                await using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    await entry.DataStream.CopyToAsync(stream, token);
                    stream.Position = 0;
                    if (Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) != Checksum) break;
                }
                File.Move(file, Executable);
                return;
            }
            throw new AiException("项目工具下载校验失败。");
        }
        finally { File.Delete(file); }
    }

    internal static async Task<string> Run(AiService service, string model, string key, List<AiMessage> history,
        AgentRequest request, Action<AiStreamUpdate> output, CancellationToken token, Stopwatch? execution = null,
        AiThinkingSettings? thinking = null, string? thinkingValue = null, Action<string, int?>? measureToolsIn = null)
    {
        if (!File.Exists(Executable)) throw new AiException($"未安装项目工具 {Version}，请重新选择项目。");
        if (model.IndexOfAny(['{', '}', '\r', '\n']) >= 0)
            throw new AiException("模型名称包含不支持的字符。");
        using var binary = File.OpenRead(Executable);
        if (Convert.ToHexString(await SHA256.HashDataAsync(binary, token)) != Checksum)
            throw new AiException("项目工具文件校验失败，请重新安装。");
        using var workspace = new AiWorkspace(request.Directory);
        var full = request.Access == AgentAccess.Full;
        if (!full) await Task.Run(() => workspace.Snapshot(token, history.LastOrDefault(m => m.role == "user")?.content ?? ""), token);
        var scope = workspace.IsPartial ? $"本轮仅加载部分目录内容（{workspace.LoadedCount} 个文件）" : "";
        var directory = full ? Path.GetFullPath(request.Directory) : workspace.Work;
        if (!workspace.IsPartial) measureToolsIn?.Invoke(directory, full ? null : workspace.LoadedCount);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        await using var terminal = new AiTerminalBridge(new AiTerminal(request, service, model, key, execution), timeout.Token);
        var start = Configure(workspace, service, model, key, directory, full, terminal.Config, thinking, thinkingValue);
        using var process = Process.Start(start) ?? throw new AiException("项目工具启动失败。");
        process.BeginErrorReadLine();
        try
        {
            var client = new AcpClient(process, output, timeout.Token, request, execution);
            await client.Prompt(directory, history, scope);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }

        token.ThrowIfCancellationRequested();
        if (full) return scope;
        var changes = await Task.Run(() => workspace.Changes(token), token);
        foreach (var change in changes)
        {
            token.ThrowIfCancellationRequested();
            var allowed = request.CanPublish(change) || await request.Review(change, token);
            token.ThrowIfCancellationRequested();
            if (allowed) workspace.Publish(change);
            output(new(AiPartKind.Tool, "publish:" + change.Path, change.Path, allowed ? "已写入项目" : "已跳过",
                AiPartState.Complete, ServerTool: true));
        }
        return scope;
    }

    private static ProcessStartInfo Configure(AiWorkspace project, AiService service, string model, string key, string directory, bool full, object terminal, AiThinkingSettings? thinking, string? thinkingValue)
    {
        var url = AiCatalog.Normalize(service.BaseUrl);
        if (new Uri(url).AbsolutePath == "/") url += "/v1";
        var npm = service.Protocol switch
        {
            AiProtocol.Anthropic => "@ai-sdk/anthropic",
            AiProtocol.Responses => "@ai-sdk/openai",
            _ => "@ai-sdk/openai-compatible"
        };
        var permission = new Dictionary<string, string>
        {
            ["*"] = "deny", ["read"] = "allow", ["list"] = "allow", ["glob"] = "allow", ["grep"] = "allow",
            ["edit"] = "allow", ["external_directory"] = full ? "allow" : "ask",
            ["webfetch"] = full ? "allow" : "ask", ["terminal_powershell"] = "allow"
        };
        const string variantId = "runvoke-reasoning";
        var modelConfig = new Dictionary<string, object?> { ["name"] = model };
        var reasoning = ThinkingOptions(service, thinking, thinkingValue);
        if (reasoning.Count > 0)
            modelConfig["variants"] = new Dictionary<string, object> { [variantId] = reasoning };
        var agent = new Dictionary<string, object?> { ["steps"] = 30 };
        if (reasoning.Count > 0)
        {
            agent["model"] = "runvoke/" + model;
            agent["variant"] = variantId;
        }
        var config = new
        {
            enabled_providers = new[] { "runvoke" },
            model = "runvoke/" + model + (reasoning.Count > 0 ? "#" + variantId : string.Empty), small_model = "runvoke/" + model,
            provider = new { runvoke = new { npm, name = "Runvoke", env = new[] { "RUNVOKE_MODEL_KEY" },
                options = new { baseURL = url }, models = new Dictionary<string, object> { [model] = modelConfig } } },
            mcp = new { terminal },
            permission, snapshot = false, share = "disabled", autoupdate = false, lsp = false, formatter = false,
            agent = new { build = agent }
        };
        var start = new ProcessStartInfo(Executable)
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = directory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("acp");
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "COMSPEC", "SystemDrive", "PATHEXT" })
            start.Environment[name] = Environment.GetEnvironmentVariable(name);
        start.Environment["PATH"] = Environment.SystemDirectory;
        foreach (var name in new[] { "HOME", "USERPROFILE", "TEMP", "TMP", "LOCALAPPDATA", "APPDATA" })
            start.Environment[name] = project.Home;
        foreach (var name in new[] { "XDG_CONFIG_HOME", "XDG_STATE_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME" })
            start.Environment[name] = Path.Combine(project.Home, name);
        foreach (var flag in new[] { "DISABLE_AUTOUPDATE", "DISABLE_MODELS_FETCH", "DISABLE_DEFAULT_PLUGINS",
            "DISABLE_PROJECT_CONFIG", "DISABLE_CLAUDE_CODE", "DISABLE_EXTERNAL_SKILLS", "DISABLE_LSP_DOWNLOAD" })
            start.Environment["OPENCODE_" + flag] = "1";
        start.Environment["RUNVOKE_MODEL_KEY"] = key.Length > 0 ? key : "local";
        start.Environment["OPENCODE_CONFIG_CONTENT"] = JsonSerializer.Serialize(config);
        return start;
    }

    private static JsonObject ThinkingOptions(AiService service, AiThinkingSettings? thinking, string? value)
    {
        var options = new JsonObject();
        if (thinking is not { Enabled: true } || value is null ||
            !thinking.Options.Any(option => option.Value == value)) return options;
        foreach (var line in thinking.AdditionalParameters ?? [])
        {
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            try { SetPath(options, line[..separator], JsonNode.Parse(line[(separator + 1)..])); }
            catch (JsonException) { }
        }
        var parsed = ParseValue(value);
        switch (service.Protocol)
        {
            case AiProtocol.ChatCompletions when thinking.ParameterPath == "reasoning_effort":
                options["reasoningEffort"] = parsed;
                break;
            case AiProtocol.Responses when thinking.ParameterPath == "reasoning.effort":
                options["reasoningEffort"] = parsed;
                if (thinking.AdditionalParameters?.Any(line => line.StartsWith("reasoning.summary=", StringComparison.Ordinal)) != true)
                    options["reasoningSummary"] = "auto";
                break;
            case AiProtocol.Anthropic when thinking.ParameterPath == "output_config.effort":
                options["effort"] = parsed;
                break;
            default:
                if (!string.IsNullOrWhiteSpace(thinking.ParameterPath))
                    SetPath(options, thinking.ParameterPath, parsed);
                break;
        }
        return options;
    }

    private static void SetPath(JsonObject target, string path, JsonNode? value)
    {
        var segments = path.Split('.');
        var current = target;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (current[segments[index]] is not JsonObject child)
            {
                child = new JsonObject();
                current[segments[index]] = child;
            }
            current = child;
        }
        current[segments[^1]] = value;
    }

    private static JsonNode? ParseValue(string value)
    {
        try { return JsonNode.Parse(value); }
        catch (JsonException) { return JsonValue.Create(value); }
    }

    private sealed class AcpClient(Process child, Action<AiStreamUpdate> output, CancellationToken token,
        AgentRequest request, Stopwatch? execution)
    {
        private int _id;
        private int _part;
        private AiPartKind? _last;
        private readonly Dictionary<string, string> _toolNames = new(StringComparer.Ordinal);
        internal async Task Prompt(string directory, List<AiMessage> history, string scope)
        {
            await Call("initialize", new { protocolVersion = 1, clientCapabilities = new { } });
            var session = await Call("session/new", new { cwd = directory, mcpServers = Array.Empty<object>() });
            var sessionId = session?["sessionId"]?.GetValue<string>() ?? throw new AiException("项目工具未创建会话。");
            var prompt = new StringBuilder(request.Access == AgentAccess.Full
                ? "你在实际项目目录工作。文件编辑直接生效，可按用户要求访问其他文件及网页。\n"
                : "请用相对路径在项目临时副本中工作。实际写入由 Runvoke 决定。仅在用户明确要求时访问项目外路径，须先获批准。\n");
            prompt.AppendLine("终端工具 terminal_powershell 在真实项目目录运行。每次只提交一条 PowerShell 命令。禁止拼接多条命令或绕过审批，不要在命令中传递密钥。");
            if (scope.Length != 0)
                prompt.AppendLine(scope + "。空目录或缺少文件可能是未加载。请勿声称已检查全部内容，缺少目标时请用户在消息中明确指定相对路径。");
            foreach (var message in history) prompt.AppendLine($"{message.role}: {message.content}");
            // Exclude workspace preparation, manual approval and publishing from the prompt duration.
            execution?.Start();
            try
            {
                var end = await Call("session/prompt", new { sessionId, prompt = new[] { new { type = "text", text = prompt.ToString() } } });
                if (end?["stopReason"]?.ToString() != "end_turn") throw new AiException("请求未正常完成，请检查已执行的操作。");
            }
            finally { execution?.Stop(); }
        }

        private async Task<JsonNode?> Call(string method, object args)
        {
            var id = ++_id;
            await Send(new { jsonrpc = "2.0", id, method, @params = args });
            while (await child.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.Length > 8_000_000) throw new AiException("项目工具返回的事件过大。");
                var packet = JsonNode.Parse(line);
                if (packet?["method"] is { } callback)
                {
                    if (packet["id"] is { } callId)
                    {
                        if (callback.ToString() == "session/request_permission")
                            await Respond(callId, packet["params"]);
                        else await Send(new { jsonrpc = "2.0", id = callId, error = new { code = -32601, message = "Unsupported" } });
                    }
                    else if (callback.ToString() == "session/update" && packet["params"]?["update"] is { } update) Update(update);
                    continue;
                }
                if (packet?["id"]?.ToString() != id.ToString()) continue;
                if (packet["error"] != null) throw new AiException($"项目工具请求失败（{method}），请检查模型、服务和工具支持。");
                return packet["result"];
            }
            throw new AiException("项目工具已断开，请检查已执行的操作。");
        }

        private async Task Respond(JsonNode id, JsonNode? args)
        {
            var option = (args?["options"] as JsonArray)?.FirstOrDefault(o => o?["kind"]?.ToString() == "allow_once")?["optionId"]?.ToString();
            var call = args?["toolCall"];
            var input = call?["rawInput"];
            var target = call?["kind"]?.ToString() switch
            {
                "fetch" => input?["url"]?.ToString(),
                "other" => input?["filepath"]?.ToString() ?? input?["parentDir"]?.ToString(),
                _ => null
            };
            var allowed = false;
            if (option != null && request.ApproveTool != null && !string.IsNullOrWhiteSpace(target) &&
                !target.Any(char.IsControl) && target.Length <= 2048)
            {
                var web = call?["kind"]?.ToString() == "fetch";
                var description = web ? $"访问网页\n{target}\n\n网址可能包含项目数据，网页内容会发送给模型。"
                    : $"访问项目副本以外的路径\n{target}\n\n本次操作可能读取或直接修改真实文件。修改立即生效，无法通过停止撤销。";
                if (call?["toolCallId"] is { } toolId)
                    output(new(AiPartKind.Tool, "acp-tool-" + toolId, "", ServerTool: true, ToolNeedsApproval: true));
                execution?.Stop();
                try { allowed = await request.ApproveTool(description, token); }
                finally { execution?.Start(); }
            }
            token.ThrowIfCancellationRequested();
            object outcome = allowed ? new { outcome = "selected", optionId = option } : new { outcome = "cancelled" };
            await Send(new { jsonrpc = "2.0", id, result = new { outcome } });
        }

        private Task Send(object packet) => child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(packet).AsMemory(), token);

        private void Update(JsonNode update)
        {
            var type = update["sessionUpdate"]?.ToString();
            if (type is "agent_message_chunk" or "agent_thought_chunk" && update["content"]?["text"] is { } text)
            {
                var kind = type == "agent_message_chunk" ? AiPartKind.Text : AiPartKind.Thinking;
                if (_last != kind) _part++;
                _last = kind;
                output(new(kind, $"acp-{_part}", text.ToString()));
            }
            else if (type is "tool_call" or "tool_call_update" && update["toolCallId"] is { } id)
            {
                _last = AiPartKind.Tool;
                var status = update["status"]?.ToString();
                var state = status switch
                {
                    "completed" => AiPartState.Complete, "failed" => AiPartState.Failed, _ => (AiPartState?)null
                };
                var input = ToolInput(update);
                var result = ToolOutput(update);
                var key = id.ToString();
                var title = update["title"]?.ToString();
                string? name = null;
                if (IsUsableToolTitle(title) && !_toolNames.ContainsKey(key))
                {
                    // ACP may first emit a tool_call_update and later replace the title with a path.
                    _toolNames[key] = title!;
                    name = title;
                }
                output(new(AiPartKind.Tool, "acp-tool-" + key, input ?? "", name,
                    state, Snapshot: input != null, ServerTool: true, Result: result, ToolStarted: status == "in_progress"));
            }
        }

        private static string? ToolInput(JsonNode update)
        {
            var input = update["rawInput"];
            if (input is null || input is not JsonObject && input is not JsonArray) return null;
            if (input is JsonObject obj && obj.Count == 0) return null;
            return input.ToJsonString();
        }

        private static string? ToolOutput(JsonNode update)
        {
            var texts = (update["content"] as JsonArray)?.Select(item =>
            {
                if (item?["type"]?.ToString() != "content") return null;
                var block = item["content"];
                return block?["type"]?.ToString() == "text" ? block["text"]?.ToString() : null;
            }).Where(text => !string.IsNullOrWhiteSpace(text)).ToArray() ?? [];
            if (texts.Length > 0) return string.Join("\n", texts);
            var output = update["rawOutput"];
            if (output is null) return null;
            return output is JsonValue && output.GetValueKind() == JsonValueKind.String
                ? output.GetValue<string>()
                : output.ToJsonString();
        }
    }
}
