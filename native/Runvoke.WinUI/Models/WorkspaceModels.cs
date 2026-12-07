using System.Text.Json.Serialization;

namespace Runvoke.WinUI.Models;

public sealed class EnvVariable
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public sealed class ProjectTask : INotifyPropertyChanged
{
    private string _activeStateText = string.Empty;
    private string _runtimeStateText = "待运行";

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Mode { get; set; } = "service";
    [JsonIgnore]
    public string ModeText => Mode == "once" ? "一次任务" : "常驻服务";
    [JsonIgnore]
    public string RuntimeStateText
    {
        get => _runtimeStateText;
        set
        {
            if (_runtimeStateText == value) return;
            _runtimeStateText = value;
            Notify(nameof(RuntimeStateText));
            Notify(nameof(ActionText));
        }
    }
    [JsonIgnore]
    public string ActionText => RuntimeStateText.StartsWith("运行中", StringComparison.Ordinal) ||
        RuntimeStateText.StartsWith("启动中", StringComparison.Ordinal) ||
        RuntimeStateText.StartsWith("停止中", StringComparison.Ordinal)
        ? "停止"
        : "启动";
    [JsonIgnore]
    public string KindLabel => Mode == "once" ? "一次" : "常驻";
    [JsonIgnore]
    public string ActiveStateText
    {
        get => _activeStateText;
        set
        {
            if (_activeStateText == value) return;
            var wasActive = _activeStateText.Length > 0;
            _activeStateText = value;
            Notify(nameof(ActiveStateText));
            Notify(nameof(RunningDotVisibility));
            Notify(nameof(PendingDotVisibility));
            if (wasActive == (_activeStateText.Length > 0)) return;
            Notify(nameof(ActiveVisibility));
            Notify(nameof(IdleVisibility));
            Notify(nameof(ActionHint));
        }
    }
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility ActiveVisibility => ActiveStateText.Length > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility IdleVisibility => ActiveStateText.Length > 0 ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility RunningDotVisibility => ActiveStateText == "运行中" ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility PendingDotVisibility => ActiveStateText.Length > 0 && ActiveStateText != "运行中" ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public string ActionHint => ActiveStateText.Length > 0 ? $"停止「{Name}」" : $"启动「{Name}」";

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

public sealed class SidebarRow : System.ComponentModel.INotifyPropertyChanged
{
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    private bool _isSelected;
    private string _state = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SelectedOpacity)));
        }
    }

    public double SelectedOpacity => _isSelected ? 1 : 0;

    public void RaiseAll() => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(string.Empty));

    private static Microsoft.UI.Xaml.Visibility Show(bool value) => value ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public bool IsHeader { get; set; }
    public ProjectGroup? Group { get; set; }
    public ProjectConfig? Project { get; set; }
    public string Name { get; set; } = string.Empty;
    public string CountLabel { get; set; } = string.Empty;
    public bool Collapsed { get; set; }
    public string State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IdleDotVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RunningDotVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BusyDotVisibility)));
        }
    }
    public int ExpandOrder { get; set; } = -1;
    public string Directory => Project?.Directory ?? string.Empty;
    public string PortLabel => Project?.PortLabel ?? string.Empty;
    public string DetailText
    {
        get
        {
            var parts = Directory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 3 ? $"…/{string.Join('/', parts[^3..])}" : Directory;
        }
    }
    public Microsoft.UI.Xaml.Visibility HeaderVisibility => Show(IsHeader);
    public Microsoft.UI.Xaml.Visibility ProjectVisibility => Show(!IsHeader);
    public Microsoft.UI.Xaml.Visibility MoreVisibility => Show(IsHeader && Group is not null);
    public Microsoft.UI.Xaml.Visibility PortVisibility => Show(PortLabel.Length > 0);
    public Microsoft.UI.Xaml.Visibility IdleDotVisibility => Show(State.Length == 0);
    public Microsoft.UI.Xaml.Visibility RunningDotVisibility => Show(State == "running");
    public Microsoft.UI.Xaml.Visibility BusyDotVisibility => Show(State is "starting" or "stopping");
}

public sealed class ProjectConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string? GroupId { get; set; }
    public string Command { get; set; } = string.Empty;
    public List<EnvVariable> Env { get; set; } = [];
    public ushort? Port { get; set; }
    public List<ProjectTask> Tasks { get; set; } = [];
    [JsonIgnore]
    public string GroupLabel { get; set; } = "未分组";
    [JsonIgnore]
    public bool ShowGroupLabel { get; set; }
    [JsonIgnore]
    public string StatusLabel { get; set; } = string.Empty;
    [JsonIgnore]
    public string PortLabel => Port is { } port ? $":{port}" : string.Empty;
}

public sealed class ProjectGroup
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Collapsed { get; set; }
    [JsonIgnore]
    public string CountLabel { get; set; } = "0";
}

public sealed class OpenSourceConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Executable { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
}

public sealed class McpConfig
{
    public bool Enabled { get; set; }
    public ushort Port { get; set; } = 38465;
    public string Token { get; set; } = string.Empty;
}

public sealed class WorkspaceStore
{
    public List<ProjectConfig> Projects { get; set; } = [];
    public List<ProjectGroup> Groups { get; set; } = [];
    public List<OpenSourceConfig> OpenSources { get; set; } = [];
    public McpConfig Mcp { get; set; } = new();
}

public sealed record TemporaryCommandRequest(string ProjectId, string Command);

public sealed class RuntimeStatus : EventArgs
{
    public RuntimeStatus(string runId, string projectId, string taskId, string taskName, string mode, string state, uint? pid, long? startedAt, int? exitCode)
    {
        RunId = runId; ProjectId = projectId; TaskId = taskId; TaskName = taskName; Mode = mode; State = state; Pid = pid; StartedAt = startedAt; ExitCode = exitCode;
    }
    public string RunId { get; }
    public string ProjectId { get; }
    public string TaskId { get; }
    public string TaskName { get; }
    public string Mode { get; }
    public string State { get; }
    public uint? Pid { get; }
    public long? StartedAt { get; }
    public int? ExitCode { get; }
    public string StateText => State switch
    {
        "starting" => "启动中",
        "running" => "运行中",
        "stopping" => "停止中",
        "stopped" => "已停止",
        "succeeded" => "已完成",
        "failed" => "失败",
        _ => State,
    };
    public string ExitCodeText => ExitCode is { } code ? $"退出码 {code}" : Pid is { } processId ? $"PID {processId}" : "—";
    [JsonIgnore]
    public bool CanRemove => State is not ("starting" or "running" or "stopping");
    [JsonIgnore]
    public string TimeText => ExitCode?.ToString() ?? Pid?.ToString() ?? "—";
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility RemoveVisibility => CanRemove ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility AccentDotVisibility => State is "running" or "starting" or "succeeded" ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility WarningDotVisibility => State == "stopping" ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility DangerDotVisibility => State == "failed" ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    [JsonIgnore]
    public Microsoft.UI.Xaml.Visibility IdleDotVisibility => State == "stopped" ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
}

public sealed record GitProjectStatus(
    string? Branch,
    int StagedChanges,
    int UnstagedChanges);
