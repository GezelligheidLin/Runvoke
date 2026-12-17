using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Runvoke.WinUI.Models;

namespace Runvoke.WinUI.Core;

public sealed record McpToolInfo(string Name, string Description, bool Writes);

public sealed class McpService(IRunvokeCore core)
{
    public static readonly IReadOnlyList<McpToolInfo> ToolCatalog =
    [
        new("list_projects", "列出已接入项目（不返回环境变量值）", false),
        new("get_projects", "读取项目和任务列表", false),
        new("list_groups", "读取项目分组", false),
        new("list_runs", "读取运行实例和状态", false),
        new("get_logs", "读取运行实例近期日志", false),
        new("get_settings", "读取非敏感应用设置（不返回令牌）", false),
        new("detect_project", "读取目录常见清单并推断项目名与启动命令，不写入配置", false),
        new("check_updates", "请求 Runvoke 检查更新", false),
        new("save_project", "编辑已有项目，不创建或删除项目", true),
        new("start_project_task", "启动指定任务", true),
        new("start_task", "启动指定任务", true),
        new("run_project_command", "在指定项目目录运行一次性命令", true),
        new("stop_run", "停止指定运行实例", true),
        new("stop_all", "停止全部活动任务", true),
        new("stop_all_runs", "停止全部活动任务", true),
        new("save_group", "新建或编辑项目分组", true),
        new("move_project", "移动项目到分组和位置", true),
        new("delete_project", "删除指定项目；静默执行关闭时会先在前台确认", true),
        new("delete_group", "删除分组，组内项目保留并移到未分组；静默执行关闭时会先确认", true),
        new("batch_start_tasks", "批量启动任务，最多 50 项，逐项返回结果", true),
        new("batch_stop_runs", "批量停止运行实例，最多 50 项，逐项返回结果", true),
        new("batch_move_projects", "批量移动项目到同一分组，最多 50 项", true),
        new("batch_delete_projects", "批量删除项目，最多 50 项；静默执行关闭时只确认一次", true),
        new("batch_create_projects", "批量新增项目，最多 50 项；静默执行关闭时只确认一次", true),
        new("batch_update_projects", "批量编辑已有项目（字段与 save_project 相同），最多 50 项", true),
        new("request_install_update", "请求在 Runvoke 前台确认安装更新", true),
        new("request_project_import", "提交 Agent 候选项目；静默执行关闭时打开前台确认清单", true),
        new("update_settings", "请求修改受控应用设置", true),
    ];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly UpdateService _updates = new();
    private UpdateInfo? _lastUpdate;
    public event EventHandler<IReadOnlyList<ImportedProjectCandidate>>? AgentImportRequested;
    public event EventHandler<JsonElement>? SettingsUpdateRequested;
    private HttpListener? _listener;
    private CancellationTokenSource? _cancellation;
    private Task? _loop;
    private readonly SemaphoreSlim _gate = new(1, 1);
    public bool PreviewUpdatesEnabled { get; set; }

    /// <summary>When on, MCP imports and deletions run without a foreground confirmation. Update installs still confirm.</summary>
    public bool SilentExecutionEnabled { get; set; }

    /// <summary>When on, only catalog read-only tools are exposed and write calls are rejected.</summary>
    public bool ReadOnlyMode { get; set; }

    /// <summary>Null exposes every tool allowed by the mode; otherwise only the listed names.</summary>
    public HashSet<string>? AllowedTools { get; set; }

    public bool IsToolAllowed(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var tool = ToolCatalog.FirstOrDefault(item => item.Name == name);
        if (tool is null) return false;
        if (ReadOnlyMode && tool.Writes) return false;
        return AllowedTools is null || AllowedTools.Contains(name);
    }

    /// <summary>Marshals an MCP write request to the window for approval; only used when silent mode is off.</summary>
    public Func<string, string, Task<bool>>? ConfirmActionAsync { get; set; }

    public bool IsRunning
    {
        get
        {
            try { return _listener?.IsListening == true; }
            catch (ObjectDisposedException) { return false; }
        }
    }

    public int Port { get; private set; }
    public event EventHandler<UpdateInfo>? InstallUpdateRequested;

    public static string CreateToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public async Task StartAsync(int port, string token, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();
            if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("MCP 令牌不能为空。");
            if (port is < 1024 or > 65535) throw new InvalidOperationException("MCP 端口必须位于 1024-65535。");
            var tokenDigest = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            Port = port;
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            listener.Start();
            _listener = listener;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var listenerToken = _cancellation.Token;
            _loop = Task.Run(() => AcceptLoopAsync(listener, tokenDigest, listenerToken), listenerToken);
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        _cancellation?.Cancel();
        try { _listener?.Stop(); }
        catch (ObjectDisposedException) { }
        try { _listener?.Close(); }
        catch (ObjectDisposedException) { }
        if (_loop is not null)
        {
            try { await _loop; }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (OperationCanceledException) { }
        }
        _loop = null;
        _listener = null;
        _cancellation?.Dispose();
        _cancellation = null;
    }

    private async Task AcceptLoopAsync(HttpListener listener, byte[] tokenDigest, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await listener.GetContextAsync(); }
            catch (HttpListenerException) { break; }
            catch (ObjectDisposedException) { break; }
            _ = Task.Run(() => HandleAsync(context, tokenDigest, cancellationToken));
        }
    }

    private async Task HandleAsync(HttpListenerContext context, byte[] tokenDigest, CancellationToken cancellationToken)
    {
        try
        {
            if (cancellationToken.IsCancellationRequested) return;
            if (!MatchesBearerToken(context.Request.Headers["Authorization"], tokenDigest))
            {
                context.Response.StatusCode = 401;
                await WriteAsync(context, new { error = "unauthorized" });
                return;
            }
            if (context.Request.HttpMethod != "POST")
            {
                context.Response.StatusCode = 405;
                await WriteAsync(context, new { error = "method_not_allowed" });
                return;
            }
            if (context.Request.ContentLength64 > 1_048_576)
            {
                context.Response.StatusCode = 413;
                await WriteAsync(context, new { error = "request_too_large" });
                return;
            }
            using var document = await JsonDocument.ParseAsync(context.Request.InputStream);
            var root = document.RootElement;
            var method = root.TryGetProperty("method", out var methodValue) ? methodValue.GetString() : null;
            var id = root.TryGetProperty("id", out var idValue) ? idValue.Clone() : JsonValue("1");
            var result = await DispatchAsync(method, root.TryGetProperty("params", out var parameters) ? parameters : default);
            await WriteAsync(context, new { jsonrpc = "2.0", id, result });
        }
        catch (Exception error)
        {
            if (cancellationToken.IsCancellationRequested) return;
            DiagnosticLog.Error("MCP.Request", error);
            context.Response.StatusCode = 400;
            await WriteAsync(context, new { error = "request_failed" });
        }
        finally { context.Response.Close(); }
    }

    private static bool MatchesBearerToken(string? authorization, ReadOnlySpan<byte> tokenDigest)
    {
        const string prefix = "Bearer ";
        if (authorization is null || !authorization.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(authorization.AsSpan(prefix.Length).ToString()), digest);
        return CryptographicOperations.FixedTimeEquals(digest, tokenDigest);
    }

    private async Task<object> DispatchAsync(string? method, JsonElement parameters)
    {
        return method switch
        {
            "initialize" => new { protocolVersion = "2025-06-18", capabilities = new { }, serverInfo = new { name = "runvoke", version = "native" } },
            "tools/list" => new { tools = ToolCatalog.Where(tool => IsToolAllowed(tool.Name)).Select(tool => new { name = tool.Name, description = tool.Description, inputSchema = new { type = "object" } }).ToArray() },
            "tools/call" => await CallToolAsync(parameters),
            _ => throw new InvalidOperationException("不支持的 MCP 方法。"),
        };
    }

    private async Task<object> CallToolAsync(JsonElement parameters)
    {
        var name = parameters.TryGetProperty("name", out var nameValue) ? nameValue.GetString() : null;
        if (!IsToolAllowed(name)) throw new InvalidOperationException("该 MCP 工具未启用或当前为只读模式。");
        var arguments = parameters.TryGetProperty("arguments", out var args) ? args : default;
        return name switch
        {
            "list_projects" => await GetProjectsAsync(),
            "get_projects" => await GetProjectsAsync(),
            "list_groups" => await core.ListGroupsAsync(),
            "list_runs" => core.ListRuns(),
            "get_logs" => await GetLogsAsync(arguments),
            "save_project" => await SaveProjectAsync(arguments),
            "start_project_task" => await StartTaskAsync(arguments),
            "start_task" => await StartTaskAsync(arguments),
            "run_project_command" => await RunProjectCommandAsync(arguments),
            "stop_run" => await StopRunAsync(arguments),
            "stop_all" => await StopAllAsync(),
            "stop_all_runs" => await StopAllAsync(),
            "save_group" => await SaveGroupAsync(arguments),
            "move_project" => await MoveProjectAsync(arguments),
            "delete_project" => await DeleteProjectAsync(arguments),
            "delete_group" => await DeleteGroupAsync(arguments),
            "batch_start_tasks" => await BatchStartTasksAsync(arguments),
            "batch_stop_runs" => await BatchStopRunsAsync(arguments),
            "batch_move_projects" => await BatchMoveProjectsAsync(arguments),
            "batch_delete_projects" => await BatchDeleteProjectsAsync(arguments),
            "batch_create_projects" => await BatchCreateProjectsAsync(arguments),
            "batch_update_projects" => await BatchUpdateProjectsAsync(arguments),
            "get_settings" => await GetSettingsAsync(),
            "detect_project" => await DetectProjectAsync(arguments),
            "check_updates" => await CheckUpdatesAsync(),
            "request_install_update" => RequestInstallUpdate(),
            "request_project_import" => await RequestAgentImportAsync(arguments),
            "update_settings" => RequestSettingsUpdate(arguments),
            _ => throw new InvalidOperationException("不存在或不允许的 MCP 工具。"),
        };
    }

    private async Task<object> GetProjectsAsync()
    {
        var workspace = await core.LoadWorkspaceAsync();
        return workspace.Projects.Select(project => new
        {
            project.Id,
            project.Name,
            project.Directory,
            project.GroupId,
            Tasks = project.Tasks.Select(task => new { task.Id, task.Name, task.Command, task.Mode }),
            EnvironmentVariableKeys = project.Env.Select(variable => variable.Key).ToArray(),
        }).ToArray();
    }

    private async Task<object> SaveProjectAsync(JsonElement arguments) => await ApplyProjectUpdateAsync(arguments);

    private async Task<object> ApplyProjectUpdateAsync(JsonElement arguments)
    {
        var id = Required(arguments, "id");
        var workspace = await core.LoadWorkspaceAsync();
        var existing = workspace.Projects.FirstOrDefault(project => project.Id == id)
            ?? throw new KeyNotFoundException("项目不存在；请使用项目导入请求。");
        existing.Name = Required(arguments, "name");
        existing.Directory = Required(arguments, "directory");
        if (arguments.TryGetProperty("groupId", out var group) && group.ValueKind == JsonValueKind.Null) existing.GroupId = null;
        else if (arguments.TryGetProperty("groupId", out group) && group.ValueKind == JsonValueKind.String) existing.GroupId = group.GetString();
        if (arguments.TryGetProperty("port", out var port) && port.ValueKind == JsonValueKind.Number && port.TryGetUInt16(out var parsedPort)) existing.Port = parsedPort;
        if (arguments.TryGetProperty("tasks", out var tasks) && tasks.ValueKind == JsonValueKind.Array)
            existing.Tasks = JsonSerializer.Deserialize<List<ProjectTask>>(tasks.GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))?.Take(3).ToList() ?? [];
        existing.Command = existing.Tasks.FirstOrDefault()?.Command ?? string.Empty;
        await core.SaveProjectAsync(existing);
        return new { existing.Id, existing.Name, existing.Directory, existing.GroupId, existing.Port, existing.Tasks };
    }

    private async Task<object> GetLogsAsync(JsonElement arguments)
    {
        var runId = Required(arguments, "runId");
        var limit = arguments.TryGetProperty("limit", out var limitValue) && limitValue.TryGetInt32(out var parsed) ? parsed : 200;
        var secrets = (await core.LoadWorkspaceAsync()).Projects
            .SelectMany(project => project.Env)
            .Select(variable => variable.Value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return core.GetRecentLogs(runId, Math.Clamp(limit, 1, 500))
            .Select(entry => new LogEvent(entry.RunId, entry.ProjectId, entry.Stream,
                secrets.Aggregate(entry.Message, (message, secret) => message.Replace(secret, "***", StringComparison.Ordinal)),
                entry.Timestamp, entry.Mode))
            .ToArray();
    }

    private async Task<object> StartTaskAsync(JsonElement arguments) =>
        await core.StartTaskAsync(Required(arguments, "projectId"), Required(arguments, "taskId"));

    private async Task<object> StopRunAsync(JsonElement arguments) =>
        await core.StopRunAsync(Required(arguments, "runId"));

    private async Task<object> StopAllAsync()
    {
        await core.StopAllAsync();
        return new { stopped = true };
    }

    private async Task<object> RunProjectCommandAsync(JsonElement arguments) =>
        await core.RunTemporaryCommandAsync(Required(arguments, "projectId"), Required(arguments, "command"));

    private async Task<object> SaveGroupAsync(JsonElement arguments)
    {
        var group = new ProjectGroup
        {
            Id = arguments.TryGetProperty("id", out var id) ? id.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N"),
            Name = Required(arguments, "name"),
            Collapsed = arguments.TryGetProperty("collapsed", out var collapsed) && collapsed.ValueKind == JsonValueKind.True,
        };
        await core.SaveGroupAsync(group);
        return group;
    }

    private async Task<object> MoveProjectAsync(JsonElement arguments)
    {
        var groupId = arguments.TryGetProperty("groupId", out var group) && group.ValueKind != JsonValueKind.Null ? group.GetString() : null;
        var targetIndex = arguments.TryGetProperty("targetIndex", out var index) && index.TryGetInt32(out var parsed) ? parsed : 0;
        await core.MoveProjectAsync(Required(arguments, "projectId"), groupId, targetIndex);
        return new { moved = true };
    }

    private async Task<object> CheckUpdatesAsync()
    {
        _lastUpdate = await _updates.CheckAsync(PreviewUpdatesEnabled);
        return _lastUpdate is null ? new { update = (object?)null } : _lastUpdate;
    }

    private object RequestInstallUpdate()
    {
        if (_lastUpdate is null) throw new InvalidOperationException("没有可安装的更新，请先检查更新。");
        InstallUpdateRequested?.Invoke(this, _lastUpdate);
        return new { requested = true, version = _lastUpdate.Version, requiresForegroundConfirmation = true };
    }

    private async Task<object> DeleteProjectAsync(JsonElement arguments)
    {
        var id = Required(arguments, "id");
        var workspace = await core.LoadWorkspaceAsync();
        var project = workspace.Projects.FirstOrDefault(item => item.Id == id)
            ?? throw new KeyNotFoundException("项目不存在。");
        await RequireApprovalAsync($"AI 请求删除项目「{project.Name}」。此操作不可撤销，确定删除吗？", "删除");
        foreach (var run in core.ListRuns().Where(run => run.ProjectId == id && run.State is "starting" or "running" or "stopping"))
        {
            try { await core.StopRunAsync(run.RunId); }
            catch (Exception) { }
        }
        await core.DeleteProjectAsync(id);
        return new { deleted = true, projectId = id };
    }

    private async Task<object> DeleteGroupAsync(JsonElement arguments)
    {
        var id = Required(arguments, "id");
        var groups = await core.ListGroupsAsync();
        var group = groups.FirstOrDefault(item => item.Id == id)
            ?? throw new KeyNotFoundException("分组不存在。");
        await RequireApprovalAsync($"AI 请求删除分组「{group.Name}」。组内项目会保留并移到未分组。", "删除");
        await core.DeleteGroupAsync(id);
        return new { deleted = true, groupId = id };
    }

    private async Task RequireApprovalAsync(string message, string primaryText)
    {
        if (SilentExecutionEnabled) return;
        if (ConfirmActionAsync is null) throw new InvalidOperationException("需要前台确认，但确认界面不可用。");
        if (!await ConfirmActionAsync(message, primaryText)) throw new OperationCanceledException("用户拒绝了该操作。");
    }

    private async Task<object> BatchStartTasksAsync(JsonElement arguments)
    {
        var items = ReadArray(arguments, "tasks", 50, item => (
            ProjectId: item.TryGetProperty("projectId", out var project) ? project.GetString() : null,
            TaskId: item.TryGetProperty("taskId", out var task) ? task.GetString() : null));
        var results = new List<object>();
        foreach (var (projectId, taskId) in items)
        {
            if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(taskId))
            {
                results.Add(new { projectId, taskId, ok = false, error = "缺少 projectId 或 taskId。" });
                continue;
            }
            try
            {
                var run = await core.StartTaskAsync(projectId, taskId);
                results.Add(new { projectId, taskId, ok = true, run.RunId, run.State });
            }
            catch (Exception error) { results.Add(new { projectId, taskId, ok = false, error = error.Message }); }
        }
        return new { total = results.Count, results };
    }

    private async Task<object> BatchStopRunsAsync(JsonElement arguments)
    {
        var runIds = ReadArray(arguments, "runIds", 50, item => item.ValueKind == JsonValueKind.String ? item.GetString() : null);
        var results = new List<object>();
        foreach (var runId in runIds)
        {
            if (string.IsNullOrWhiteSpace(runId))
            {
                results.Add(new { runId, ok = false, error = "缺少 runId。" });
                continue;
            }
            try
            {
                var run = await core.StopRunAsync(runId);
                results.Add(new { runId, ok = true, run.State });
            }
            catch (Exception error) { results.Add(new { runId, ok = false, error = error.Message }); }
        }
        return new { total = results.Count, results };
    }

    private async Task<object> BatchMoveProjectsAsync(JsonElement arguments)
    {
        var projectIds = ReadArray(arguments, "projectIds", 50, item => item.ValueKind == JsonValueKind.String ? item.GetString() : null);
        var groupId = arguments.TryGetProperty("groupId", out var group) && group.ValueKind != JsonValueKind.Null ? group.GetString() : null;
        var results = new List<object>();
        foreach (var projectId in projectIds)
        {
            if (string.IsNullOrWhiteSpace(projectId))
            {
                results.Add(new { projectId, ok = false, error = "缺少 projectId。" });
                continue;
            }
            try
            {
                await core.MoveProjectAsync(projectId, groupId, int.MaxValue);
                results.Add(new { projectId, ok = true, groupId });
            }
            catch (Exception error) { results.Add(new { projectId, ok = false, error = error.Message }); }
        }
        return new { total = results.Count, results };
    }

    private async Task<object> BatchDeleteProjectsAsync(JsonElement arguments)
    {
        var ids = ReadArray(arguments, "ids", 50, item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .OfType<string>()
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (ids.Length == 0) throw new InvalidOperationException("ids 不能为空。");
        var workspace = await core.LoadWorkspaceAsync();
        var found = ids.Select(id => workspace.Projects.FirstOrDefault(project => project.Id == id))
            .Where(project => project is not null)
            .Select(project => project!)
            .ToArray();
        if (found.Length > 0)
        {
            var names = string.Join("、", found.Take(5).Select(project => $"「{project.Name}」")) + (found.Length > 5 ? " 等" : string.Empty);
            await RequireApprovalAsync($"AI 请求删除 {found.Length} 个项目：{names}。此操作不可撤销，确定删除吗？", "删除");
        }
        var results = new List<object>();
        foreach (var id in ids)
        {
            if (found.All(project => project.Id != id))
            {
                results.Add(new { projectId = id, ok = false, error = "项目不存在。" });
                continue;
            }
            try
            {
                foreach (var run in core.ListRuns().Where(run => run.ProjectId == id && run.State is "starting" or "running" or "stopping"))
                {
                    try { await core.StopRunAsync(run.RunId); }
                    catch (Exception) { }
                }
                await core.DeleteProjectAsync(id);
                results.Add(new { projectId = id, ok = true });
            }
            catch (Exception error) { results.Add(new { projectId = id, ok = false, error = error.Message }); }
        }
        return new { total = results.Count, results };
    }

    private static IEnumerable<T> ReadArray<T>(JsonElement arguments, string name, int limit, Func<JsonElement, T> map)
    {
        if (!arguments.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"{name} 必须是数组。");
        return array.EnumerateArray().Take(limit).Select(map).ToArray();
    }

    private async Task<object> BatchCreateProjectsAsync(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("projects 必须是数组。");
        var workspace = await core.LoadWorkspaceAsync();
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in workspace.Projects)
        {
            try { existing.Add(PathNormalization.Directory(project.Directory)); }
            catch (ArgumentException) { }
            catch (IOException) { }
        }
        var ready = new List<(string Name, string Directory, string? Command, List<ProjectTask>? Tasks)>();
        var results = new List<object>();
        foreach (var item in projects.EnumerateArray().Take(50))
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                results.Add(new { ok = false, error = "项目项必须是对象。" });
                continue;
            }
            var name = item.TryGetProperty("name", out var nameValue) ? nameValue.GetString()?.Trim() : null;
            var directoryValue = item.TryGetProperty("directory", out var directoryProperty) ? directoryProperty.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(directoryValue) || !Path.IsPathRooted(directoryValue))
            {
                results.Add(new { name, directory = directoryValue, ok = false, error = "名称或绝对目录无效。" });
                continue;
            }
            string directory;
            try { directory = PathNormalization.Directory(directoryValue); }
            catch (ArgumentException) { results.Add(new { name, directory = directoryValue, ok = false, error = "目录无效。" }); continue; }
            catch (IOException) { results.Add(new { name, directory = directoryValue, ok = false, error = "目录无效。" }); continue; }
            if (!Directory.Exists(directory))
            {
                results.Add(new { name, directory, ok = false, error = "目录不存在。" });
                continue;
            }
            if (!existing.Add(directory))
            {
                results.Add(new { name, directory, ok = false, error = "项目目录已存在。" });
                continue;
            }
            var command = item.TryGetProperty("command", out var commandValue) && commandValue.ValueKind == JsonValueKind.String
                ? commandValue.GetString()?.Trim()
                : null;
            List<ProjectTask>? tasks = null;
            if (item.TryGetProperty("tasks", out var tasksValue) && tasksValue.ValueKind == JsonValueKind.Array)
                tasks = JsonSerializer.Deserialize<List<ProjectTask>>(tasksValue.GetRawText(), new JsonSerializerOptions(JsonSerializerDefaults.Web))?.Take(3).ToList();
            ready.Add((name, directory, command, tasks));
        }
        if (ready.Count > 0)
        {
            var names = string.Join("、", ready.Take(5).Select(entry => $"「{entry.Name}」")) + (ready.Count > 5 ? " 等" : string.Empty);
            await RequireApprovalAsync($"AI 请求新增 {ready.Count} 个项目：{names}。", "新增");
        }
        foreach (var entry in ready)
        {
            try
            {
                var command = entry.Command;
                if (string.IsNullOrWhiteSpace(command))
                {
                    try { command = (await core.DetectProjectAsync(entry.Directory)).Command; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                command = string.IsNullOrWhiteSpace(command) ? "pnpm dev" : command;
                var tasks = entry.Tasks;
                if (tasks is not { Count: > 0 })
                    tasks = [new ProjectTask { Id = Guid.NewGuid().ToString("N"), Name = "开发服务器", Command = command, Mode = "service" }];
                foreach (var task in tasks) task.Id = string.IsNullOrWhiteSpace(task.Id) ? Guid.NewGuid().ToString("N") : task.Id;
                var project = new ProjectConfig
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = entry.Name,
                    Directory = entry.Directory,
                    Command = command,
                    Tasks = tasks,
                };
                await core.SaveProjectAsync(project);
                results.Add(new { projectId = project.Id, name = project.Name, ok = true });
            }
            catch (Exception error) { results.Add(new { name = entry.Name, ok = false, error = error.Message }); }
        }
        return new { total = results.Count, results };
    }

    private async Task<object> BatchUpdateProjectsAsync(JsonElement arguments)
    {
        var items = ReadArray(arguments, "projects", 50, item => item);
        var results = new List<object>();
        foreach (var item in items)
        {
            string? id = item.TryGetProperty("id", out var idValue) ? idValue.GetString() : null;
            try
            {
                if (string.IsNullOrWhiteSpace(id)) throw new InvalidOperationException("缺少 id。");
                var updated = await ApplyProjectUpdateAsync(item);
                results.Add(new { projectId = id, ok = true, updated });
            }
            catch (Exception error) { results.Add(new { projectId = id, ok = false, error = error.Message }); }
        }
        return new { total = results.Count, results };
    }

    private async Task<object> GetSettingsAsync()
    {
        var settings = await new SettingsStoreService().LoadAsync();
        return new
        {
            settings.Theme,
            settings.LogLinkAction,
            settings.GithubLinkVisible,
            settings.AutostartEnabled,
            settings.PreviewUpdatesEnabled,
            settings.McpEnabled,
            settings.McpPort,
            settings.McpSilentExecution,
            settings.McpReadOnly,
            McpToolsCustomized = settings.McpToolsCustomized,
            AllowedTools = settings.McpToolsCustomized ? settings.McpAllowedTools : null,
            settings.NotificationPosition,
            settings.NotificationStacking,
            settings.ReduceMotion,
            settings.MinimizeToTray,
            settings.UngroupedCollapsed,
        };
    }

    private async Task<object> DetectProjectAsync(JsonElement arguments)
    {
        var raw = Required(arguments, "directory");
        if (!Path.IsPathRooted(raw)) throw new InvalidOperationException("directory 必须是绝对路径。");
        var directory = PathNormalization.Directory(raw);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException("目录不存在。");
        var detected = await core.DetectProjectAsync(directory);
        return new
        {
            detected.Name,
            detected.Command,
            Directory = directory,
            Tasks = detected.Tasks.Select(task => new { task.Name, task.Command, task.Mode }),
        };
    }

    private async Task<object> RequestAgentImportAsync(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("projects 必须是候选项目数组。");
        var candidates = new List<ImportedProjectCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in projects.EnumerateArray().Take(100))
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var name = item.TryGetProperty("name", out var nameValue) ? nameValue.GetString()?.Trim() : null;
            var directoryValue = item.TryGetProperty("directory", out var directoryProperty) ? directoryProperty.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(directoryValue)) continue;
            var rawDirectory = directoryValue.Trim();
            if (!Path.IsPathRooted(rawDirectory)) continue;
            string directory;
            try { directory = PathNormalization.Directory(rawDirectory); }
            catch (ArgumentException) { continue; }
            catch (IOException) { continue; }
            if (!Directory.Exists(directory) || !seen.Add(directory)) continue;
            var suggested = item.TryGetProperty("suggestedCommand", out var commandValue) && commandValue.ValueKind == JsonValueKind.String
                ? commandValue.GetString()?.Trim()
                : null;
            candidates.Add(new ImportedProjectCandidate(name, directory, "Agent", string.IsNullOrWhiteSpace(suggested) ? null : suggested));
        }
        if (candidates.Count == 0) throw new InvalidOperationException("候选项目目录无效或已重复。");
        if (SilentExecutionEnabled)
        {
            var workspace = await core.LoadWorkspaceAsync();
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var project in workspace.Projects)
            {
                try { existing.Add(PathNormalization.Directory(project.Directory)); }
                catch (ArgumentException) { }
                catch (IOException) { }
            }
            var imported = 0;
            foreach (var candidate in candidates)
            {
                if (!existing.Add(candidate.Directory)) continue;
                var command = string.IsNullOrWhiteSpace(candidate.SuggestedCommand) ? null : candidate.SuggestedCommand.Trim();
                if (string.IsNullOrWhiteSpace(command))
                {
                    try { command = (await core.DetectProjectAsync(candidate.Directory)).Command; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                command = string.IsNullOrWhiteSpace(command) ? "pnpm dev" : command;
                await core.SaveProjectAsync(new ProjectConfig
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = candidate.Name,
                    Directory = candidate.Directory,
                    Command = command,
                    Tasks = [new ProjectTask { Id = Guid.NewGuid().ToString("N"), Name = "开发服务器", Command = command, Mode = "service" }],
                });
                imported++;
            }
            return new { imported, silent = true };
        }
        AgentImportRequested?.Invoke(this, candidates);
        return new { requested = true, count = candidates.Count, requiresForegroundConfirmation = true };
    }

    private object RequestSettingsUpdate(JsonElement arguments)
    {
        if (arguments.TryGetProperty("mcpSilentExecution", out _) ||
            arguments.TryGetProperty("mcpReadOnly", out _) ||
            arguments.TryGetProperty("mcpToolsCustomized", out _) ||
            arguments.TryGetProperty("mcpAllowedTools", out _))
            throw new InvalidOperationException("MCP 工具权限只能由用户在设置页修改。");
        SettingsUpdateRequested?.Invoke(this, arguments.Clone());
        return new { accepted = true, requiresForegroundConfirmation = true };
    }

    private static string Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && !string.IsNullOrWhiteSpace(property.GetString())
            ? property.GetString()!
            : throw new InvalidOperationException($"缺少参数：{name}");

    private static JsonElement JsonValue(string value) => JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement.Clone();

    private static async Task WriteAsync(HttpListenerContext context, object value)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
    }
}
