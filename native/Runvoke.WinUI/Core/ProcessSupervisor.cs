using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Runvoke.WinUI.Models;

namespace Runvoke.WinUI.Core;

public sealed class ProcessSupervisor
{
    private readonly ConcurrentDictionary<string, ManagedRun> _runs = [];
    private readonly ConcurrentDictionary<string, RuntimeStatus> _history = [];
    private readonly object _startGate = new();
    private readonly Func<Process, Task> _observeExit;
    private bool _stopAllInProgress;

    public ProcessSupervisor() : this(process => process.WaitForExitAsync()) { }

    internal ProcessSupervisor(Func<Process, Task> observeExit) => _observeExit = observeExit;

    public event EventHandler<LogEvent>? LogReceived;
    public event EventHandler<RuntimeStatus>? RuntimeStatusChanged;

    public bool HasActiveRuns(string projectId) =>
        _runs.Values.Any(run => run.Project.Id == projectId);

    public async Task StopProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        var runIds = _runs.Values
            .Where(run => string.Equals(run.Project.Id, projectId, StringComparison.Ordinal))
            .Select(run => run.RunId)
            .ToArray();
        if (runIds.Length == 0) return;
        await Task.WhenAll(runIds.Select(async runId =>
        {
            try { await StopAsync(runId, cancellationToken); }
            catch (KeyNotFoundException) { }
        }));
    }

    public Task<RuntimeStatus> StartAsync(
        ProjectConfig project,
        ProjectTask task,
        CancellationToken cancellationToken = default)
    {
        lock (_startGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stopAllInProgress)
                throw new InvalidOperationException("正在停止全部运行实例，请稍后重试。");
            if (!Directory.Exists(project.Directory))
                throw new DirectoryNotFoundException($"项目目录不存在：{project.Directory}");
            if (string.IsNullOrWhiteSpace(task.Command))
                throw new InvalidOperationException("任务命令不能为空。");
            if (string.Equals(task.Mode, "service", StringComparison.OrdinalIgnoreCase) &&
                _runs.Values.Any(run => run.Project.Id == project.Id &&
                    run.Task.Id == task.Id))
                throw new InvalidOperationException("该常驻任务已经在运行。");

        var runId = Guid.NewGuid().ToString("N");
        var process = new Process
        {
            StartInfo = CreateStartInfo(project, task),
            EnableRaisingEvents = true,
        };
        // The run caches process.Id, which is only readable after Start; a
        // Process without an associated OS process throws
        // "No process is associated with this object."
        if (!process.Start()) throw new InvalidOperationException("无法启动任务进程。");
        var run = new ManagedRun(runId, project, task, process);
        try
        {
            run.Job = WindowsJob.Attach(process);
        }
        catch
        {
            // A very short-lived command may finish before Windows lets us
            // assign its handle to a job. It no longer has descendants to
            // reclaim, so keep the completed process and publish its result.
            if (process.HasExited)
            {
                run.Job = null;
            }
            else
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                process.Dispose();
                throw;
            }
        }
        _runs[runId] = run;
        var status = run.CreateStatus("running", run.Pid, null);
        PublishStatus(status);
        LogReceived?.Invoke(this, new LogEvent(
            run.RunId,
            run.Project.Id,
            "system",
            run.Redact($"已启动「{run.Task.Name}」· PID {run.Pid}"),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "append"));

        // Start both pipes before observing exit so short-lived commands retain their tail.
        run.StreamTasks.Add(Task.Run(() => ReadStreamAsync(run, process.StandardOutput, "stdout")));
        run.StreamTasks.Add(Task.Run(() => ReadStreamAsync(run, process.StandardError, "stderr")));
        _ = DiagnosticLog.ObserveAsync(CompleteAsync(run), "Process.Complete");
            return Task.FromResult(status);
        }
    }

    public async Task<RuntimeStatus> StopAsync(string runId, CancellationToken cancellationToken = default)
    {
        if (!_runs.TryGetValue(runId, out var run))
            throw new KeyNotFoundException($"运行实例不存在：{runId}");
        return await StopAsync(run, cancellationToken);
    }

    private async Task<RuntimeStatus> StopAsync(ManagedRun run, CancellationToken cancellationToken, bool recoveringExit = false)
    {
        await run.StopGate.WaitAsync(cancellationToken);
        try
        {
            if (run.StopVerified) return await run.Completion.Task;
            var status = await StopCoreAsync(run, cancellationToken, recoveringExit);
            if (run.StopRequested)
            {
                run.Job?.Dispose();
                run.StopVerified = true;
                _runs.TryRemove(run.RunId, out _);
                EmitSystemLog(run, run.RecoveringExit ? "进程退出监视异常，已回收任务进程" : "任务已停止");
                PublishStatus(status);
            }
            return status;
        }
        finally { run.StopGate.Release(); }
    }

    private async Task<RuntimeStatus> StopCoreAsync(ManagedRun run, CancellationToken cancellationToken, bool recoveringExit)
    {
        lock (run)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!run.StopRequested && run.Completion.Task.IsCompleted)
                return run.Completion.Task.GetAwaiter().GetResult();
            if (!run.StopRequested)
            {
                run.StopRequested = true;
                run.RecoveringExit = recoveringExit;
                if (!recoveringExit) PublishStatus(run.CreateStatus("stopping", run.Pid, null));
            }
        }
        var notices = new List<string>();
        var descendants = run.PendingDescendants;
        var unverifiedDescendants = run.UnverifiedDescendants;
        // A child can spawn between Process.Start and job assignment, and a
        // dev-server wrapper may restart its own children. Re-attach and kill the
        // whole snapshot a few times, mirroring the Tauri baseline.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (run)
            {
                var pids = run.Completion.Task.IsCompleted ? Array.Empty<int>() : WindowsProcessTree.Descendants(run.Pid);
                foreach (var pid in pids)
                {
                    if (pid == Environment.ProcessId || descendants.ContainsKey(pid)) continue;
                    var child = WindowsProcessTree.OpenTrackedProcess(pid);
                    if (child is not null)
                    {
                        descendants.Add(pid, child);
                        unverifiedDescendants.Remove(pid);
                    }
                    try { run.Job?.AttachPid(pid); } catch { }
                    if (child is not null) TryKillChild(child);
                    else
                    {
                        unverifiedDescendants.Add(pid);
                        WindowsProcessTree.TerminatePid(pid);
                    }
                }
                try { run.Job?.Terminate(); }
                catch (InvalidOperationException error) { notices.Add($"终止 Job Object 失败：{error.Message}"); }
            }
            if (attempt < 2) await Task.Delay(80, cancellationToken);
        }

        var exited = run.ExitConfirmed.Task.IsCompleted || await WaitForExitAsync(run.Process, TimeSpan.FromSeconds(3), run);
        if (!exited)
        {
            try { run.Process.Kill(); } catch { }
            exited = await WaitForExitAsync(run.Process, TimeSpan.FromSeconds(1), run);
        }
        if (!exited)
        {
            try { run.Process.Kill(entireProcessTree: true); } catch { }
            exited = await WaitForExitAsync(run.Process, TimeSpan.FromSeconds(1), run);
        }
        if (!exited)
            throw new InvalidOperationException("停止任务超时，仍有进程未退出，请稍后重试。");
        run.ExitConfirmed.TrySetResult();

        foreach (var child in descendants.Values) TryKillChild(child);
        if (unverifiedDescendants.Any(WindowsProcessTree.IsPresent))
            throw new InvalidOperationException("无法验证部分子进程已退出，请稍后重试。");

        using var childTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        childTimeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await Task.WhenAll(descendants.Values.Select(child => child.WaitForExitAsync(childTimeout.Token)));
            while (run.Job is { } job && job.HasActiveProcesses())
                await Task.Delay(50, childTimeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("仍有子进程未退出。");
        }

        foreach (var notice in notices) EmitSystemLog(run, $"回收提示：{notice}");
        // Keep descendant handles across failures so another stop can verify them.
        var result = await run.Completion.Task.WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
        foreach (var child in descendants.Values) child.Dispose();
        descendants.Clear();
        unverifiedDescendants.Clear();
        return result;
    }

    private static void TryKillChild(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Stops every run active at the start of the operation and reports each failure.</summary>
    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        ManagedRun[] activeRuns;
        lock (_startGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_stopAllInProgress)
                throw new InvalidOperationException("已经有一个停止全部任务的操作正在进行。");
            activeRuns = _runs.Values.ToArray();
            _stopAllInProgress = true;
        }
        try
        {
            var results = await Task.WhenAll(activeRuns.Select(run => StopForBatchAsync(run, cancellationToken)));
            var failures = results.OfType<string>().ToArray();
            if (failures.Length == 0) return;
            var message = $"有 {failures.Length} 个运行实例未确认停止：{Environment.NewLine}{string.Join(Environment.NewLine, failures)}";
            if (cancellationToken.IsCancellationRequested)
                throw new OperationCanceledException(message, cancellationToken);
            throw new InvalidOperationException(message);
        }
        finally
        {
            lock (_startGate) _stopAllInProgress = false;
        }
    }

    private async Task<string?> StopForBatchAsync(ManagedRun run, CancellationToken cancellationToken)
    {
        try { await StopAsync(run, cancellationToken); }
        catch (Exception error)
        {
            var reason = error switch
            {
                TimeoutException timeout => $"等待任务清理超时：{timeout.Message}",
                OperationCanceledException => "超过批量停止时限或操作已取消",
                _ => error.Message
            };
            return run.Redact($"「{run.Project.Name} / {run.Task.Name}」（{run.RunId}）：{reason}");
        }
        return null;
    }

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout, ManagedRun run)
    {
        var elapsed = Stopwatch.StartNew();
        try
        {
            using var deadline = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(deadline.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return run.ExitConfirmed.Task.IsCompleted || HasExited(process);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // If the OS exit notification fails, confirm exit via the process handle.
            while (!run.ExitConfirmed.Task.IsCompleted && !HasExited(process) && elapsed.Elapsed < timeout)
                await Task.WhenAny(run.ExitConfirmed.Task, Task.Delay(50));
            return run.ExitConfirmed.Task.IsCompleted || HasExited(process);
        }
    }

    private async Task CompleteAsync(ManagedRun run)
    {
        try { await _observeExit(run.Process); }
        catch (Exception error)
        {
            DiagnosticLog.Error("Process.WaitForExit", error);
            if (!HasExited(run.Process))
            {
                // Stop verifies the process tree while this observer resumes pipe cleanup
                // as soon as either path can confirm the root process has exited.
                _ = DiagnosticLog.ObserveAsync(StopAsync(run, CancellationToken.None, recoveringExit: true),
                    "Process.RecoverExitObservation");
                while (!run.ExitConfirmed.Task.IsCompleted && !HasExited(run.Process))
                    await Task.WhenAny(run.ExitConfirmed.Task, Task.Delay(250));
            }
        }
        run.ExitConfirmed.TrySetResult();
        // Do not let a detached descendant holding the stdout pipe block the
        // run from reaching a terminal state.
        run.PipeCancellation.CancelAfter(TimeSpan.FromSeconds(5));
        try { await Task.WhenAll(run.StreamTasks); }
        catch (Exception error) { DiagnosticLog.Error("Process.DrainOutput", error); }
        int? exitCode = null;
        try { exitCode = run.Process.ExitCode; }
        catch (Exception error) { DiagnosticLog.Error("Process.ReadExitCode", error); }
        lock (run)
        {
            string state = run.RecoveringExit ? "failed" : run.StopRequested ? "stopped" : exitCode == 0 ? "succeeded" : "failed";
            var status = run.CreateStatus(state, run.Pid, exitCode);
            if (!run.StopRequested) EmitSystemLog(run, exitCode is { } code ? $"任务已结束 · code {code}" : "任务已结束，无法读取退出码");
            run.DisposeProcess();
            if (!run.StopRequested) run.Job?.Dispose();
            if (!run.StopRequested) PublishStatus(status);
            run.Completion.TrySetResult(status);
            if (!run.StopRequested) _runs.TryRemove(run.RunId, out _);
        }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    private void EmitSystemLog(ManagedRun run, string message) =>
        LogReceived?.Invoke(this, new LogEvent(
            run.RunId,
            run.Project.Id,
            "system",
            run.Redact(message),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "append"));

    public IReadOnlyList<RuntimeStatus> ListRuns() =>
        _history.Values.OrderByDescending(status => status.StartedAt ?? 0).ToArray();

    public void ForgetRun(string runId) => _history.TryRemove(runId, out _);

    private void PublishStatus(RuntimeStatus status)
    {
        _history[status.RunId] = status;
        RuntimeStatusChanged?.Invoke(this, status);
    }

    private async Task ReadStreamAsync(ManagedRun run, StreamReader reader, string stream)
    {
        var buffer = new char[4096];
        var parser = new TerminalLogParser();
        try
        {
            while (true)
            {
                var length = await reader.ReadAsync(buffer.AsMemory(), run.PipeCancellation.Token).ConfigureAwait(false);
                if (length == 0) break;
                EmitParserUpdates(run, stream, parser.Feed(buffer.AsSpan(0, length)));
            }
        }
        catch (OperationCanceledException) when (run.PipeCancellation.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (IOException) { EmitSystemLog(run, $"读取 {stream} 日志失败"); }
        finally
        {
            EmitParserUpdates(run, stream, parser.Finish());
        }
    }

    private void EmitParserUpdates(
        ManagedRun run,
        string stream,
        IReadOnlyList<TerminalLogUpdate> updates)
    {
        foreach (var update in updates)
        {
            var message = TerminalLogParser.LimitMessage(run.Redact(update.Message));
            var mode = update.Mode == "append" && IsWebpackProgress(update.Message)
                ? "progress"
                : update.Mode;
            LogReceived?.Invoke(this, new LogEvent(
                run.RunId,
                run.Project.Id,
                stream,
                message,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                mode));
        }
    }

    private static bool IsWebpackProgress(string message)
    {
        var lower = message.ToLowerInvariant();
        var marker = lower.IndexOf("[webpack.progress]", StringComparison.Ordinal);
        if (marker < 0) return false;
        var rest = lower[(marker + "[webpack.progress]".Length)..];
        if (rest.Length == 0 || !char.IsWhiteSpace(rest[0])) return false;
        rest = rest.TrimStart();
        var digits = rest.TakeWhile(char.IsAsciiDigit).Count();
        return digits is >= 1 and <= 3 && rest.Length > digits && rest[digits] == '%' &&
            (rest.Length == digits + 1 || char.IsWhiteSpace(rest[digits + 1]));
    }

    private static ProcessStartInfo CreateStartInfo(ProjectConfig project, ProjectTask task)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = WindowsShellResolver.ResolvePowerShell(),
            WorkingDirectory = project.Directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(WindowsShellResolver.BuildScript(task.Command));
        foreach (var variable in project.Env)
        {
            if (string.IsNullOrWhiteSpace(variable.Key) || variable.Key.Length > 128 ||
                variable.Key.Any(character => !(char.IsLetterOrDigit(character) || character is '_' or '-' or '.'))) continue;
            startInfo.Environment[variable.Key] = variable.Value;
        }
        return startInfo;
    }

    private sealed class ManagedRun
    {
        public ManagedRun(string runId, ProjectConfig project, ProjectTask task, Process process)
        {
            RunId = runId;
            Project = project;
            Task = task;
            Process = process;
            Pid = process.Id;
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _secrets = project.Env.Select(variable => variable.Value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        }

        public string RunId { get; }
        public ProjectConfig Project { get; }
        public ProjectTask Task { get; }
        public Process Process { get; }
        public long StartedAt { get; }
        public int Pid { get; }
        public WindowsJob? Job { get; set; }
        public bool StopRequested { get; set; }
        public bool RecoveringExit { get; set; }
        public bool StopVerified { get; set; }
        public TaskCompletionSource ExitConfirmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<RuntimeStatus> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim StopGate { get; } = new(1);
        public Dictionary<int, Process> PendingDescendants { get; } = [];
        public HashSet<int> UnverifiedDescendants { get; } = [];
        private readonly string[] _secrets;
        public List<Task> StreamTasks { get; } = [];
        public CancellationTokenSource PipeCancellation { get; } = new();

        public string Redact(string message)
        {
            foreach (var secret in _secrets) message = message.Replace(secret, "***", StringComparison.Ordinal);
            return message;
        }

        public RuntimeStatus CreateStatus(string state, int? pid, int? exitCode) => new(
            RunId, Project.Id, Task.Id, Task.Name, Task.Mode, state,
            pid is null ? null : (uint)pid, StartedAt, exitCode);

        public void DisposeProcess()
        {
            PipeCancellation.Dispose();
            Process.Dispose();
        }
    }

    internal static class WindowsProcessTree
    {
        public static IReadOnlyList<int> Descendants(int rootPid)
        {
            var parentByPid = new Dictionary<int, int>();
            var snapshot = CreateToolhelp32Snapshot(0x00000002, 0);
            if (snapshot == new IntPtr(-1)) return [];
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            try
            {
                var ok = Process32First(snapshot, ref entry);
                while (ok)
                {
                    parentByPid[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                    ok = Process32Next(snapshot, ref entry);
                }
            }
            finally { CloseHandle(snapshot); }
            if (!parentByPid.ContainsKey(rootPid)) return [];
            var tree = new HashSet<int> { rootPid };
            while (true)
            {
                var before = tree.Count;
                foreach (var (pid, parent) in parentByPid)
                    if (parent == rootPid || tree.Contains(parent)) tree.Add(pid);
                if (tree.Count == before) break;
            }
            tree.Remove(rootPid);
            return tree.ToArray();
        }

        public static void TerminatePid(int pid)
        {
            var handle = OpenProcess(0x0001, false, pid);
            if (handle == IntPtr.Zero) return;
            try { TerminateProcess(handle, 1); }
            finally { CloseHandle(handle); }
        }

        public static bool IsPresent(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return true;
            }
            catch (ArgumentException) { return false; }
        }

        public static Process? OpenTrackedProcess(int pid)
        {
            Process? process = null;
            try
            {
                process = Process.GetProcessById(pid);
                _ = process.SafeHandle;
                return process;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            process?.Dispose();
            return null;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
        }
    }

    private sealed class WindowsJob : IDisposable
    {
        private const uint JobObjectLimitKillOnJobClose = 0x2000;
        private const int JobObjectExtendedLimitInformationClass = 9;
        private IntPtr _handle;

        private WindowsJob(IntPtr handle) => _handle = handle;

        public static WindowsJob Attach(Process process)
        {
            var handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == IntPtr.Zero) ThrowLastError("无法创建 Windows Job Object");
            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var memory = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, memory, false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, memory, (uint)size))
                    ThrowLastError("无法配置 Windows Job Object");
                if (!AssignProcessToJobObject(handle, process.Handle))
                    ThrowLastError("无法将任务进程加入 Windows Job Object");
                return new WindowsJob(handle);
            }
            catch
            {
                CloseHandle(handle);
                throw;
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        public void Terminate()
        {
            if (_handle != IntPtr.Zero && !TerminateJobObject(_handle, 1))
                ThrowLastError("无法终止 Windows Job Object");
        }

        public bool HasActiveProcesses()
        {
            const int basicAccountingInformation = 1;
            if (!QueryInformationJobObject(_handle, basicAccountingInformation, out var info,
                    (uint)Marshal.SizeOf<JobObjectBasicAccountingInformation>(), IntPtr.Zero))
                ThrowLastError("无法确认 Windows Job Object 是否已清空");
            return info.ActiveProcesses > 0;
        }

        public void AttachPid(int processId)
        {
            if (_handle == IntPtr.Zero) return;
            var process = OpenProcess(0x0100 | 0x0001, false, processId);
            if (process == IntPtr.Zero) return;
            try { AssignProcessToJobObject(_handle, process); }
            finally { CloseHandle(process); }
        }

        public void Dispose()
        {
            if (_handle == IntPtr.Zero) return;
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        private static void ThrowLastError(string message) =>
            throw new InvalidOperationException($"{message}：{Marshal.GetLastWin32Error()}");

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(IntPtr job, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(IntPtr job, int infoClass,
            out JobObjectBasicAccountingInformation info, uint length, IntPtr returnLength);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicAccountingInformation
        {
            public long TotalUserTime;
            public long TotalKernelTime;
            public long ThisPeriodTotalUserTime;
            public long ThisPeriodTotalKernelTime;
            public uint TotalPageFaultCount;
            public uint TotalProcesses;
            public uint ActiveProcesses;
            public uint TotalTerminatedProcesses;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakJobMemoryUsed;
        }
    }
}
