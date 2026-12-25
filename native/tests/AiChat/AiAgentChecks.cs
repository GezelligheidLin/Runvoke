using Runvoke.WinUI.Core;
using System.Text.Json.Nodes;

internal static class AiAgentChecks
{
    internal static void Workspace()
    {
        var folder = Directory.CreateTempSubdirectory("Agent-test-");
        try
        {
            var source = Path.Combine(folder.FullName, "file.txt");
            File.WriteAllText(source, "first");
            foreach (var file in new[] { ".env", "client.key", "local.secrets.json", "opencode.json" })
                File.WriteAllText(Path.Combine(folder.FullName, file), "fixture");
            using var project = new AiWorkspace(folder.FullName);
            project.Snapshot(default);
            if (Directory.GetFiles(project.Work).Length != 1) throw new Exception("sensitive files copied");
            File.WriteAllText(Path.Combine(project.Work, "file.txt"), "proposed");
            var change = project.Changes(default).Single();
            if (File.ReadAllText(source) != "first") throw new Exception("premature publish");
            File.WriteAllText(source, "manual");
            try { project.Publish(change); throw new Exception("overwrote manual changes"); }
            catch (AiException) { }
            if (File.ReadAllText(source) != "manual") throw new Exception("conflict lost");
            File.Delete(Path.Combine(project.Work, "file.txt"));
            try { project.Changes(default); throw new Exception("accepted deletion"); }
            catch (AiException) { }
            Console.WriteLine("project copy filters sensitive names, isolates changes, rejects conflicts and deletions");
        }
        finally { folder.Delete(true); }
    }

    public static void LargeWorkspace()
    {
        var folder = Directory.CreateTempSubdirectory("RunvokeVolume-");
        var drive = Enumerable.Range('D', 23).Reverse().Select(i => $"{(char)i}:")
            .First(letter => !Directory.GetLogicalDrives().Contains(letter + "\\", StringComparer.OrdinalIgnoreCase));
        bool mapped = false;
        try
        {
            var project = folder.CreateSubdirectory("测试 project");
            var deep = project.CreateSubdirectory("src");
            var target = Path.Combine(deep.FullName, "target.txt");
            File.WriteAllText(target, "before");
            File.WriteAllText(Path.Combine(folder.FullName, "root.txt"), "root");
            var skip = folder.CreateSubdirectory("unrelated");
            File.WriteAllText(Path.Combine(skip.FullName, "skip.txt"), "skip");
            Map(drive, folder.FullName);
            mapped = true;
            using (var volume = new AiWorkspace(drive + "\\"))
            {
                volume.Snapshot(default, $"请修改 \"{drive}\\测试 project\\src\\target.txt\"");
                if (!volume.IsPartial || volume.LoadedCount != 2 || !Directory.Exists(Path.Combine(volume.Work, "unrelated")))
                    throw new Exception("drive root scope");
                File.WriteAllText(Path.Combine(volume.Work, "测试 project", "src", "target.txt"), "after");
                volume.Publish(volume.Changes(default).Single());
                if (File.ReadAllText(target) != "after") throw new Exception("root write failed");
                try { volume.Publish(new(@"unrelated\skip.txt", null, "unexpected")); throw new Exception("overwrote omitted file"); }
                catch (AiException) { }
                Console.WriteLine("drive root listing, selected file, write and omitted-file protection passed");
            }
            var largeText = new string('x', 9000);
            for (var i = 0; i < 12010; i++) File.WriteAllText(Path.Combine(project.FullName, $"{i:D5}.txt"), largeText);
            using var busy = File.Open(Path.Combine(project.FullName, "00000.txt"), FileMode.Open, FileAccess.Read, FileShare.None);
            using var snapshot = new AiWorkspace(project.FullName);
            snapshot.Snapshot(default, "修改 ./src/target.txt");
            if (!snapshot.IsPartial || snapshot.LoadedCount <= 8000 || !File.Exists(Path.Combine(snapshot.Work, "src", "target.txt")) ||
                File.Exists(Path.Combine(snapshot.Work, "00000.txt"))) throw new Exception("partial large snapshot");
            File.WriteAllText(Path.Combine(snapshot.Work, "created.txt"), "ok");
            snapshot.Publish(snapshot.Changes(default).Single());
            Console.WriteLine($"large project with locked file, priority path and new file passed ({snapshot.LoadedCount} files)");
        }
        finally
        {
            if (mapped) Map(drive, "/D");
            folder.Delete(true);
        }

        static void Map(string drive, string path)
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "subst.exe"))
            {
                ArgumentList = { drive, path }, CreateNoWindow = true, UseShellExecute = false
            })!;
            process.WaitForExit();
            if (process.ExitCode != 0) throw new Exception("temporary drive mapping failed");
        }
    }

    public static async Task Run(HttpListener listener, string root)
    {
        var folder = Directory.CreateTempSubdirectory("Agent 测试-");
        var path = Path.Combine(folder.FullName, "sample.txt");
        File.WriteAllText(path, "before");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var outside = Directory.CreateTempSubdirectory("AgentExternal-");
        var external = Path.Combine(outside.FullName, "outside.txt");
        File.WriteAllText(external, "before");
        var mode = "edit";
        var step = 0;
        var fetches = 0;
        var reviews = 0;
        var results = 0;
        var verdict = "SAFE";
        var thinkingSent = false;
        const string command = "Write-Output 'terminal-fixture'";
        var slowCommand = string.Empty;
        var url = root + "/fixture";
        var service = new AiService(Guid.NewGuid(), "fixture", root, AiProtocol.ChatCompletions, "", ["fixture"], []);
        var updates = new List<AiStreamUpdate>();
        var review = new AgentRequest(folder.FullName, AgentAccess.Review, (c, _) =>
            Task.FromResult(c.Path == "sample.txt" && c.Before == "before" && c.After == "after" && File.ReadAllText(path) == "before"));
        async Task RunAll()
        {
            var terminal = new AiTerminal(review with { ApproveTool = (_, _) => Task.FromResult(true) }, service, "fixture", "", null);
            string address;
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            await using (var bridge = new AiTerminalBridge(terminal, timeout.Token))
            {
                address = bridge.Url;
                using var unauthorized = await http.PostAsync(address, new StringContent("{}"));
                if (unauthorized.StatusCode != HttpStatusCode.Unauthorized) throw new Exception("terminal authentication missing");
            }
            try
            {
                using var closed = await http.GetAsync(address);
                throw new Exception("terminal endpoint still serving");
            }
            catch (HttpRequestException) { }
            if ((await terminal.Invoke("Write-Output 1; Write-Output 2", timeout.Token)).Success)
                throw new Exception("multiple commands accepted");
            var unrestricted = new AiTerminal(review with { Access = AgentAccess.Full }, service, "fixture", "", null);
            var largeOutput = await unrestricted.Invoke("1..3000 | ForEach-Object { 'xxxxxxxxxx' }", timeout.Token);
            if (!largeOutput.Success || largeOutput.Text.Length > 16200 ||
                largeOutput.Text.Split("[输出已截断]").Length != 2) throw new Exception("terminal output is unbounded");
            Console.WriteLine("terminal output limit passed");
            using (var cancel = new CancellationTokenSource())
            {
                var pidFile = Path.Combine(folder.FullName, "child.pid");
                var task = unrestricted.Invoke("Start-Process powershell.exe -ArgumentList '-NoProfile -Command Start-Sleep 30' -WindowStyle Hidden -PassThru | Select-Object -ExpandProperty Id | Set-Content child.pid; Start-Sleep 30", cancel.Token);
                for (var i = 0; i < 80 && !File.Exists(pidFile) && !task.IsCompleted; i++) await Task.Delay(100);
                await Task.Delay(100);
                cancel.Cancel();
                try { await task; throw new Exception("cancellation ignored"); }
                catch (OperationCanceledException) { }
                var childId = int.Parse(File.ReadAllText(pidFile));
                try
                {
                    using var child = Process.GetProcessById(childId);
                    if (!child.WaitForExit(3000)) throw new Exception("orphaned terminal process");
                }
                catch (ArgumentException) { }
                File.Delete(pidFile);
            }
            Console.WriteLine("terminal authentication, shutdown, single-command parsing and process tree cancellation passed");
            Task Send(AgentRequest request, CancellationToken token, AiThinkingSettings? thinking = null, string? thinkingValue = null)
            {
                step = 0;
                return AiOpenCode.Run(service, "fixture", "", [new("user", "change sample.txt")], request, updates.Add, token,
                    execution: null, thinking: thinking, thinkingValue: thinkingValue);
            }
            await Send(review with { Review = (_, _) => Task.FromResult(false) }, timeout.Token);
            if (File.ReadAllText(path) != "before") throw new Exception("declined change written");
            using var stop = new CancellationTokenSource();
            try
            {
                await Send(review with { Review = (_, _) => { stop.Cancel(); return Task.FromResult(true); } }, stop.Token);
                throw new Exception("did not cancel pending write");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (File.ReadAllText(path) != "before") throw new Exception("published on cancellation");
            await Send(review, timeout.Token);
            var prompts = 0;
            var assisted = review with { Access = AgentAccess.Assisted, ApproveTool = (info, _) =>
            {
                prompts++;
                return Task.FromResult(false);
            }};
            mode = "web";
            await Send(assisted, timeout.Token);
            if (prompts != 1 || fetches != 0) throw new Exception("web denial failed");
            await Send(review with { ApproveTool = (info, _) => Task.FromResult(info.Contains(url)) }, timeout.Token);
            if (fetches != 1) throw new Exception("web approval failed");
            await Send(assisted, timeout.Token);
            if (prompts != 2 || fetches != 1) throw new Exception("web approval persisted");
            await Send(review with { Access = AgentAccess.Full }, timeout.Token);
            if (fetches != 2) throw new Exception("full web access failed");
            if (!assisted.CanPublish(new("notes.md", "old", "old new")) ||
                assisted.CanPublish(new("notes.md", "old", "replace")) ||
                assisted.CanPublish(new("AGENTS.md", null, "rule")) ||
                assisted.CanPublish(new("source.cs", null, "code")) ||
                review.CanPublish(new("notes.md", null, "text"))) throw new Exception("assisted risk rules");
            Console.WriteLine("web approval, refusal, full access and assisted publishing checks passed");
            mode = "external";
            await Send(assisted, timeout.Token);
            if (prompts < 3 || File.ReadAllText(external) != "before") throw new Exception("missing permission");
            await Send(assisted with {Access = AgentAccess.Full}, timeout.Token);
            if (File.ReadAllText(external) != "after") throw new Exception("missing full external write");
            mode = "terminal";
            var approvals = 0;
            var approve = review with { ApproveTool = (text, _) =>
            {
                if (!text.Contains(command) || !text.Contains(folder.FullName)) throw new Exception("missing command preview");
                return Task.FromResult(++approvals == 1);
            }};
            await Send(approve, timeout.Token);
            if (approvals != 2 || reviews != 0 || results != 1) throw new Exception($"terminal per-call approval failed {approvals}/{reviews}/{results}");
            await Send(approve with { Access = AgentAccess.Assisted }, timeout.Token);
            if (approvals != 2 || reviews != 2 || results != 3) throw new Exception("independent reviewer failed");
            verdict = "REVIEW";
            await Send(approve with { Access = AgentAccess.Assisted }, timeout.Token);
            if (approvals != 4 || reviews != 4 || results != 3) throw new Exception("risk not forwarded");
            var thinking = new AiThinkingSettings(true, "reasoning_effort", [new("高", "high")], "high");
            await Send(approve with { Access = AgentAccess.Full }, timeout.Token, thinking, "high");
            if (approvals != 4 || reviews != 4 || results != 5) throw new Exception("unexpected full approval");
            if (!thinkingSent) throw new Exception("project reasoning effort was not sent");
            verdict = "SAFE but unclear";
            if (await new AiTerminal(approve with { Access = AgentAccess.Assisted }, service, "fixture", "", null)
                .Authorize(command, timeout.Token) || approvals != 5) throw new Exception("ambiguous response allowed");
            Console.WriteLine("per-command approval, independent AI review, escalation and full access passed");

            mode = "tool-completion";
            var catalog = new AiCatalog(Path.Combine(folder.FullName, "test-ai-config.json"), new AiCredentials());
            var cold = await SlowTool("Start-Sleep -Seconds 6");
            var coldKey = AiToolTimings.QueryKey(folder.FullName, folder.FullName, AgentAccess.Full, null,
                "terminal_powershell", JsonSerializer.Serialize(new { command = slowCommand }))!;
            using (var timings = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder.FullName, "test-ai-config.tool-times.json"))))
                if (timings.RootElement.GetProperty(coldKey).GetArrayLength() != 1)
                    throw new Exception("the first successful call did not record a sample");
            if (!cold.Contains("完成时间待定") || cold.Any(IsCountdown))
                throw new Exception("the first call published an estimate without history");

            const string repeat = "Start-Sleep -Seconds 12";
            var timingKey = AiToolTimings.QueryKey(folder.FullName, folder.FullName, AgentAccess.Full, null,
                "terminal_powershell", JsonSerializer.Serialize(new { command = repeat }))!;
            for (var i = 0; i < 3; i++) catalog.ToolTimings.Record(timingKey, TimeSpan.FromSeconds(9));
            var warm = await SlowTool(repeat);
            if (warm.Where(IsCountdown).Distinct().Count() < 2 || warm.LastOrDefault() != "完成时间待定")
                throw new Exception("ACP tool countdown did not update and return to unknown: " + string.Join(", ", warm));
            Console.WriteLine("real ACP records a successful call, uses matching history and clears the hint on completion");

            async Task<string[]> SlowTool(string commandToRun)
            {
                step = 0;
                slowCommand = commandToRun;
                var chat = new AiConversation { Draft = "Run the delayed test tool" };
                var hints = new ConcurrentQueue<string>();
                await chat.SendAsync(service, "fixture", catalog, new AiTransport(), false, () =>
                {
                    foreach (var part in chat.Turns.Single().Parts.ToArray())
                        if (part.ToolCompletionHint is { } hint) hints.Enqueue(hint);
                }, agent: review with { Access = AgentAccess.Full });
                var tool = chat.Turns.Single().Parts.Single(part => part.Name == "terminal_powershell");
                if (!chat.Turns.Single().Complete || tool.State != AiPartState.Complete || tool.ToolCompletionHint != null)
                    throw new Exception("ACP tool hint remained after completion");
                return hints.ToArray();
            }
            static bool IsCountdown(string hint) => hint.StartsWith("预计约 ") && hint.EndsWith(" 秒后完成");
        }
        var run = RunAll();
        try
        {
            while (!run.IsCompleted)
            {
                var accept = listener.GetContextAsync();
                if (await Task.WhenAny(accept, run) == run) break;
                var ctx = await accept;
                if (ctx.Request.Url?.AbsoluteUri == url)
                {
                    fetches++;
                    ctx.Response.ContentType = "text/plain";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("mock page"));
                    ctx.Response.Close();
                    continue;
                }
                var body = JsonNode.Parse(await new StreamReader(ctx.Request.InputStream).ReadToEndAsync())!;
                if (mode == "tool-completion" && body["messages"]?[0]?["content"]?.ToString()
                    .StartsWith("根据操作类型和已经过的时间") == true)
                    throw new Exception("the completion estimate made a separate model request");
                if (body["reasoning_effort"]?.ToString() == "high") thinkingSent = true;
                if (mode == "terminal" && body["messages"]?.AsArray().First()?["content"]?.ToString().StartsWith("你是独立的 Windows PowerShell") == true)
                {
                    if (body["messages"]!.AsArray().Count != 2 || body["tools"] != null ||
                        JsonNode.Parse(body["messages"]![1]!["content"]!.ToString())!["command"]!.ToString() != command)
                        throw new Exception("review context not isolated");
                    reviews++;
                    ctx.Response.ContentType = "text/event-stream";
                    var reply = Packet(new { content = verdict }, "stop") + "data: [DONE]\n\n";
                    await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(reply));
                    ctx.Response.Close();
                    continue;
                }
                if (mode == "terminal" && body["messages"]?.AsArray().Last()?["role"]?.ToString() == "tool" &&
                    body["messages"]!.AsArray().Last()!["content"]!.ToString().Contains("terminal-fixture")) results++;
                var tools = body["tools"]?.AsArray().Select(t => t!["function"]!["name"]!.ToString()).ToArray() ?? [];
                if (tools.Except(["edit", "glob", "grep", "read", "write", "webfetch", "terminal_powershell"]).Any()) throw new Exception("unexpected tool");
                if (tools.Contains("edit") && !tools.Contains("terminal_powershell")) throw new Exception("missing terminal tool");
                if (tools.Length > 0 && !tools.Contains("edit") && tools.Contains("write")) throw new Exception("unexpected write");
                bool tool = tools.Contains("edit") && step < (mode is "web" or "tool-completion" ? 1 : 2);
                object delta = new { content = "done" };
                if (tool)
                {
                    var name = mode is "terminal" or "tool-completion" ? "terminal_powershell" : mode == "web" ? "webfetch" : step == 0 ? "read" : "edit";
                    var filePath = mode == "external" ? external : "sample.txt";
                    var arguments = mode == "terminal" ? JsonSerializer.Serialize(new { command })
                        : mode == "tool-completion" ? JsonSerializer.Serialize(new { command = slowCommand })
                        : mode == "web" ? JsonSerializer.Serialize(new { url, format="text" })
                        : step == 0 ? JsonSerializer.Serialize(new { filePath }) : JsonSerializer.Serialize(new { filePath, oldString="before", newString="after" });
                    delta = new { role = "assistant", tool_calls = new[] { new { index = 0, id = "call" + step++, type = "function", function = new { name, arguments } } } };
                }
                string Packet(object d, string? reason) => "data: " + JsonSerializer.Serialize(new
                {
                    id = "test", model = "fixture", created = 1, @object = "chat.completion.chunk",
                    choices = new[] { new { index = 0, delta = d, finish_reason = reason } }
                }) + "\n\n";
                var message = Packet(delta, null) + Packet(new { }, tool ? "tool_calls" : "stop") + "data: [DONE]\n\n";
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(message));
                ctx.Response.Close();
            }
            await run;
            if (File.ReadAllText(path) != "after" || !updates.Any(u => u.Text == "done"))
                throw new Exception("ACP did not publish the expected change: " + string.Join(",",updates.Select(u => u.Name)));
            AiReplyPart MergeCall(int start)
            {
                var id = updates[start].Id;
                var end = Enumerable.Range(start + 1, updates.Count - start - 1)
                    .FirstOrDefault(i => updates[i].Kind == AiPartKind.Tool && updates[i].Id == id &&
                        !string.IsNullOrWhiteSpace(updates[i].Name), updates.Count);
                var turn = new ChatTurn("fixture", "fixture");
                for (var i = start; i < end; i++)
                    if (updates[i].Kind == AiPartKind.Tool && updates[i].Id == id) turn.Apply(updates[i]);
                return turn.Parts.Single();
            }
            var terminalStart = Enumerable.Range(0, updates.Count)
                .First(i => updates[i].Kind == AiPartKind.Tool && updates[i].Name == "terminal_powershell" &&
                    MergeCall(i).Result.Contains("terminal-fixture"));
            var terminal = MergeCall(terminalStart);
            if (terminal.Name != "terminal_powershell" || !terminal.Text.ToString().Contains("terminal-fixture"))
                throw new Exception("ACP merged tool details lost terminal name, arguments or result");
            var readStart = updates.FindIndex(u => u.Kind == AiPartKind.Tool && u.Name == "read");
            var read = MergeCall(readStart);
            if (read.Name != "read" || !read.Text.ToString().Contains("sample.txt") || read.Result != "before")
                throw new Exception("ACP merged tool details lost stable name, arguments or result");
            Console.WriteLine("real ACP read, edit, review and write passed");
        }
        finally
        {
            if (!run.IsCompleted)
            {
                timeout.Cancel();
                try { await run; }
                catch (Exception) { }
            }
            folder.Delete(true);
            outside.Delete(true);
        }
    }
}
