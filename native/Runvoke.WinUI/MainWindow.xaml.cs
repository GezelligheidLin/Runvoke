using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Runvoke.WinUI.Controls;
using Runvoke.WinUI.Core;
using Runvoke.WinUI.Models;
using System.Text.Encodings.Web;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using WinRT.Interop;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace Runvoke.WinUI;

public sealed partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly IRunvokeCore _core = new NativeRunvokeCore(new WorkspaceStoreService());
    private readonly SettingsStoreService _settingsStore = new();
    private readonly AutostartService _autostart = new();
    private readonly UpdateService _updates = new();
    private readonly LogLinkService _logLinks = new();
    private readonly ConditionalWeakTable<TextBlock, List<(Microsoft.UI.Xaml.Documents.Hyperlink Link, string Url)>> _logBlockLinks = new();
    private TextBlock? _logMenuBlock;
    private Windows.Foundation.Point _logMenuPoint;
    private readonly NotificationService _notifications = new();
    private NotificationWindow? _notificationWindow;
    private TrayService? _tray;
    private readonly McpService _mcp;
    private AppSettings _settings = new();
    private ProjectConfig? _selectedProject;
    private ProjectGroup? _selectedGroup;
    private RuntimeStatus? _selectedRun;
    private GitProjectStatus? _gitStatus;
    private int _gitStatusRequest;
    private CancellationTokenSource? _gitStatusCancellation;
    private string _logFilter = "all";
    private string _projectSearch = string.Empty;
    private bool _windowActive = true;
    private bool _loadingSettings;
    private UpdateInfo? _pendingUpdate;
    private bool _installingUpdate;
    private DispatcherQueueTimer? _updateTimer;
    private readonly HashSet<string> _userStoppedRuns = [];
    private List<ProjectConfig>? _projectOrderBeforeDrag;
    private bool _resizingWorkspaceSidebar;
    private double _resizeStartWidth;
    private double _resizeStartX;
    private bool _resizingSettingsSidebar;
    private double _settingsResizeStartWidth;
    private double _settingsResizeStartX;
    private bool _allowClose;
    private AppWindow? _mainAppWindow;
    private CompanionWindow? _companionWindow;
    private AiCatalog? _aiCatalog;
    internal AiCatalog AiServices => _aiCatalog ??= new AiCatalog(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Runvoke", "ai-services.json"), new AiCredentials());
    internal Dictionary<Guid, AiConversation> Conversations { get; } = [];
    internal Dictionary<(Guid Service, string Folder), AiConversation> AgentConversations { get; } = [];
    internal Guid ChatServiceId { get; set; }

    internal void OpenAiSettings()
    {
        WorkspaceView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        SettingsSectionList.SelectedItem = AiSettingsItem;
        Activate();
    }
    private bool _rebuildingSidebar;
    private volatile bool _suppressWorkspaceReload;
    private int _workspaceReloadQueued;
    private bool _refreshingRuns;
    private bool _startupWorkspaceReady;
    private bool _startupSettingsReady;
    private bool _startupOverlayDismissed;
    private bool _startupOverlayLoaded;
    private IntPtr _mainHandle;
    private BackdropBrushHook? _backdrop;
    internal event Action? StartupReadyForHandoff;
    private bool _startupHandoffQueued;

    public ObservableCollection<ProjectConfig> Projects { get; } = [];
    public ObservableCollection<ProjectConfig> VisibleProjects { get; } = [];
    public ObservableCollection<SidebarRow> SidebarRows { get; } = [];
    public ObservableCollection<ProjectGroup> Groups { get; } = [];
    public ObservableCollection<ProjectTask> SelectedTasks { get; } = [];
    public ObservableCollection<RuntimeStatus> Runs { get; } = [];
    public ObservableCollection<RuntimeStatus> VisibleRuns { get; } = [];
    private IReadOnlyList<LogEvent> _logSnapshot = [];
    private int _logsDirty;
    private bool _holdingLogSnapshot;
    private ScrollViewer? _logScroller;
    private long? _localLogRowId;
    public ObservableCollection<LogLineView> VisibleLogLines { get; } = [];
    public ObservableCollection<OpenSourceConfig> OpenSources { get; } = [];

    public ProjectConfig? SelectedProject
    {
        get => _selectedProject;
        set
        {
            if (ReferenceEquals(_selectedProject, value)) return;
            // A workspace reload hands back fresh instances of the same project; keep run, log and Git view state intact.
            var previous = _selectedProject;
            var sameProject = value is not null && previous?.Id == value.Id;
            _selectedProject = value;
            RefreshSelectedTasks();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedProject)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedProjectName)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanStart)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanEdit)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedTasksEmptyVisibility)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedTasksEmptyText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectDirectoryText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectPortText)));
            SyncSidebarSelection();
            RefreshVisibleRuns();
            if (sameProject)
            {
                if (!string.Equals(previous!.Directory, value!.Directory, StringComparison.OrdinalIgnoreCase))
                    _ = LoadGitStatusAsync(value);
                return;
            }
            SelectedRun = Runs.FirstOrDefault(run => run.ProjectId == value?.Id && run.State is ("starting" or "running" or "stopping"))
                ?? Runs.FirstOrDefault(run => run.ProjectId == value?.Id);
            _ = LoadGitStatusAsync(value);
        }
    }

    public string SelectedProjectName => SelectedProject?.Name ?? "未选择项目";

    public string AppVersionText => $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"}";
    public Visibility SelectedTasksEmptyVisibility => SelectedTasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string SelectedTasksEmptyText => SelectedProject is null
        ? "从左侧选择一个项目开始管理任务。"
        : "当前项目还没有可运行的任务，请编辑项目后添加。";
    public Visibility LogEmptyVisibility => VisibleLogLines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string LogEmptyText => SelectedRun is null ? "从上方选择一个任务开始" : "等待任务输出";
    public string LogEmptyNote => SelectedRun is null ? "常驻服务和一次性任务可同时运行" : "标准输出和错误输出会显示在这里";
    public Visibility GitBranchVisibility => _gitStatus?.Branch is { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
    public string GitBranchName => _gitStatus?.Branch ?? string.Empty;
    public string GitStagedText => (_gitStatus?.StagedChanges ?? 0).ToString();
    public string GitUnstagedText => (_gitStatus?.UnstagedChanges ?? 0).ToString();
    public string TerminalTitle => SelectedRun?.TaskName ?? "运行日志";
    public string TerminalStateText => SelectedRun?.StateText ?? "等待任务";
    public Visibility LogControlsVisibility => SelectedRun is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility StopRunVisibility => SelectedRun is { State: "starting" or "running" or "stopping" } ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LocalLogLinkVisibility => CanOpenLocalLogLink ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ClearRunsVisibility => VisibleRuns.Any(run => run.CanRemove) ? Visibility.Visible : Visibility.Collapsed;
    public string VisibleRunCountText => VisibleRuns.Count.ToString();
    public Visibility RunListEmptyVisibility => VisibleRuns.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private static readonly string[] SelectedRunProperties =
    [
        nameof(LogEmptyText), nameof(LogEmptyNote), nameof(TerminalTitle), nameof(TerminalStateText),
        nameof(LogControlsVisibility), nameof(StopRunVisibility),
    ];

    private void NotifyProperties(params string[] properties)
    {
        foreach (var name in properties) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public ProjectGroup? SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (ReferenceEquals(_selectedGroup, value)) return;
            _selectedGroup = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedGroup)));
        }
    }

    public RuntimeStatus? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (ReferenceEquals(_selectedRun, value)) return;
            if (_refreshingRuns && value is null) return;
            bool changedRun = _selectedRun?.RunId != value?.RunId;
            _selectedRun = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedRun)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanStop)));
            if (changedRun) RefreshVisibleLogs(reset: true);
            NotifyProperties(SelectedRunProperties);
            if (changedRun) ScrollLogsToEnd();
        }
    }

    public bool CanStart => SelectedProject?.Tasks.Count > 0;
    public bool CanEdit => SelectedProject is not null;
    public bool CanStop => SelectedRun is { State: "running" or "stopping" };
    public int ActiveRunCount => Runs.Count(run => run.State is "starting" or "running" or "stopping");
    public bool HasActiveRuns => ActiveRunCount > 0;
    public string ActiveRunSummary => ActiveRunCount > 0 ? $"运行中：{ActiveRunCount}" : "当前没有运行任务";
    public string ProjectDirectoryText => SelectedProject?.Directory ?? "未选择项目";
    public string ProjectPortText => SelectedProject?.PortLabel ?? string.Empty;
    public Visibility ProjectPortVisibility => string.IsNullOrEmpty(ProjectPortText) ? Visibility.Collapsed : Visibility.Visible;
    public string ProjectCountSummary => ActiveRunCount > 0
        ? $"{ActiveRunCount} 个任务运行中 · 共 {Projects.Count} 个项目"
        : $"当前没有运行任务 · 共 {Projects.Count} 个项目";
    public string ProjectListEmptyText => Projects.Count == 0 ? "还没有接入项目" : "没有匹配的项目";
    public bool HasExpandedSection => !_settings.UngroupedCollapsed || Groups.Any(group => !group.Collapsed);
    public string ToggleAllGroupsLabel => HasExpandedSection ? "全部收起" : "全部展开";
    public bool AllGroupsCollapsed => !HasExpandedSection;
    public bool CanToggleAllGroups => string.IsNullOrWhiteSpace(_projectSearch) && (Groups.Count > 0 || Projects.Count > 0);
    public Visibility ProjectListEmptyVisibility => SidebarRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public string GitStatusText => _gitStatus is null
        ? "Git：未检测到仓库"
        : $"Git：{_gitStatus.Branch ?? "无分支"} · 暂存 {_gitStatus.StagedChanges} · 未暂存 {_gitStatus.UnstagedChanges}";
    public string GitBranchText => _gitStatus?.Branch is { Length: > 0 } branch ? branch : "Git：无分支";
    public bool CanOpenLocalLogLink => _localLogRowId.HasValue;

    public MainWindow()
    {
        InitializeComponent();
        var windowHandle = WindowNative.GetWindowHandle(this);
        _mainHandle = windowHandle;
        var (dark, reduceMotion) = _settingsStore.ReadStartupPreferences();
        if (dark) _settings.Theme = "dark";
        _settings.ReduceMotion = reduceMotion;
        DropRoot.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        _backdrop = new BackdropBrushHook(windowHandle, dark);
        InstallMinSizeConstraint(windowHandle);
        StartupPlacement.Apply(windowHandle);
        StartupOverlay.Loaded += (_, _) =>
        {
            _startupOverlayLoaded = true;
            AnimateStartupContent();
            StartStartupWork();
            DismissStartupOverlayWhenReady();
        };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        HandCursor.Attach(RootGrid);
        HandCursor.SetResizeCursor(WorkspaceSplitterHost);
        HandCursor.SetResizeCursor(WorkspaceSplitterSurface);
        HandCursor.SetResizeCursor(SettingsSplitterHost);
        HandCursor.SetResizeCursor(SettingsSplitterSurface);
        AttachProjectDrag();
        NotifPositionPillHost.Loaded += (_, _) => UpdateNotificationPositionPill(animate: false);
        // The pill host sits in a Collapsed panel at startup, so its width is zero until the
        // section is first shown; reposition when it gains a real size instead of staying at (0,0).
        NotifPositionPillHost.SizeChanged += (_, _) => UpdateNotificationPositionPill(animate: false);
        if (string.Equals(Environment.GetEnvironmentVariable("RUNVOKE_SHOW_TESTS"), "1", StringComparison.Ordinal))
            TestSettingsItem.Visibility = Visibility.Visible;
        // Tray and notification window creation is deferred to the first activation, when the window handle is stable.
        _mcp = new McpService(_core);
        _mcp.ConfirmActionAsync = (message, primaryText) =>
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            DispatcherQueue.TryEnqueue(async () =>
            {
                try { completion.TrySetResult(await ConfirmAsync(null, message, primaryText, primaryText == "删除")); }
                catch (Exception error) { completion.TrySetException(error); }
            });
            return completion.Task;
        };
        _mcp.InstallUpdateRequested += (_, update) => DispatcherQueue.TryEnqueue(() => _ = ConfirmAndInstallUpdateAsync(update));
        _mcp.AgentImportRequested += (_, candidates) => DispatcherQueue.TryEnqueue(() => _ = ConfirmAndImportAgentProjectsAsync(candidates));
        _mcp.SettingsUpdateRequested += (_, request) => DispatcherQueue.TryEnqueue(() => _ = ApplyMcpSettingsAsync(request));
        Closed += async (_, _) => await _mcp.StopAsync();
        Closed += (_, _) => _notifications.Dispose();
        Closed += (_, _) => _tray?.Dispose();
        Closed += (_, _) => _companionWindow?.Close();
        Closed += (_, _) =>
        {
            _backdrop?.Dispose();
            _backdrop = null;
        };
        Closed += (_, _) =>
        {
            _gitStatusRequest++;
            _gitStatusCancellation?.Cancel();
        };
        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            if (_mainAppWindow is null)
            {
                var handle = WindowNative.GetWindowHandle(this);
                _mainHandle = handle;
                _mainAppWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(handle));
                var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Runvoke.ico");
                if (File.Exists(iconPath)) _mainAppWindow.SetIcon(iconPath);
                _mainAppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
                var titleBarScale = GetWindowScale(handle);
                var titleBarPixels = _mainAppWindow.TitleBar.Height;
                if (titleBarScale > 0 && titleBarPixels > 0)
                    TitleBarRow.Height = new GridLength(Math.Max(24, titleBarPixels / titleBarScale));
                ApplyTitleBarTheme(_settings.Theme == "dark");
                _mainAppWindow.Closing += MainAppWindow_Closing;
                InstallMinSizeConstraint(handle);
            }
        };
        _core.RuntimeStatusChanged += (_, status) => DispatcherQueue.TryEnqueue(() => ApplyRuntimeStatus(status));
        // Readers publish into bounded per-run histories. One dirty bit coalesces even a
        // burst larger than the entire history, without queueing work per output line.
        _core.LogReceived += MarkLogsDirty;
        var logTimer = DispatcherQueue.CreateTimer();
        logTimer.Interval = TimeSpan.FromMilliseconds(50);
        logTimer.Tick += (_, _) =>
        {
            if (Interlocked.Exchange(ref _logsDirty, 0) != 0) RefreshVisibleLogs();
        };
        logTimer.Start();
        Closed += (_, _) => { logTimer.Stop(); _core.LogReceived -= MarkLogsDirty; };
        _core.WorkspaceChanged += (_, _) =>
        {
            // Checked when the event fires: our own saves raise it synchronously while the flag is still set.
            if (_suppressWorkspaceReload || Interlocked.Exchange(ref _workspaceReloadQueued, 1) == 1) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _workspaceReloadQueued, 0);
                _ = LoadWorkspaceAsync();
            });
        };
        UpdateLogFilterButtons();
        _updateTimer = DispatcherQueue.CreateTimer();
        _updateTimer.Interval = TimeSpan.FromMinutes(30);
        _updateTimer.Tick += async (_, _) => await CheckForUpdateAsync(false);
        _updateTimer.Start();
    }

    // Startup loads and tray creation are deferred until the splash frame is on screen; doing
    // them in the constructor blocked the first XAML frame and left a blank canvas on startup.
    private bool _startupWorkStarted;
    private void StartStartupWork()
    {
        if (_startupWorkStarted) return;
        _startupWorkStarted = true;
        var tray = _tray ??= new TrayService(ActivateWindow, StopAllFromTrayAsync, ExitFromTray);
        tray.SetVisible(_settings.MinimizeToTray);
        _ = DiagnosticLog.ObserveAsync(LoadWorkspaceAsync(), "Startup.LoadWorkspace");
        _ = DiagnosticLog.ObserveAsync(LoadSettingsAsync(), "Startup.LoadSettings");
    }

    public MainWindow ViewModel => this;

    internal bool ReduceWindowMotion => _settings.ReduceMotion;

    private void OpenCompanionWindow_Click(object sender, RoutedEventArgs args)
    {
        if (_mainAppWindow is null) return;
        try
        {
            if (_companionWindow is null)
            {
                var window = new CompanionWindow(this, _mainAppWindow);
                _companionWindow = window;
                window.Closed += (_, _) => _companionWindow = null;
                window.SetTheme(DropRoot.RequestedTheme);
            }
            _companionWindow.Show();
        }
        catch (Exception error)
        {
            DiagnosticLog.Error("CompanionWindow.Open", error);
            ShowToast("无法打开子窗口", error: true);
        }
    }

    private void EnsureNotificationWindow(IntPtr ownerHandle)
    {
        if (_notificationWindow is not null) return;
        try
        {
            var window = new NotificationWindow();
            _notifications.Initialize(window, _settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking, ownerHandle);
            _notificationWindow = window;
            window.SetTheme(_settings.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light);
        }
        catch (Exception error)
        {
            DiagnosticLog.Error("EnsureNotificationWindow", error);
            _notifications.Dispose();
            _notificationWindow = null;
        }
    }

    private void ActivateWindow()
    {
        _windowActive = true;
        var handle = WindowNative.GetWindowHandle(this);
        ShowWindow(handle, 9);
        SetForegroundWindow(handle);
        Activate();
    }

    private void MainAppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_allowClose || !_settings.MinimizeToTray) return;
        args.Cancel = true;
        _windowActive = false;
        sender.Hide();
    }

    private void ExitFromTray()
    {
        _allowClose = true;
        Close();
    }

    private async Task StopAllFromTrayAsync()
    {
        try
        {
            await StopAllForUserAsync();
        }
        catch (Exception error)
        {
            DispatcherQueue.TryEnqueue(() => _ = ShowErrorAsync("停止全部任务失败", error));
        }
    }

    private async Task StopAllForUserAsync()
    {
        foreach (var run in Runs.Where(run => run.State is "starting" or "running" or "stopping"))
            _userStoppedRuns.Add(run.RunId);
        await _core.StopAllAsync();
    }

    private static double GetWindowScale(IntPtr handle)
    {
        var dpi = GetDpiForWindow(handle);
        return dpi > 0 ? dpi / 96.0 : 1;
    }

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")]
    private static extern int GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr handle);

    public event PropertyChangedEventHandler? PropertyChanged;

    private async Task LoadWorkspaceAsync()
    {
        try
        {
            var selectedProjectId = _selectedProject?.Id;
            var workspace = await _core.LoadWorkspaceAsync();
            Projects.Clear();
            Groups.Clear();
            foreach (var group in workspace.Groups) Groups.Add(group);
            foreach (var project in workspace.Projects) Projects.Add(project);
            OpenSources.Clear();
            foreach (var source in workspace.OpenSources) OpenSources.Add(source);
            RefreshVisibleProjects();
            SelectedProject = Projects.FirstOrDefault(project => project.Id == selectedProjectId) ?? Projects.FirstOrDefault();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectCountSummary)));
            EmptyWorkspaceView.Visibility = Projects.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _ = PrefetchGitStatusAsync();
        }
        catch (Exception error) { await ShowErrorAsync("无法读取项目配置", error); }
        finally
        {
            if (!_startupWorkspaceReady)
            {
                _startupWorkspaceReady = true;
                DismissStartupOverlayWhenReady();
            }
        }
    }

    private void DropRoot_DragOver(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(StandardDataFormats.StorageItems))
        {
            args.AcceptedOperation = DataPackageOperation.None;
            DropOverlay.Visibility = Visibility.Collapsed;
            DropScale.ScaleX = DropScale.ScaleY = 1;
            return;
        }
        DropOverlay.Visibility = Visibility.Visible;
        if (!_settings.ReduceMotion) DropScale.ScaleX = DropScale.ScaleY = 0.995;
        args.AcceptedOperation = DataPackageOperation.Copy;
    }

    private void DropRoot_ContextRequested(UIElement sender, ContextRequestedEventArgs args) => args.Handled = true;

    private readonly Dictionary<string, SidebarRow> _sidebarRowCache = [];

    private void RebuildSidebarRows()
    {
        var keyword = _projectSearch.Trim();
        var searching = keyword.Length > 0;
        bool Matches(ProjectConfig project) => !searching ||
            string.Join(" ", project.Name, project.Directory, project.Command).Contains(keyword, StringComparison.OrdinalIgnoreCase);
        SidebarRow Reuse(string key, Func<SidebarRow> create)
        {
            if (!_sidebarRowCache.TryGetValue(key, out var row))
            {
                row = create();
                _sidebarRowCache[key] = row;
            }
            return row;
        }
        var rows = new List<SidebarRow>();
        var expandOrder = 0;
        void AddSection(string keyPrefix, ProjectGroup? group, string name, bool collapsed, List<ProjectConfig> items, bool showHeader)
        {
            if (searching && items.Count == 0) return;
            var hidden = showHeader && !searching && collapsed;
            if (showHeader)
            {
                var header = Reuse(keyPrefix, () => new SidebarRow { IsHeader = true });
                header.Group = group;
                header.Project = null;
                header.Name = name;
                header.CountLabel = items.Count.ToString();
                header.Collapsed = hidden;
                header.State = string.Empty;
                header.RaiseAll();
                rows.Add(header);
            }
            if (hidden) return;
            foreach (var project in items)
            {
                var row = Reuse("p:" + project.Id, () => new SidebarRow());
                row.IsHeader = false;
                row.Group = null;
                row.Project = project;
                row.Name = project.Name;
                row.State = SidebarRunState(project.Id);
                if (_pendingExpandProjects?.Contains(project.Id) == true && !SidebarRows.Contains(row))
                    row.ExpandOrder = expandOrder++;
                row.RaiseAll();
                rows.Add(row);
            }
        }
        foreach (var group in Groups)
            AddSection("g:" + group.Id, group, group.Name, group.Collapsed,
                Projects.Where(project => project.GroupId == group.Id && Matches(project)).ToList(), true);
        var knownGroups = Groups.Select(group => group.Id).ToHashSet();
        var ungrouped = Projects.Where(project => (project.GroupId is null || !knownGroups.Contains(project.GroupId)) && Matches(project)).ToList();
        if (ungrouped.Count > 0 || (!searching && Groups.Count > 0))
            AddSection("ug", null, "未分组", _settings.UngroupedCollapsed, ungrouped,
                Groups.Count > 0 || (!searching && _settings.UngroupedCollapsed));
        _pendingExpandProjects = null;
        ApplySidebarRows(rows, searching);
    }

    private void ApplySidebarRows(List<SidebarRow> rows, bool searching)
    {
        _rebuildingSidebar = true;
        var expandBefore = default(Dictionary<SidebarRow, double>);
        if (!SidebarRows.SequenceEqual(rows))
        {
            if (_dragActive && _dragSlots.Count > 0) EndDragVisuals();
            expandBefore = CaptureRowPositions(rows);
            var desired = new HashSet<SidebarRow>(rows);
            for (var index = SidebarRows.Count - 1; index >= 0; index--)
                if (!desired.Contains(SidebarRows[index])) SidebarRows.RemoveAt(index);
            for (var index = 0; index < rows.Count; index++)
            {
                if (index < SidebarRows.Count && ReferenceEquals(SidebarRows[index], rows[index])) continue;
                var existing = SidebarRows.IndexOf(rows[index]);
                if (existing >= 0) SidebarRows.Move(existing, index);
                else SidebarRows.Insert(index, rows[index]);
            }
            foreach (var stale in _sidebarRowCache.Where(pair => !desired.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
                _sidebarRowCache.Remove(stale);
            if (expandBefore is not null)
            {
                ProjectListView.UpdateLayout();
                SlideRowsToNewPositions(expandBefore);
            }
        }
        _rebuildingSidebar = false;
        SyncGroupChevrons();
        SyncSidebarSelection();
        SettleSidebarSpacer();
    }

    private void SyncSidebarSelection()
    {
        _rebuildingSidebar = true;
        var changed = new List<SidebarRow>();
        foreach (var row in SidebarRows)
        {
            var selected = row.Project is not null && row.Project.Id == _selectedProject?.Id;
            if (row.IsSelected != selected) changed.Add(row);
            row.IsSelected = selected;
        }
        ProjectListView.SelectedItem = SidebarRows.FirstOrDefault(row => row.IsSelected);
        _rebuildingSidebar = false;
        foreach (var row in changed) AnimateRowSelection(row);
    }

    private void Project_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: SidebarRow { Project: { } project } })
            SelectedProject = project;
        args.Handled = true;
    }

    private void ProjectListView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_rebuildingSidebar) return;
        if (ProjectListView.SelectedItem is SidebarRow { Project: { } project }) SelectedProject = project;
        else SyncSidebarSelection();
    }

    private async void SidebarHeader_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.Tag is not SidebarRow row || _projectSearch.Trim().Length > 0 || _sidebarToggling) return;
        if (row.Group is not { } group)
        {
            await ToggleUngroupedAsync(row);
            return;
        }
        _sidebarToggling = true;
        ClearRowHovers();
        var previous = group.Collapsed;
        var collapse = !previous;
        RotateChevron(row, collapse);
        if (collapse)
            await CollapseRowsAsync(item => item.Project?.GroupId == group.Id);
        else
            QueueExpand(Projects.Where(project => project.GroupId == group.Id).Select(project => project.Id));
        group.Collapsed = collapse;
        // Update the sidebar first so the expand animation never waits on disk I/O.
        if (collapse) PadSidebarBeforeCollapse();
        RefreshVisibleProjects();
        ReleaseCollapsedRows();
        ClearExpandFlagsSoon();
        _sidebarToggling = false;
        _suppressWorkspaceReload = true;
        try { await _core.SaveGroupAsync(group); }
        catch (Exception error)
        {
            group.Collapsed = previous;
            RotateChevron(row, previous);
            RefreshVisibleProjects();
            await ShowErrorAsync("保存分组状态失败", error);
        }
        finally { _suppressWorkspaceReload = false; }
    }

    private void OpenProjectMenu_Opening(object? sender, object args)
    {
        OpenProjectMenu.Items.Clear();
        foreach (var source in OpenSources)
        {
            var item = new MenuFlyoutItem { Text = $"用 {source.Name} 打开", Tag = source };
            item.Click += OpenSourceButton_Click;
            OpenProjectMenu.Items.Add(item);
        }
        if (OpenSources.Count == 0)
        {
            var code = new MenuFlyoutItem { Text = "用 VS Code 打开" };
            code.Click += OpenProjectInCodeButton_Click;
            OpenProjectMenu.Items.Add(code);
        }
        var explorer = new MenuFlyoutItem { Text = "在文件管理器中打开" };
        explorer.Click += OpenProjectDirectoryButton_Click;
        OpenProjectMenu.Items.Add(explorer);
    }

    private void TemporaryCommandTextBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        RunTemporaryCommandButton_Click(sender, args);
    }

    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TerminalTextBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 0xE5, 0xE0, 0xD7));
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TerminalErrorBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 0xED, 0xAA, 0xA1));
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TerminalLinkBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 0x9F, 0xC7, 0xA2));
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TerminalLinkFocusBrush = new(Microsoft.UI.ColorHelper.FromArgb(255, 0xC3, 0xDE, 0xC1));
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TerminalFilterActiveBrush = new(Microsoft.UI.ColorHelper.FromArgb(0x24, 255, 255, 255));
    private static readonly Microsoft.UI.Xaml.Media.SolidColorBrush TransparentBrush = new(Microsoft.UI.Colors.Transparent);

    private void LogText_Loaded(object sender, RoutedEventArgs args)
    {
        var block = (TextBlock)sender;
        block.Loaded -= LogText_Loaded;
        block.RegisterPropertyChangedCallback(FrameworkElement.TagProperty, (target, _) => RenderLogText((TextBlock)target));
        var menu = new MenuFlyout();
        menu.Opening += LogLinkMenu_Opening;
        block.ContextFlyout = menu;
        block.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(LogText_PointerPressed), true);
        RenderLogText(block);
    }

    private void RenderLogText(TextBlock block)
    {
        block.Inlines.Clear();
        _logBlockLinks.Remove(block);
        if (block.Tag is not IReadOnlyList<LogLineSegment> segments) return;
        block.Foreground = block.DataContext is LogLineView { IsError: true } ? TerminalErrorBrush : TerminalTextBrush;
        var links = new List<(Microsoft.UI.Xaml.Documents.Hyperlink Link, string Url)>();
        foreach (var segment in segments)
        {
            if (segment.Url is not { } url)
            {
                block.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = segment.Text });
                continue;
            }
            var link = new Microsoft.UI.Xaml.Documents.Hyperlink { Foreground = TerminalLinkBrush, AllowFocusOnInteraction = false };
            link.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = segment.Text });
            link.Click += (_, _) => _ = HandleLogLinkAsync(url);
            link.GotFocus += (_, _) =>
            {
                if (link.FocusState == FocusState.Keyboard) link.Foreground = TerminalLinkFocusBrush;
            };
            link.LostFocus += (_, _) => link.Foreground = TerminalLinkBrush;
            block.Inlines.Add(link);
            links.Add((link, url));
        }
        if (links.Count > 0) _logBlockLinks.Add(block, links);
    }

    private void LogText_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (sender is not TextBlock block) return;
        var point = args.GetCurrentPoint(block);
        if (!point.Properties.IsRightButtonPressed) return;
        _logMenuBlock = block;
        _logMenuPoint = point.Position;
    }

    private void LogLinkMenu_Opening(object? sender, object args)
    {
        if (sender is not MenuFlyout flyout || _logMenuBlock is not { } block) return;
        flyout.Items.Clear();
        if (FindLogLinkAt(block, _logMenuPoint) is { } url)
        {
            var copyLink = new MenuFlyoutItem { Text = "复制链接" };
            copyLink.Click += (_, _) => CopyLogLink(url);
            var openLink = new MenuFlyoutItem { Text = "在浏览器中打开" };
            openLink.Click += (_, _) => OpenLogLink(url);
            flyout.Items.Add(copyLink);
            flyout.Items.Add(openLink);
            return;
        }
        var selected = block.SelectedText;
        if (!string.IsNullOrEmpty(selected))
        {
            var copy = new MenuFlyoutItem { Text = "复制" };
            copy.Click += (_, _) => CopyLogSelection(selected);
            flyout.Items.Add(copy);
        }
        var selectAll = new MenuFlyoutItem { Text = "全选" };
        selectAll.Click += (_, _) => block.SelectAll();
        flyout.Items.Add(selectAll);
    }

    private string? FindLogLinkAt(TextBlock block, Windows.Foundation.Point point)
    {
        if (!_logBlockLinks.TryGetValue(block, out var links)) return null;
        foreach (var (link, url) in links)
            if (GetLogLinkBounds(link).Any(rect => rect.Contains(point))) return url;
        return null;
    }

    private static List<Windows.Foundation.Rect> GetLogLinkBounds(Microsoft.UI.Xaml.Documents.Hyperlink link)
    {
        var lines = new List<Windows.Foundation.Rect>();
        var startOffset = link.ContentStart.Offset;
        var endOffset = link.ContentEnd.Offset;
        for (var position = link.ContentStart; position is not null && position.Offset <= endOffset;)
        {
            if (position.Offset < endOffset) Include(position.GetCharacterRect(Microsoft.UI.Xaml.Documents.LogicalDirection.Forward));
            if (position.Offset > startOffset) Include(position.GetCharacterRect(Microsoft.UI.Xaml.Documents.LogicalDirection.Backward));
            var next = position.GetPositionAtOffset(1, Microsoft.UI.Xaml.Documents.LogicalDirection.Forward);
            if (next is null || next.Offset <= position.Offset) break;
            position = next;
        }
        return lines;

        void Include(Windows.Foundation.Rect caret)
        {
            if (caret.Height <= 0) return;
            var index = lines.FindIndex(line => Math.Abs(line.Y - caret.Y) < 0.1 && Math.Abs(line.Height - caret.Height) < 0.1);
            if (index < 0) lines.Add(caret);
            else
            {
                // GetCharacterRect returns zero-width caret bounds; combine positions into a line hit area.
                var line = lines[index];
                line.Union(caret);
                lines[index] = line;
            }
        }
    }

    private void OpenLogLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        try { _logLinks.Open(uri); }
        catch (Exception error) { _ = ShowErrorAsync("打开日志链接失败", error); }
    }

    private void CopyLogLink(string url)
    {
        try
        {
            CopyText(url);
            ShowToast("链接已复制");
        }
        catch (Exception error) { _ = ShowErrorAsync("复制链接失败", error); }
    }

    private void CopyLogSelection(string text)
    {
        try
        {
            CopyText(text);
            ShowToast("内容已复制");
        }
        catch (Exception error) { _ = ShowErrorAsync("复制失败", error); }
    }

    private async Task HandleLogLinkAsync(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return;
        var copy = string.Equals(_settings.LogLinkAction, "copy", StringComparison.OrdinalIgnoreCase);
        try
        {
            if (copy)
            {
                CopyText(uri.AbsoluteUri);
                ShowToast("链接已复制");
            }
            else
            {
                _logLinks.Open(uri);
            }
        }
        catch (Exception error) { await ShowErrorAsync(copy ? "复制链接失败" : "打开日志链接失败", error); }
    }

    private void UpdateLogFilterButtons()
    {
        LogFilterAllButton.Background = _logFilter == "all" ? TerminalFilterActiveBrush : TransparentBrush;
        LogFilterStdoutButton.Background = _logFilter == "stdout" ? TerminalFilterActiveBrush : TransparentBrush;
        LogFilterStderrButton.Background = _logFilter == "stderr" ? TerminalFilterActiveBrush : TransparentBrush;
    }

    private void DropRoot_DragLeave(object sender, DragEventArgs args)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        DropScale.ScaleX = DropScale.ScaleY = 1;
    }

    private async void DropRoot_Drop(object sender, DragEventArgs args)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        DropScale.ScaleX = DropScale.ScaleY = 1;
        if (!args.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await args.DataView.GetStorageItemsAsync();
            var workspace = await _core.LoadWorkspaceAsync();
            var existing = workspace.Projects
                .Select(project => NormalizeDirectory(project.Directory))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = false;
            foreach (var folder in items.OfType<StorageFolder>())
            {
                try
                {
                    var path = NormalizeDirectory(folder.Path);
                    if (!Directory.Exists(path) || !existing.Add(path)) continue;
                    await _core.CreateDetectedProjectAsync(path);
                    added = true;
                }
                catch (ArgumentException) { }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (InvalidOperationException) { }
            }
            if (added) await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("添加项目失败", error); }
    }

    private void ProjectScroll_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        RecomputeWorkbenchHeight();
        DispatcherQueue.TryEnqueue(RecomputeWorkbenchHeight);
        if (args.PreviousSize.Height > args.NewSize.Height && ProjectScroll.VerticalOffset > 0)
            DispatcherQueue.TryEnqueue(() => ProjectScroll.ChangeView(null, 0, null, true));
    }

    private void ProjectPane_SizeChanged(object sender, SizeChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(RecomputeWorkbenchHeight);

    private void TaskDeckPanel_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (TaskColumnsFor(args.NewSize.Width) != _taskColumns) BuildTaskCards();
        RecomputeWorkbenchHeight();
    }

    private const double TaskCardMinWidth = 210;
    private const int TaskCardMaxColumns = 4;
    private int _taskColumns;

    private int TaskColumnsFor(double width) =>
        width <= 0 ? TaskCardMaxColumns : Math.Clamp((int)((width + TaskGridPanel.ColumnSpacing) / (TaskCardMinWidth + TaskGridPanel.ColumnSpacing)), 1, TaskCardMaxColumns);

    private void TaskSection_SizeChanged(object sender, SizeChangedEventArgs args) => RecomputeWorkbenchHeight();

    private void RecomputeWorkbenchHeight()
    {
        var available = ProjectScroll.ActualHeight - TaskSection.ActualHeight - 54;
        if (available <= 0) return;
        var target = Math.Max(380, available);
        if (double.IsNaN(WorkbenchBorder.Height) || Math.Abs(WorkbenchBorder.Height - target) > 0.5) WorkbenchBorder.Height = target;
    }

    // Cards keep a fixed slot width (up to three per row) so one task does not stretch across the whole page,
    // and wrap onto further rows when the content area is too narrow.
    private void BuildTaskCards()
    {
        TaskGridPanel.Children.Clear();
        TaskGridPanel.ColumnDefinitions.Clear();
        TaskGridPanel.RowDefinitions.Clear();
        _taskColumns = TaskColumnsFor(TaskDeckPanel.ActualWidth);
        for (var column = 0; column < _taskColumns; column++)
            TaskGridPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (TaskDeckPanel.Resources.TryGetValue("TaskCardTemplate", out var resource) && resource is DataTemplate template)
        {
            for (var index = 0; index < SelectedTasks.Count; index++)
            {
                if (index % _taskColumns == 0) TaskGridPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var card = (FrameworkElement)template.LoadContent();
                card.DataContext = SelectedTasks[index];
                Grid.SetColumn(card, index % _taskColumns);
                Grid.SetRow(card, index / _taskColumns);
                TaskGridPanel.Children.Add(card);
            }
        }
    }

    private static string NormalizeDirectory(string directory) => PathNormalization.Directory(directory);

    private static string GetDirectoryName(string directory)
    {
        var normalized = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Path.GetFileName(normalized) is { Length: > 0 } name ? name : normalized;
    }

    private readonly Dictionary<string, GitProjectStatus?> _gitStatusCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _gitPrefetchRunning;

    private void SetGitStatus(GitProjectStatus? status)
    {
        _gitStatus = status;
        NotifyProperties(nameof(GitBranchVisibility), nameof(GitBranchName), nameof(GitStagedText), nameof(GitUnstagedText));
    }

    // Show the cached status at once, then refresh it in the background and only repaint when it actually changed.
    private async Task LoadGitStatusAsync(ProjectConfig? project)
    {
        var request = ++_gitStatusRequest;
        _gitStatusCancellation?.Cancel();
        _gitStatusCancellation = null;
        GitProjectStatus? cached = null;
        if (project is not null) _gitStatusCache.TryGetValue(project.Directory, out cached);
        if (!Equals(_gitStatus, cached)) SetGitStatus(cached);
        if (project is null) return;
        var cancellation = new CancellationTokenSource();
        _gitStatusCancellation = cancellation;
        try
        {
            var status = await _core.GetGitStatusAsync(project.Directory, cancellation.Token);
            if (request != _gitStatusRequest) return;
            _gitStatusCache[project.Directory] = status;
            if (!Equals(status, _gitStatus)) SetGitStatus(status);
        }
        catch { /* Git is optional for a project. */ }
        finally
        {
            if (ReferenceEquals(_gitStatusCancellation, cancellation)) _gitStatusCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task PrefetchGitStatusAsync()
    {
        if (_gitPrefetchRunning) return;
        _gitPrefetchRunning = true;
        try
        {
            foreach (var directory in Projects.Select(project => project.Directory).ToArray())
            {
                if (_gitStatusCache.ContainsKey(directory)) continue;
                try { _gitStatusCache.TryAdd(directory, await _core.GetGitStatusAsync(directory)); }
                catch { /* Git is optional for a project. */ }
            }
        }
        finally { _gitPrefetchRunning = false; }
    }

    private async void CopyProjectPathButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedProject is null) return;
        try { CopyText(SelectedProject.Directory); ShowToast("路径已复制"); }
        catch (Exception error) { await ShowErrorAsync("复制项目路径失败", error); }
    }

    private async void CopyGitStatusButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedProject is null) return;
        try { CopyText(GitStatusText); ShowToast("Git 状态已复制"); }
        catch (Exception error) { await ShowErrorAsync("复制 Git 状态失败", error); }
    }

    private async void CopyGitBranchButton_Click(object sender, RoutedEventArgs args)
    {
        if (_gitStatus?.Branch is not { Length: > 0 } branch) return;
        try { CopyText(branch); ShowToast("分支已复制"); }
        catch (Exception error) { await ShowErrorAsync("复制 Git 分支失败", error); }
    }

    private async void OpenProjectDirectoryButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedProject is null) return;
        try { _core.OpenProjectDirectory(SelectedProject.Directory); }
        catch (Exception error) { await ShowErrorAsync("打开项目目录失败", error); }
    }

    private async void OpenProjectInCodeButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedProject is null) return;
        try { _core.OpenProjectInVisualStudioCode(SelectedProject.Directory); }
        catch (Exception error) { await ShowErrorAsync("打开 VS Code 失败", error); }
    }

    private async Task LoadSettingsAsync()
    {
        _loadingSettings = true;
        try
        {
            _settings = await _settingsStore.LoadAsync();
            _mcp.PreviewUpdatesEnabled = _settings.PreviewUpdatesEnabled;
            WorkspaceSidebarColumn.Width = new GridLength(Math.Clamp(_settings.WorkspaceSidebarWidth, 220, 420));
            SettingsSidebarColumn.Width = new GridLength(Math.Clamp(_settings.SettingsSidebarWidth, 200, 360));
            _notifications.Configure(_settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking);
            ApplyTheme();
            RefreshVisibleProjects();
            GithubLinkCheckBox.IsChecked = _settings.GithubLinkVisible;
            WorkspaceGithubButton.Visibility = _settings.GithubLinkVisible ? Visibility.Visible : Visibility.Collapsed;
            AutostartCheckBox.IsChecked = _settings.AutostartEnabled;
            PreviewUpdatesCheckBox.IsChecked = _settings.PreviewUpdatesEnabled;
            TrayEnabledCheckBox.IsChecked = _settings.MinimizeToTray;
            ReduceMotionCheckBox.IsChecked = _settings.ReduceMotion;
            ApplySidebarTransitions();
            _tray?.SetVisible(_settings.MinimizeToTray);
            NotificationStackingCheckBox.IsChecked = _settings.NotificationStacking;
            McpEnabledCheckBox.IsChecked = _settings.McpEnabled;
            McpSilentCheckBox.IsChecked = _settings.McpSilentExecution;
            _mcp.SilentExecutionEnabled = _settings.McpSilentExecution;
            ApplyMcpToolSettingsToUi();
            UpdateMcpStatusUi();
            SetThemeRadios(_settings.Theme);
            SetLogLinkRadios(_settings.LogLinkAction);
            SetNotificationPositionRadios(_settings.NotificationPosition);
            SelectComboTag(TestNotificationPositionComboBox, _settings.NotificationPosition);
            SelectComboTag(ImportSourceComboBox, "vscode");
            if (_settings.McpEnabled) await StartMcpAsync();
            _ = CheckForUpdateAsync(false);
            DispatcherQueue.TryEnqueue(() => _ = MaybePromptProjectImportAsync());
        }
        catch (Exception error) { await ShowErrorAsync("读取设置失败", error); }
        finally
        {
            _loadingSettings = false;
            if (!_startupSettingsReady)
            {
                _startupSettingsReady = true;
                DismissStartupOverlayWhenReady();
            }
        }
    }

    private void DismissStartupOverlayWhenReady()
    {
        if (!_startupWorkspaceReady || !_startupSettingsReady || _startupOverlayDismissed || !_startupOverlayLoaded) return;
        _startupOverlayDismissed = true;
        StartupOverlay.IsHitTestVisible = false;
        if (_settings.ReduceMotion)
        {
            StartupOverlay.Visibility = Visibility.Collapsed;
            QueueStartupHandoffReady();
            QueueNotificationPreheat();
            return;
        }

        var fade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, StartupOverlay);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) =>
        {
            StartupOverlay.Visibility = Visibility.Collapsed;
            QueueStartupHandoffReady();
            QueueNotificationPreheat();
        };
        storyboard.Begin();
    }

    private void QueueStartupHandoffReady()
    {
        if (_startupHandoffQueued) return;
        _startupHandoffQueued = true;
        CompositionTarget.Rendering += OnStartupHandoffRendering;
    }

    private void OnStartupHandoffRendering(object? sender, object args)
    {
        CompositionTarget.Rendering -= OnStartupHandoffRendering;
        DispatcherQueue.TryEnqueue(() => StartupReadyForHandoff?.Invoke());
    }

    private void AnimateStartupContent()
    {
        if (_settings.ReduceMotion)
        {
            StartupContent.Opacity = 1;
            StartupContentOffset.Y = 0;
            return;
        }

        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, StartupContent);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var rise = new DoubleAnimation
        {
            From = 8,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(rise, StartupContentOffset);
        Storyboard.SetTargetProperty(rise, "Y");
        storyboard.Children.Add(rise);
        storyboard.Begin();
    }

    // Creating the notification window costs a second XAML tree; run it after the workspace is
    // visible so it never stalls the splash's first frame.
    private void QueueNotificationPreheat()
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (_mainHandle != IntPtr.Zero) EnsureNotificationWindow(_mainHandle);
        });
    }

    private async Task MaybePromptProjectImportAsync()
    {
        var currentVersion = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        var previousVersion = _settings.LastOpenedVersion;
        if (string.IsNullOrWhiteSpace(previousVersion))
        {
            _settings.LastOpenedVersion = currentVersion;
            await SaveSettingsAsync();
            return;
        }
        if (_settings.HasShownImportPrompt || string.Equals(previousVersion, currentVersion, StringComparison.OrdinalIgnoreCase)) return;
        _settings.LastOpenedVersion = currentVersion;
        _settings.HasShownImportPrompt = true;
        await SaveSettingsAsync();
        if (await ConfirmAsync(null, "检测到 Runvoke 版本已更新。是否读取 VS Code、Code Insiders、VSCodium 和 Cursor 的项目记录并选择导入？导入不会自动运行命令。", "选择项目"))
            await ImportProjectsButtonAsync();
    }

    private async Task SaveSettingsAsync()
    {
        try { await _settingsStore.SaveAsync(_settings); }
        catch (Exception error) { await ShowErrorAsync("保存设置失败", error); }
    }

    private void ApplyTheme(bool applyTitleBar = true, bool applyCompanion = true)
    {
        var theme = _settings.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light;
        DropRoot.RequestedTheme = theme;
        _backdrop?.SetDark(theme == ElementTheme.Dark);
        try { _notificationWindow?.SetTheme(theme); }
        catch (Exception error) { DiagnosticLog.Error("Notification.SetTheme", error); }
        if (applyCompanion) _companionWindow?.SetTheme(theme);
        if (applyTitleBar)
        {
            SetTitleBarSurface(theme == ElementTheme.Dark);
            ApplyTitleBarTheme(theme == ElementTheme.Dark);
        }
        DiagnosticLog.Info("Theme.Applied", _settings.Theme);
    }

    private static Windows.UI.Color ThemeSidebarColor(bool dark) =>
        Microsoft.UI.ColorHelper.FromArgb(0xFF, dark ? (byte)0x1E : (byte)0xEF, dark ? (byte)0x23 : (byte)0xEB, dark ? (byte)0x20 : (byte)0xE4);

    private void SetTitleBarSurface(bool dark) =>
        AppTitleBar.Background = new SolidColorBrush(ThemeSidebarColor(dark));

    private DispatcherQueueTimer? _titleBarThemeTimer;
    private readonly Stopwatch _titleBarThemeClock = new();
    private bool _titleBarThemeTargetDark;
    private Windows.UI.Color _titleBarThemeFrom;
    private Windows.UI.Color _titleBarThemeTo;

    private void StartTitleBarThemeTransition(bool fromDark, bool toDark)
    {
        if (_titleBarThemeTimer is not null)
        {
            _titleBarThemeTimer.Stop();
            _titleBarThemeTimer.Tick -= TitleBarThemeTimer_Tick;
        }
        _titleBarThemeFrom = ThemeSidebarColor(fromDark);
        _titleBarThemeTo = ThemeSidebarColor(toDark);
        _titleBarThemeTargetDark = toDark;
        _titleBarThemeClock.Restart();
        _titleBarThemeTimer = DispatcherQueue.CreateTimer();
        _titleBarThemeTimer.Interval = TimeSpan.FromMilliseconds(16);
        _titleBarThemeTimer.IsRepeating = true;
        _titleBarThemeTimer.Tick += TitleBarThemeTimer_Tick;
        _titleBarThemeTimer.Start();
    }

    private void TitleBarThemeTimer_Tick(DispatcherQueueTimer timer, object args)
    {
        var progress = Math.Clamp(_titleBarThemeClock.Elapsed.TotalMilliseconds / 620, 0, 1);
        var eased = progress * progress * (3 - 2 * progress);
        var color = InterpolateColor(_titleBarThemeFrom, _titleBarThemeTo, eased);
        AppTitleBar.Background = new SolidColorBrush(color);
        ApplyTitleBarBackground(_mainAppWindow, color);
        _companionWindow?.SetTitleBarBackground(color);
        if (progress < 1) return;
        timer.Stop();
        timer.Tick -= TitleBarThemeTimer_Tick;
        _titleBarThemeTimer = null;
        _titleBarThemeClock.Stop();
        ApplyTitleBarTheme(_titleBarThemeTargetDark);
        SetTitleBarSurface(_titleBarThemeTargetDark);
        _companionWindow?.SetTheme(_titleBarThemeTargetDark ? ElementTheme.Dark : ElementTheme.Light);
    }

    internal static void ApplyTitleBarBackground(AppWindow? appWindow, Windows.UI.Color color)
    {
        if (appWindow is null || !AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = appWindow.TitleBar;
        titleBar.BackgroundColor = color;
        titleBar.InactiveBackgroundColor = color;
        titleBar.ButtonBackgroundColor = color;
        titleBar.ButtonInactiveBackgroundColor = color;
    }

    private static Windows.UI.Color InterpolateColor(Windows.UI.Color from, Windows.UI.Color to, double progress) =>
        Microsoft.UI.ColorHelper.FromArgb(0xFF,
            (byte)Math.Round(from.R + (to.R - from.R) * progress),
            (byte)Math.Round(from.G + (to.G - from.G) * progress),
            (byte)Math.Round(from.B + (to.B - from.B) * progress));

    private void ApplyTitleBarTheme(bool dark) => ApplyTitleBarTheme(_mainAppWindow, dark);

    internal static void ApplyTitleBarTheme(AppWindow? appWindow, bool dark)
    {
        if (appWindow is null || !AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = appWindow.TitleBar;
        static Windows.UI.Color C(byte r, byte g, byte b) => Microsoft.UI.ColorHelper.FromArgb(0xFF, r, g, b);
        var background = dark ? C(0x17, 0x1A, 0x18) : C(0xEF, 0xEB, 0xE4);
        var foreground = dark ? C(0xED, 0xF0, 0xEA) : C(0x30, 0x2D, 0x29);
        var inactiveForeground = dark ? C(0xAF, 0xB7, 0xAF) : C(0x76, 0x6F, 0x66);
        var hover = dark ? C(0x24, 0x27, 0x24) : C(0xE3, 0xDE, 0xD6);
        var pressed = dark ? C(0x2E, 0x33, 0x2E) : C(0xD6, 0xD0, 0xC7);
        titleBar.BackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveBackgroundColor = background;
        titleBar.InactiveForegroundColor = inactiveForeground;
        titleBar.ButtonBackgroundColor = background;
        titleBar.ButtonForegroundColor = foreground;
        titleBar.ButtonHoverBackgroundColor = hover;
        titleBar.ButtonHoverForegroundColor = foreground;
        titleBar.ButtonPressedBackgroundColor = pressed;
        titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveBackgroundColor = background;
        titleBar.ButtonInactiveForegroundColor = inactiveForeground;
    }

    private static void SelectComboTag(ComboBox comboBox, string tag)
    {
        comboBox.SelectedItem = comboBox.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase));
    }

    private void RefreshVisibleProjects()
    {
        foreach (var group in Groups)
            group.CountLabel = Projects.Count(project => project.GroupId == group.Id).ToString();
        var collapsedGroups = Groups.Where(group => group.Collapsed).Select(group => group.Id).ToHashSet();
        var keyword = _projectSearch.Trim();
        VisibleProjects.Clear();
        string? previousGroupId = null;
        foreach (var project in Projects)
        {
            var label = project.GroupId is { } groupId
                ? Groups.FirstOrDefault(group => group.Id == groupId)?.Name ?? "未分组"
                : "未分组";
            var activeStatus = Runs.Where(run => run.ProjectId == project.Id)
                .OrderByDescending(run => run.StartedAt ?? 0)
                .FirstOrDefault(run => run.State is "starting" or "running" or "stopping");
            project.StatusLabel = activeStatus?.StateText ?? string.Empty;
            if (keyword.Length > 0 && !string.Join(" ", project.Name, project.Directory, project.Command)
                    .Contains(keyword, StringComparison.OrdinalIgnoreCase)) continue;
            var visible = keyword.Length > 0;
            if (!visible)
                visible = project.GroupId is null
                    ? !_settings.UngroupedCollapsed
                    : !collapsedGroups.Contains(project.GroupId);
            if (!visible) continue;
            project.ShowGroupLabel = !string.Equals(previousGroupId, project.GroupId, StringComparison.Ordinal);
            project.GroupLabel = project.ShowGroupLabel ? label : string.Empty;
            previousGroupId = project.GroupId;
            VisibleProjects.Add(project);
        }
        RebuildSidebarRows();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleAllGroupsLabel)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasExpandedSection)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AllGroupsCollapsed)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanToggleAllGroups)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(VisibleProjects)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectListEmptyVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectListEmptyText)));
    }

    private void RefreshVisibleRuns()
    {
        var visible = Runs.Where(run => SelectedProject is null || run.ProjectId == SelectedProject.Id).ToArray();
        if (VisibleRuns.SequenceEqual(visible)) return;
        var keepRunId = _selectedRun?.RunId;
        _refreshingRuns = true;
        try
        {
            if (VisibleRuns.Count == visible.Length && VisibleRuns.Select(run => run.RunId).SequenceEqual(visible.Select(run => run.RunId)))
            {
                for (int index = 0; index < visible.Length; index++)
                    if (!ReferenceEquals(VisibleRuns[index], visible[index])) VisibleRuns[index] = visible[index];
            }
            else
            {
                VisibleRuns.Clear();
                foreach (var run in visible) VisibleRuns.Add(run);
            }
        }
        finally { _refreshingRuns = false; }
        if (keepRunId is not null && visible.FirstOrDefault(run => run.RunId == keepRunId) is { } kept)
        {
            if (ReferenceEquals(kept, _selectedRun)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedRun)));
            else SelectedRun = kept;
        }
        NotifyProperties(nameof(ClearRunsVisibility), nameof(VisibleRunCountText), nameof(RunListEmptyVisibility));
    }

    private string SidebarRunState(string projectId)
    {
        string state = string.Empty;
        foreach (var run in Runs)
        {
            if (run.ProjectId != projectId) continue;
            if (run.State == "running") return run.State;
            if (state.Length == 0 && run.State is ("starting" or "stopping")) state = run.State;
        }
        return state;
    }

    private void RefreshSelectedTasks()
    {
        var selectedTasks = SelectedProject?.Tasks.Take(3).ToArray() ?? [];
        if (SelectedTasks.SequenceEqual(selectedTasks)) return;
        SelectedTasks.Clear();
        foreach (var task in selectedTasks) SelectedTasks.Add(task);
        if (SelectedProject is { } project)
            foreach (var task in SelectedTasks) RefreshTaskRuntimeLabel(task, project.Id);
        BuildTaskCards();
    }

    private void RefreshTaskRuntimeLabel(ProjectTask task, string projectId)
    {
        var run = Runs.FirstOrDefault(item => item.ProjectId == projectId && item.TaskId == task.Id &&
            item.State is ("starting" or "running" or "stopping"));
        task.RuntimeStateText = run?.StateText is { Length: > 0 } state ? $"{state} · 点击停止" : "待运行 · 点击启动";
        task.ActiveStateText = run?.StateText ?? string.Empty;
    }

    private void ProjectSearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        _projectSearch = ProjectSearchBox.Text;
        RefreshVisibleProjects();
    }

    private void ProjectSearchBox_GotFocus(object sender, RoutedEventArgs args) => AnimateSearchGlow(true);

    private void ProjectSearchBox_LostFocus(object sender, RoutedEventArgs args) => AnimateSearchGlow(false);

    private void AnimateSearchGlow(bool focused)
    {
        if (_settings.ReduceMotion)
        {
            SearchFocusGlow.Opacity = focused ? 1 : 0;
            SearchFocusGlowScale.ScaleX = focused ? 1 : 0;
            return;
        }
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = focused ? 0 : 1,
            To = focused ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(focused ? 120 : 150),
        };
        Storyboard.SetTarget(fade, SearchFocusGlow);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        if (focused)
        {
            var expand = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(expand, SearchFocusGlowScale);
            Storyboard.SetTargetProperty(expand, "ScaleX");
            storyboard.Children.Add(expand);
        }
        else
        {
            // Reset the bar width only after the fade so the next focus grows from the middle again.
            storyboard.Completed += (_, _) => SearchFocusGlowScale.ScaleX = 0;
        }
        storyboard.Begin();
    }

    private void OverflowText_Loaded(object sender, RoutedEventArgs args) => UpdateOverflowTooltip(sender as FrameworkElement);

    private void OverflowText_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateOverflowTooltip(sender as FrameworkElement);

    private static void UpdateOverflowTooltip(FrameworkElement? element)
    {
        if (element is null) return;
        var text = element switch
        {
            TextBlock block => block.Text,
            Button button => button.Content?.ToString() ?? string.Empty,
            _ => string.Empty,
        };
        var overflow = !string.IsNullOrWhiteSpace(text) && element.ActualWidth > 0 && element.DesiredSize.Width > element.ActualWidth + 0.5;
        ToolTipService.SetToolTip(element, overflow ? text : null);
    }

    private async Task ToggleUngroupedAsync(SidebarRow header)
    {
        _sidebarToggling = true;
        ClearRowHovers();
        var previous = _settings.UngroupedCollapsed;
        var collapse = !previous;
        bool IsUngrouped(ProjectConfig project) =>
            project.GroupId is null || !Groups.Any(group => group.Id == project.GroupId);
        RotateChevron(header, collapse);
        if (collapse)
            await CollapseRowsAsync(row => row.Project is { } project && IsUngrouped(project));
        else
            QueueExpand(Projects.Where(IsUngrouped).Select(project => project.Id));
        _settings.UngroupedCollapsed = collapse;
        if (collapse) PadSidebarBeforeCollapse();
        RefreshVisibleProjects();
        ReleaseCollapsedRows();
        ClearExpandFlagsSoon();
        _sidebarToggling = false;
        try { await _settingsStore.SaveAsync(_settings); }
        catch (Exception error)
        {
            _settings.UngroupedCollapsed = previous;
            RefreshVisibleProjects();
            await ShowErrorAsync("保存未分组状态失败", error);
        }
    }

    private void OpenSettingsButton_Click(object sender, RoutedEventArgs args)
    {
        WorkspaceView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        SettingsSectionList.SelectedIndex = 0;
        SetSettingsSection("general");
    }

    private void OpenGitHubButton_Click(object sender, RoutedEventArgs args)
    {
        try { _logLinks.Open(new Uri("https://github.com/GezelligheidLin/Runvoke")); }
        catch { }
    }

    private void OpenUpdateButton_Click(object sender, RoutedEventArgs args)
    {
        WorkspaceView.Visibility = Visibility.Collapsed;
        SettingsView.Visibility = Visibility.Visible;
        SettingsSectionList.SelectedIndex = 2;
        SetSettingsSection("updates");
    }

    private static async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        var animated = false;
        void AnimateEntrance()
        {
            if (animated) return;
            var layout = FindTemplateElement(dialog, "LayoutRoot");
            var border = FindTemplateElement(dialog, "BackgroundElement");
            if (layout is null || border?.RenderTransform is not CompositeTransform transform) return;
            animated = true;
            // ContentDialog applies its visual states before the popup renders, so the template's
            // entrance transition never runs; play the fade + 10px rise the main client uses here.
            var storyboard = new Storyboard();
            var fade = new DoubleAnimation { From = 0, To = 1, Duration = new Duration(TimeSpan.FromMilliseconds(180)) };
            Storyboard.SetTarget(fade, layout);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var rise = new DoubleAnimation
            {
                From = 10,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(rise, transform);
            Storyboard.SetTargetProperty(rise, "TranslateY");
            storyboard.Children.Add(fade);
            storyboard.Children.Add(rise);
            storyboard.Begin();
        }
        dialog.Loaded += (_, _) => AnimateEntrance();
        dialog.Loaded += (_, _) => HandCursor.Attach(dialog);
        dialog.Opened += (_, _) => AnimateEntrance();
        return await dialog.ShowAsync();
    }

    private static FrameworkElement? FindTemplateElement(DependencyObject root, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element && element.Name == name) return element;
            if (FindTemplateElement(child, name) is { } found) return found;
        }
        return null;
    }

    private void SettingsScrollViewer_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateSettingsContentWidth();

    private void UpdateSettingsContentWidth()
    {
        // ViewportWidth already excludes the ScrollViewer padding; subtracting it again would
        // bias the column to the left.
        var inner = SettingsScrollViewer.ViewportWidth;
        if (!(inner > 0)) return;
        // Fill the viewport up to a readable column, then center it like margin: 0 auto.
        var width = Math.Min(1040, inner);
        SettingsContent.Width = width;
        SettingsContent.Margin = new Thickness(Math.Max(0, (inner - width) / 2), 0, 0, 0);
    }

    private void BackToWorkspaceButton_Click(object sender, RoutedEventArgs args)
    {
        SettingsView.Visibility = Visibility.Collapsed;
        WorkspaceView.Visibility = Visibility.Visible;
        SettingsSectionList.SelectedIndex = -1;
    }

    private void SettingsSectionList_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if ((SettingsSectionList.SelectedItem as ListViewItem)?.Tag is string tag) SetSettingsSection(tag);
    }

    private void SetSettingsSection(string tag)
    {
        GeneralSettingsPanel.Visibility = tag == "general" ? Visibility.Visible : Visibility.Collapsed;
        BehaviorSettingsPanel.Visibility = tag == "behavior" ? Visibility.Visible : Visibility.Collapsed;
        UpdatesSettingsPanel.Visibility = tag == "updates" ? Visibility.Visible : Visibility.Collapsed;
        ProjectSettingsPanel.Visibility = tag == "project-config" ? Visibility.Visible : Visibility.Collapsed;
        IntegrationSettingsPanel.Visibility = tag == "integration" ? Visibility.Visible : Visibility.Collapsed;
        AiPanel.Visibility = tag == "ai" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "ai")
        {
            try
            {
                AiPanel.Initialize(AiServices);
                AiPanel.OpenChatRequested = () => OpenCompanionWindow_Click(this, new RoutedEventArgs());
            }
            catch { ShowToast("AI 配置读取失败，请检查配置文件权限及格式。", true); }
        }
        TestSettingsPanel.Visibility = tag == "test" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "integration") EnsureMcpToolToggles();
        SettingsScrollViewer.ChangeView(null, 0, null, true);
    }

    private void SetThemeRadios(string theme)
    {
        ThemeLightRadio.IsChecked = theme != "dark";
        ThemeDarkRadio.IsChecked = theme == "dark";
        UpdateThemeSegmentPill(animate: false);
    }

    private void UpdateThemeSegmentPill(bool animate)
    {
        var target = ThemeDarkRadio.IsChecked == true ? 58d : 0d;
        StopSidebar(ThemeSegmentPillShift);
        if (!animate || !SidebarMotion)
        {
            ThemeSegmentPillShift.X = target;
            return;
        }
        var from = ThemeSegmentPillShift.X;
        ThemeSegmentPillShift.X = target;
        var storyboard = new Storyboard();
        storyboard.Children.Add(Tween(ThemeSegmentPillShift, "X", from, target, 260, (0.34, 1.56, 0.64, 1)));
        PlaySidebar(ThemeSegmentPillShift, storyboard);
    }

    private void SetLogLinkRadios(string action)
    {
        LogLinkOpenRadio.IsChecked = action != "copy";
        LogLinkCopyRadio.IsChecked = action == "copy";
        UpdateLogLinkSegmentPill(animate: false);
    }

    private void UpdateLogLinkSegmentPill(bool animate)
    {
        var target = LogLinkCopyRadio.IsChecked == true ? 76d : 0d;
        StopSidebar(LogLinkSegmentPillShift);
        if (!animate || !SidebarMotion)
        {
            LogLinkSegmentPillShift.X = target;
            return;
        }
        var from = LogLinkSegmentPillShift.X;
        LogLinkSegmentPillShift.X = target;
        var storyboard = new Storyboard();
        storyboard.Children.Add(Tween(LogLinkSegmentPillShift, "X", from, target, 260, (0.34, 1.56, 0.64, 1)));
        PlaySidebar(LogLinkSegmentPillShift, storyboard);
    }

    private void SetNotificationPositionRadios(string position)
    {
        NotifTopLeftRadio.IsChecked = position == "top-left";
        NotifTopCenterRadio.IsChecked = position == "top-center";
        NotifTopRightRadio.IsChecked = position == "top-right";
        NotifBottomLeftRadio.IsChecked = position == "bottom-left";
        NotifBottomCenterRadio.IsChecked = position == "bottom-center";
        NotifBottomRightRadio.IsChecked = position == "bottom-right";
        UpdateNotificationPositionPill(animate: false);
    }

    private void UpdateNotificationPositionPill(bool animate)
    {
        if (NotifPositionPillHost.ActualWidth < 1) return;
        RadioButton? selected = null;
        foreach (var radio in new[] { NotifTopLeftRadio, NotifTopCenterRadio, NotifTopRightRadio, NotifBottomLeftRadio, NotifBottomCenterRadio, NotifBottomRightRadio })
        {
            if (radio.IsChecked == true) { selected = radio; break; }
        }
        if (selected is null) return;
        var target = selected.TransformToVisual(NotifPositionPillHost).TransformPoint(new Windows.Foundation.Point(0, 0));
        StopSidebar(NotifPositionPillShift);
        if (!animate || !SidebarMotion)
        {
            NotifPositionPillShift.X = target.X;
            NotifPositionPillShift.Y = target.Y;
            return;
        }
        var fromX = NotifPositionPillShift.X;
        var fromY = NotifPositionPillShift.Y;
        NotifPositionPillShift.X = target.X;
        NotifPositionPillShift.Y = target.Y;
        var storyboard = new Storyboard();
        storyboard.Children.Add(Tween(NotifPositionPillShift, "X", fromX, target.X, 260, (0.34, 1.56, 0.64, 1)));
        storyboard.Children.Add(Tween(NotifPositionPillShift, "Y", fromY, target.Y, 260, (0.34, 1.56, 0.64, 1)));
        PlaySidebar(NotifPositionPillShift, storyboard);
    }

    private async void ThemeRadio_Checked(object sender, RoutedEventArgs args)
    {
        if (_loadingSettings || sender is not RadioButton { Tag: string theme }) return;
        _settings.Theme = theme;
        UpdateThemeSegmentPill(animate: true);
        await RevealThemeAsync(sender as FrameworkElement);
        await SaveSettingsAsync();
    }

    private CancellationTokenSource? _revealCts;
    private Image? _revealSnapshot;

    /// <summary>
    /// Switches theme with a circular reveal: the new theme spreads out from the control that was
    /// clicked, over a still image of the old one. Clicking again mid-reveal supersedes the running
    /// wave instead of skipping the animation.
    /// </summary>
    private async Task RevealThemeAsync(FrameworkElement? origin)
    {
        var target = _settings.Theme == "dark" ? ElementTheme.Dark : ElementTheme.Light;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(RootGrid);
        _revealCts?.Cancel();
        _revealCts = null;
        if (_revealSnapshot is not null)
        {
            WindowFrame.Children.Remove(_revealSnapshot);
            _revealSnapshot = null;
        }
        visual.Clip = null;
        if (origin is null || _settings.ReduceMotion ||
            DropRoot.ActualTheme == target || RootGrid.ActualWidth < 1 || RootGrid.ActualHeight < 1)
        {
            ApplyTheme();
            return;
        }

        var cts = new CancellationTokenSource();
        _revealCts = cts;
        Image? snapshot = null;
        try
        {
            // Render at DIP resolution: the snapshot only lives for the reveal, and rendering at the
            // full raster scale stalled the UI thread for a beat before the animation could start.
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(WindowFrame, Math.Max(1, (int)WindowFrame.ActualWidth), Math.Max(1, (int)WindowFrame.ActualHeight));
            if (cts.IsCancellationRequested) return;
            // The old look sits underneath the live UI, which is opaque until it gets clipped below.
            snapshot = new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false };
            Grid.SetRowSpan(snapshot, 2);
            _revealSnapshot = snapshot;
            WindowFrame.Children.Insert(0, snapshot);
            var shown = new TaskCompletionSource();
            void OnOpened(object s, RoutedEventArgs e) => shown.TrySetResult();
            snapshot.ImageOpened += OnOpened;
            snapshot.Loaded += OnOpened;
            await Task.WhenAny(shown.Task, Task.Delay(40));
            if (cts.IsCancellationRequested) return;

            var companion = _companionWindow;
            if (companion is not null)
                await companion.PrepareThemeTransitionAsync(target);
            if (cts.IsCancellationRequested) return;

            var center = origin.TransformToVisual(RootGrid)
                .TransformPoint(new Windows.Foundation.Point(origin.ActualWidth / 2, origin.ActualHeight / 2));
            var frameCenter = origin.TransformToVisual(WindowFrame)
                .TransformPoint(new Windows.Foundation.Point(origin.ActualWidth / 2, origin.ActualHeight / 2));
            var radius = (float)Math.Sqrt(
                Math.Pow(Math.Max(frameCenter.X, WindowFrame.ActualWidth - frameCenter.X), 2) +
                Math.Pow(Math.Max(frameCenter.Y, WindowFrame.ActualHeight - frameCenter.Y), 2)) + 2;

            var compositor = visual.Compositor;
            var circle = compositor.CreateEllipseGeometry();
            circle.Center = new System.Numerics.Vector2((float)center.X, (float)center.Y);
            circle.Radius = System.Numerics.Vector2.Zero;
            visual.Clip = compositor.CreateGeometricClip(circle);
            var titleBarVisual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(AppTitleBar);
            var titleBarCenter = origin.TransformToVisual(AppTitleBar)
                .TransformPoint(new Windows.Foundation.Point(origin.ActualWidth / 2, origin.ActualHeight / 2));
            var titleBarCircle = compositor.CreateEllipseGeometry();
            titleBarCircle.Center = new System.Numerics.Vector2((float)titleBarCenter.X, (float)titleBarCenter.Y);
            titleBarCircle.Radius = System.Numerics.Vector2.Zero;
            titleBarVisual.Clip = compositor.CreateGeometricClip(titleBarCircle);
            var oldDark = DropRoot.ActualTheme == ElementTheme.Dark;
            StartTitleBarThemeTransition(oldDark, target == ElementTheme.Dark);
            companion?.StartThemeTransition(target);
            ApplyTheme(applyTitleBar: false, applyCompanion: false);

            var grow = compositor.CreateVector2KeyFrameAnimation();
            grow.InsertKeyFrame(1, new System.Numerics.Vector2(radius),
                compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.45f, 0f), new System.Numerics.Vector2(0.2f, 1f)));
            grow.Duration = TimeSpan.FromMilliseconds(620);
            var finished = new TaskCompletionSource();
            var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            circle.StartAnimation("Radius", grow);
            var titleBarGrow = compositor.CreateVector2KeyFrameAnimation();
            titleBarGrow.InsertKeyFrame(1, new System.Numerics.Vector2(radius),
                compositor.CreateCubicBezierEasingFunction(new System.Numerics.Vector2(0.45f, 0f), new System.Numerics.Vector2(0.2f, 1f)));
            titleBarGrow.Duration = TimeSpan.FromMilliseconds(620);
            titleBarCircle.StartAnimation("Radius", titleBarGrow);
            batch.Completed += (_, _) => finished.TrySetResult();
            batch.End();
            await Task.WhenAny(finished.Task, Task.Delay(1200));
            if (ReferenceEquals(_revealCts, cts))
            {
                ApplyTitleBarTheme(target == ElementTheme.Dark);
                SetTitleBarSurface(target == ElementTheme.Dark);
                companion?.CompleteThemeTransition(target);
            }
        }
        catch (Exception error)
        {
            DiagnosticLog.Error("Theme.Reveal", error);
            if (ReferenceEquals(_revealCts, cts)) ApplyTheme();
        }
        finally
        {
            if (snapshot is not null)
            {
                if (ReferenceEquals(_revealSnapshot, snapshot)) _revealSnapshot = null;
                WindowFrame.Children.Remove(snapshot);
            }
            if (ReferenceEquals(_revealCts, cts))
            {
                visual.Clip = null;
                Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(AppTitleBar).Clip = null;
                _revealCts = null;
            }
            cts.Dispose();
        }
    }

    private async void LogLinkRadio_Checked(object sender, RoutedEventArgs args)
    {
        if (_loadingSettings || sender is not RadioButton { Tag: string action }) return;
        _settings.LogLinkAction = action;
        UpdateLogLinkSegmentPill(animate: true);
        await SaveSettingsAsync();
    }

    private async void NotificationPositionRadio_Checked(object sender, RoutedEventArgs args)
    {
        if (_loadingSettings || sender is not RadioButton { Tag: string position }) return;
        _settings.NotificationPosition = position;
        _notifications.Configure(_settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking);
        UpdateNotificationPositionPill(animate: true);
        await SaveSettingsAsync();
    }

    private void WorkspaceSplitter_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        _resizingWorkspaceSidebar = true;
        _resizeStartWidth = WorkspaceSidebarColumn.Width.Value;
        _resizeStartX = args.GetCurrentPoint(RootGrid).Position.X;
        (sender as UIElement)?.CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void WorkspaceSplitter_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_resizingWorkspaceSidebar) return;
        var currentX = args.GetCurrentPoint(RootGrid).Position.X;
        WorkspaceSidebarColumn.Width = new GridLength(Math.Clamp(_resizeStartWidth + currentX - _resizeStartX, 220, 420));
        args.Handled = true;
    }

    private async void WorkspaceSplitter_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_resizingWorkspaceSidebar) return;
        _resizingWorkspaceSidebar = false;
        (sender as UIElement)?.ReleasePointerCapture(args.Pointer);
        _settings.WorkspaceSidebarWidth = WorkspaceSidebarColumn.Width.Value;
        await SaveSettingsAsync();
        args.Handled = true;
    }

    private void WorkspaceSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        _resizingWorkspaceSidebar = false;
    }

    private async void WorkspaceSplitter_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        var width = WorkspaceSidebarColumn.Width.Value;
        var next = args.Key switch
        {
            Windows.System.VirtualKey.Left => width - 16,
            Windows.System.VirtualKey.Right => width + 16,
            Windows.System.VirtualKey.Home => 220,
            Windows.System.VirtualKey.End => 420,
            _ => width,
        };
        if (Math.Abs(next - width) < 0.1) return;
        WorkspaceSidebarColumn.Width = new GridLength(Math.Clamp(next, 220, 420));
        _settings.WorkspaceSidebarWidth = WorkspaceSidebarColumn.Width.Value;
        await SaveSettingsAsync();
        args.Handled = true;
    }

    private void SettingsSplitter_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        _resizingSettingsSidebar = true;
        _settingsResizeStartWidth = SettingsSidebarColumn.Width.Value;
        _settingsResizeStartX = args.GetCurrentPoint(SettingsView).Position.X;
        (sender as UIElement)?.CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void SettingsSplitter_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_resizingSettingsSidebar) return;
        var currentX = args.GetCurrentPoint(SettingsView).Position.X;
        SettingsSidebarColumn.Width = new GridLength(Math.Clamp(_settingsResizeStartWidth + currentX - _settingsResizeStartX, 200, 360));
        args.Handled = true;
    }

    private async void SettingsSplitter_PointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_resizingSettingsSidebar) return;
        _resizingSettingsSidebar = false;
        (sender as UIElement)?.ReleasePointerCapture(args.Pointer);
        _settings.SettingsSidebarWidth = SettingsSidebarColumn.Width.Value;
        await SaveSettingsAsync();
        args.Handled = true;
    }

    private void SettingsSplitter_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        _resizingSettingsSidebar = false;
    }

    private async void SettingsSplitter_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        var width = SettingsSidebarColumn.Width.Value;
        var next = args.Key switch
        {
            Windows.System.VirtualKey.Left => width - 16,
            Windows.System.VirtualKey.Right => width + 16,
            Windows.System.VirtualKey.Home => 200,
            Windows.System.VirtualKey.End => 360,
            _ => width,
        };
        if (Math.Abs(next - width) < 0.1) return;
        SettingsSidebarColumn.Width = new GridLength(Math.Clamp(next, 200, 360));
        _settings.SettingsSidebarWidth = SettingsSidebarColumn.Width.Value;
        await SaveSettingsAsync();
        args.Handled = true;
    }

    private readonly Dictionary<object, Microsoft.UI.Dispatching.DispatcherQueueTimer> _switchDebounceTimers = [];
    private readonly Dictionary<object, Func<Task>> _switchDebounceActions = [];

    /// <summary>Trailing debounce for setting switches: rapid toggles only apply the final state.</summary>
    private void RunSwitchDebounced(object key, Func<Task> action, int delayMs = 250)
    {
        _switchDebounceActions[key] = action;
        if (!_switchDebounceTimers.TryGetValue(key, out var timer))
        {
            timer = DispatcherQueue.CreateTimer();
            timer.IsRepeating = false;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (_switchDebounceActions.Remove(key, out var pending)) _ = pending();
            };
            _switchDebounceTimers[key] = timer;
        }
        timer.Interval = TimeSpan.FromMilliseconds(delayMs);
        timer.Stop();
        timer.Start();
    }

    private void GithubLinkCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(GithubLinkCheckBox, ApplyGithubLinkSettingAsync);

    private async Task ApplyGithubLinkSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.GithubLinkVisible = GithubLinkCheckBox.IsChecked == true;
        WorkspaceGithubButton.Visibility = _settings.GithubLinkVisible ? Visibility.Visible : Visibility.Collapsed;
        await SaveSettingsAsync();
    }

    private void AutostartCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(AutostartCheckBox, ApplyAutostartSettingAsync);

    private async Task ApplyAutostartSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.AutostartEnabled = AutostartCheckBox.IsChecked == true;
        try
        {
            _autostart.SetEnabled(_settings.AutostartEnabled);
            await SaveSettingsAsync();
        }
        catch (Exception error)
        {
            AutostartCheckBox.IsChecked = !_settings.AutostartEnabled;
            _settings.AutostartEnabled = !_settings.AutostartEnabled;
            await ShowErrorAsync("设置开机启动失败", error);
        }
    }

    private void PreviewUpdatesCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(PreviewUpdatesCheckBox, ApplyPreviewUpdatesSettingAsync);

    private async Task ApplyPreviewUpdatesSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.PreviewUpdatesEnabled = PreviewUpdatesCheckBox.IsChecked == true;
        _mcp.PreviewUpdatesEnabled = _settings.PreviewUpdatesEnabled;
        await SaveSettingsAsync();
        _ = CheckForUpdateAsync(false);
    }

    private void TrayEnabledCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(TrayEnabledCheckBox, ApplyTraySettingAsync);

    private async Task ApplyTraySettingAsync()
    {
        if (_loadingSettings) return;
        _settings.MinimizeToTray = TrayEnabledCheckBox.IsChecked == true;
        _tray?.SetVisible(_settings.MinimizeToTray);
        await SaveSettingsAsync();
    }

    private void NotificationStackingCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(NotificationStackingCheckBox, ApplyNotificationStackingSettingAsync);

    private async Task ApplyNotificationStackingSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.NotificationStacking = NotificationStackingCheckBox.IsChecked == true;
        _notifications.Configure(_settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking);
        await SaveSettingsAsync();
    }

    private void ReduceMotionCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(ReduceMotionCheckBox, ApplyReduceMotionSettingAsync);

    private async Task ApplyReduceMotionSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.ReduceMotion = ReduceMotionCheckBox.IsChecked == true;
        ApplySidebarTransitions();
        _notifications.Configure(_settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking);
        await SaveSettingsAsync();
    }

    private void TestNotificationPositionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (TestNotificationPositionComboBox.SelectedItem is not ComboBoxItem item || item.Tag is not string position) return;
        SetNotificationPositionRadios(position);
        _settings.NotificationPosition = position;
        _notifications.Configure(_settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking);
        if (!_loadingSettings) _ = SaveSettingsAsync();
    }

    private async void ImportProjectsButton_Click(object sender, RoutedEventArgs args)
        => await ImportProjectsButtonAsync();

    private async Task ImportProjectsButtonAsync()
    {
        try
        {
            var candidates = await _core.ReadWorkspaceImportCandidatesAsync();
            if (ImportSourceComboBox.SelectedItem is ComboBoxItem sourceItem && sourceItem.Tag is string sourceTag && sourceTag != "all")
            {
                candidates = candidates.Where(candidate => sourceTag == "cursor"
                    ? candidate.Source.Contains("Cursor", StringComparison.OrdinalIgnoreCase)
                    : !candidate.Source.Contains("Cursor", StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            if (candidates.Count == 0)
            {
                await ShowErrorAsync("没有可导入的项目", new InvalidOperationException("未找到 VS Code 或 Cursor 的有效最近工作区目录。"));
                return;
            }
            var rows = new List<(ImportedProjectCandidate Candidate, CheckBox Select, CheckBox DirectoryName)>();
            var panel = new StackPanel { Spacing = 6 };
            var useDirectoryNames = new CheckBox { Content = "全部使用目录名" };
            panel.Children.Add(useDirectoryNames);
            foreach (var candidate in candidates)
            {
                var select = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Top };
                var directoryName = new CheckBox { Content = "使用目录名" };
                var details = new StackPanel { Spacing = 2 };
                details.Children.Add(new TextBlock { Text = $"{candidate.Name} · {candidate.Source}", TextTrimming = TextTrimming.CharacterEllipsis });
                details.Children.Add(new TextBlock { Text = candidate.Directory, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis });
                details.Children.Add(new TextBlock { Text = $"命令：{candidate.SuggestedCommand ?? "pnpm dev"}", Opacity = 0.7 });
                details.Children.Add(directoryName);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(select);
                row.Children.Add(details);
                rows.Add((candidate, select, directoryName));
                panel.Children.Add(row);
            }
            useDirectoryNames.Click += (_, _) =>
            {
                foreach (var row in rows) row.DirectoryName.IsChecked = useDirectoryNames.IsChecked == true;
            };
            var dialog = new ContentDialog
            {
                Title = "导入其他软件的项目",
                Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
                PrimaryButtonText = "导入已选项目",
                CloseButtonText = "取消",
                XamlRoot = RootGrid.XamlRoot,
                RequestedTheme = DropRoot.ActualTheme,
            };
            dialog.Tag = "项目导入";
            if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
            var workspace = await _core.LoadWorkspaceAsync();
            var existing = workspace.Projects.Select(project => NormalizeDirectory(project.Directory)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (candidate, select, directoryName) in rows)
            {
                if (select.IsChecked != true || !existing.Add(NormalizeDirectory(candidate.Directory))) continue;
                var command = string.IsNullOrWhiteSpace(candidate.SuggestedCommand) ? "pnpm dev" : candidate.SuggestedCommand.Trim();
                await _core.SaveProjectAsync(new ProjectConfig
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = directoryName.IsChecked == true ? GetDirectoryName(candidate.Directory) : candidate.Name,
                    Directory = candidate.Directory,
                    Command = command,
                    Tasks = [new ProjectTask { Id = Guid.NewGuid().ToString("N"), Name = "开发服务器", Command = command, Mode = "service" }],
                });
            }
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("导入项目失败", error); }
    }

    private async Task ConfirmAndImportAgentProjectsAsync(IReadOnlyList<ImportedProjectCandidate> candidates)
    {
        var rows = new List<(ImportedProjectCandidate Candidate, CheckBox Select, CheckBox DirectoryName)>();
        var panel = new StackPanel { Spacing = 6 };
        var useDirectoryNames = new CheckBox { Content = "全部使用目录名" };
        panel.Children.Add(useDirectoryNames);
        foreach (var candidate in candidates)
        {
            var command = candidate.SuggestedCommand ?? "pnpm dev";
            var select = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Top };
            var directoryName = new CheckBox { Content = "使用目录名" };
            var details = new StackPanel { Spacing = 2 };
            details.Children.Add(new TextBlock { Text = candidate.Name, TextTrimming = TextTrimming.CharacterEllipsis });
            details.Children.Add(new TextBlock { Text = candidate.Directory, Opacity = 0.7, TextTrimming = TextTrimming.CharacterEllipsis });
            details.Children.Add(new TextBlock { Text = $"命令：{command}", Opacity = 0.7 });
            details.Children.Add(directoryName);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(select);
            row.Children.Add(details);
            rows.Add((candidate, select, directoryName));
            panel.Children.Add(row);
        }
        useDirectoryNames.Click += (_, _) =>
        {
            foreach (var row in rows) row.DirectoryName.IsChecked = useDirectoryNames.IsChecked == true;
        };
        var dialog = new ContentDialog
        {
            Title = "MCP Agent 项目纳入清单",
            Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = "纳入已选项目",
            CloseButtonText = "取消",
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = DropRoot.ActualTheme,
        };
        dialog.Tag = "AGENT 请求";
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        var workspace = await _core.LoadWorkspaceAsync();
        var existing = workspace.Projects.Select(project => NormalizeDirectory(project.Directory)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (candidate, select, directoryName) in rows)
        {
            if (select.IsChecked != true || !existing.Add(NormalizeDirectory(candidate.Directory))) continue;
            var command = candidate.SuggestedCommand?.Trim();
            if (string.IsNullOrWhiteSpace(command))
            {
                try { command = (await _core.DetectProjectAsync(candidate.Directory)).Command; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            command = string.IsNullOrWhiteSpace(command) ? "pnpm dev" : command;
            await _core.SaveProjectAsync(new ProjectConfig
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = directoryName.IsChecked == true ? GetDirectoryName(candidate.Directory) : candidate.Name.Trim(),
                Directory = candidate.Directory,
                Command = command,
                Tasks = [new ProjectTask { Id = Guid.NewGuid().ToString("N"), Name = "开发服务器", Command = command, Mode = "service" }],
            });
        }
        await LoadWorkspaceAsync();
    }

    private async void OpenConfigDirectoryButton_Click(object sender, RoutedEventArgs args)
    {
        try { _core.OpenConfigDirectory(); ShowToast("已在文件管理器中打开项目配置目录"); }
        catch (Exception error) { await ShowErrorAsync("打开配置目录失败", error); }
    }

    private async void OpenDiagnosticDirectoryButton_Click(object sender, RoutedEventArgs args)
    {
        try { DiagnosticLog.OpenDirectory(); }
        catch (Exception error) { await ShowErrorAsync("打开诊断日志失败", error); }
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs args)
    {
        await CheckForUpdateAsync(true);
    }

    private void TestNotificationButton_Click(object sender, RoutedEventArgs args)
    {
        _notifications.ShowAt(
            new DesktopNotification("测试通知已送达", "这是一条由独立桌面窗口显示的自定义通知。", "系统通知测试"),
            _settings.ReduceMotion,
            _settings.NotificationPosition);
    }

    private async Task CheckForUpdateAsync(bool showResult)
    {
        if (_installingUpdate) return;
        if (showResult) UpdateStatusText.Text = "正在检查更新…";
        try
        {
            _pendingUpdate = await _updates.CheckAsync(_settings.PreviewUpdatesEnabled);
            UpdateStatusText.Text = _pendingUpdate is null ? "当前已是最新版本" : $"发现版本 {_pendingUpdate.Version}，可安装";
            if (showResult && _pendingUpdate is null) ShowToast("当前已是最新版本");
            InstallUpdateButton.IsEnabled = _pendingUpdate is not null;
            WorkspaceUpdateButton.Visibility = _pendingUpdate is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateNotesText.Text = _pendingUpdate is null || string.IsNullOrWhiteSpace(_pendingUpdate.Notes)
                ? string.Empty
                : $"更新说明：{_pendingUpdate.Notes}";
            UpdateNotesText.Visibility = _pendingUpdate is null || string.IsNullOrWhiteSpace(_pendingUpdate.Notes)
                ? Visibility.Collapsed
                : Visibility.Visible;
            UpdateFlyoutVersion.Text = _pendingUpdate is null ? string.Empty : $"v{_pendingUpdate.Version}";
            UpdateFlyoutPreview.Visibility = _pendingUpdate is { Preview: true } ? Visibility.Visible : Visibility.Collapsed;
            UpdateFlyoutNotes.Text = _pendingUpdate is null ? string.Empty : _pendingUpdate.Notes ?? "已准备好下载并安装最新版本。";
        }
        catch (Exception error)
        {
            if (showResult) { UpdateStatusText.Text = "检查更新失败"; await ShowErrorAsync("检查更新失败", error); }
            else DiagnosticLog.Error("Update.AutoCheck", error);
        }
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs args)
    {
        if (_pendingUpdate is not null) await ConfirmAndInstallUpdateAsync(_pendingUpdate, sender as FrameworkElement);
    }

    private async void FlyoutRecheckButton_Click(object sender, RoutedEventArgs args) => await CheckForUpdateAsync(true);

    private async void FlyoutInstallButton_Click(object sender, RoutedEventArgs args)
    {
        WorkspaceUpdateButton.Flyout?.Hide();
        if (_pendingUpdate is not null) await ConfirmAndInstallUpdateAsync(_pendingUpdate, WorkspaceUpdateButton);
    }

    private async Task ConfirmAndInstallUpdateAsync(UpdateInfo update, FrameworkElement? anchor = null)
    {
        if (_installingUpdate) return;
        _installingUpdate = true;
        var restoreMcp = false;
        var installing = false;
        try
        {
            var previewNotice = update.Preview ? "这是预览版本，可能不稳定。\n\n" : string.Empty;
            var confirmMessage = $"{previewNotice}{(string.IsNullOrWhiteSpace(update.Notes) ? string.Empty : update.Notes + "\n\n")}安装前会停止所有活动项目任务，停止失败时不会继续。是否下载并安装？";
            if (!await ConfirmAsync(anchor, $"安装 Runvoke {update.Version}。{confirmMessage}", "停止任务并安装", true)) return;
            RootGrid.IsHitTestVisible = false;
            restoreMcp = _settings.McpEnabled;
            await _mcp.StopAsync();
            await StopAllForUserAsync();
            UpdateStatusText.Text = "正在下载更新…";
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                UpdateStatusText.Text = value.Total is > 0
                    ? $"正在下载更新… {value.Received * 100 / value.Total.Value}%"
                    : $"正在下载更新… {value.Received / 1024 / 1024} MB";
            });
            var package = await _updates.DownloadAndPrepareAsync(update, progress);
            await StopAllForUserAsync();
            _updates.LaunchInstaller(package);
            installing = true;
            DiagnosticLog.Info("Update.InstallerStarted", update.Version);
            UpdateStatusText.Text = "正在安装更新，应用即将退出…";
            _updateTimer?.Stop();
            Microsoft.UI.Xaml.Application.Current.Exit();
        }
        catch (Exception error) { await ShowErrorAsync("安装更新失败", error); }
        finally
        {
            if (!installing)
            {
                RootGrid.IsHitTestVisible = true;
                if (restoreMcp)
                {
                    try { await StartMcpAsync(); }
                    catch (Exception error) { await ShowErrorAsync("恢复 MCP 服务失败", error); }
                }
            }
            _installingUpdate = false;
        }
    }

    private async Task StartMcpAsync()
    {
        if (string.IsNullOrWhiteSpace(_settings.McpToken))
        {
            _settings.McpToken = McpService.CreateToken();
            await SaveSettingsAsync();
        }
        await _mcp.StartAsync(_settings.McpPort, _settings.McpToken);
        UpdateMcpStatusUi();
    }

    private async Task ApplyMcpSettingsAsync(JsonElement request)
    {
        try
        {
            if (request.TryGetProperty("theme", out var theme) && theme.ValueKind == JsonValueKind.String && theme.GetString() is { } themeValue && themeValue is "light" or "dark")
            {
                _settings.Theme = themeValue;
                SetThemeRadios(themeValue);
            }
            if (request.TryGetProperty("logLinkAction", out var linkAction) && linkAction.ValueKind == JsonValueKind.String && linkAction.GetString() is { } linkValue && linkValue is "open" or "copy")
            {
                _settings.LogLinkAction = linkValue;
                SetLogLinkRadios(linkValue);
            }
            if (request.TryGetProperty("githubLinkVisible", out var github) && github.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _settings.GithubLinkVisible = github.GetBoolean();
                GithubLinkCheckBox.IsChecked = _settings.GithubLinkVisible;
                WorkspaceGithubButton.Visibility = _settings.GithubLinkVisible ? Visibility.Visible : Visibility.Collapsed;
            }
            if (request.TryGetProperty("autostartEnabled", out var autostart) && autostart.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                var enabled = autostart.GetBoolean();
                _autostart.SetEnabled(enabled);
                _settings.AutostartEnabled = enabled;
                AutostartCheckBox.IsChecked = enabled;
            }
            if (request.TryGetProperty("previewUpdatesEnabled", out var preview) && preview.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _settings.PreviewUpdatesEnabled = preview.GetBoolean();
                _mcp.PreviewUpdatesEnabled = _settings.PreviewUpdatesEnabled;
                PreviewUpdatesCheckBox.IsChecked = _settings.PreviewUpdatesEnabled;
            }
            if (request.TryGetProperty("notificationStacking", out var stacking) && stacking.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _settings.NotificationStacking = stacking.GetBoolean();
                NotificationStackingCheckBox.IsChecked = _settings.NotificationStacking;
            }
            if (request.TryGetProperty("reduceMotion", out var reduceMotion) && reduceMotion.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _settings.ReduceMotion = reduceMotion.GetBoolean();
                ReduceMotionCheckBox.IsChecked = _settings.ReduceMotion;
                ApplySidebarTransitions();
            }
            if (request.TryGetProperty("notificationPosition", out var position) && position.ValueKind == JsonValueKind.String &&
                position.GetString() is { } positionValue && positionValue is "top-left" or "top-center" or "top-right" or "bottom-left" or "bottom-center" or "bottom-right")
            {
                _settings.NotificationPosition = positionValue;
                SetNotificationPositionRadios(positionValue);
            }
            _notifications.Configure(_settings.NotificationPosition, _settings.ReduceMotion, _settings.NotificationStacking);
            ApplyTheme();
            await SaveSettingsAsync();
        }
        catch (Exception error) { await ShowErrorAsync("应用 MCP 设置请求失败", error); }
    }

    private void McpEnabledCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(McpEnabledCheckBox, ApplyMcpEnabledSettingAsync, delayMs: 320);

    private void McpSilentCheckBox_Click(object sender, RoutedEventArgs args) =>
        RunSwitchDebounced(McpSilentCheckBox, ApplyMcpSilentSettingAsync);

    private async Task ApplyMcpSilentSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.McpSilentExecution = McpSilentCheckBox.IsChecked == true;
        _mcp.SilentExecutionEnabled = _settings.McpSilentExecution;
        await SaveSettingsAsync();
    }

    private readonly Dictionary<string, CheckBox> _mcpToolToggles = [];
    private bool _applyingMcpToolUi;
    private bool _mcpToolTogglesBuilt;

    // The 30+ toggle rows live in a collapsed settings section; building them lazily keeps the
    // startup path short so the splash frame appears immediately.
    private void EnsureMcpToolToggles()
    {
        if (_mcpToolTogglesBuilt) return;
        _mcpToolTogglesBuilt = true;
        BuildMcpToolToggles();
        ApplyMcpToolTogglesState();
    }

    private bool IsToolEnabledBySettings(string name) =>
        !_settings.McpToolsCustomized || _settings.McpAllowedTools.Contains(name);

    private void BuildMcpToolToggles()
    {
        var font = Application.Current.Resources["RunvokeMonoFont"] as FontFamily;
        var readIndex = 0;
        var writeIndex = 0;
        foreach (var tool in McpService.ToolCatalog)
        {
            // 中文用途为主、工具名为辅：用户按用途勾选，Agent 侧仍以工具名识别。
            var label = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock
            {
                Text = tool.Description,
                Style = Application.Current.Resources["RunvokeToolLabelStyle"] as Style,
            });
            label.Children.Add(new TextBlock
            {
                Text = tool.Name,
                FontFamily = font,
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
            });
            var toggle = new CheckBox
            {
                Content = label,
                Tag = tool.Name,
                Style = Application.Current.Resources["RunvokeCheckBoxStyle"] as Style,
                Margin = new Thickness(0, 0, 0, 10),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, $"{tool.Name}：{tool.Description}");
            toggle.Checked += McpToolToggle_Changed;
            toggle.Unchecked += McpToolToggle_Changed;
            var grid = tool.Writes ? McpWriteToolsGrid : McpReadToolsGrid;
            var index = tool.Writes ? writeIndex++ : readIndex++;
            if (index % 2 == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(toggle, index / 2);
            Grid.SetColumn(toggle, index % 2);
            grid.Children.Add(toggle);
            _mcpToolToggles[tool.Name] = toggle;
        }
    }

    private void McpToolToggle_Changed(object sender, RoutedEventArgs args)
    {
        if (_applyingMcpToolUi) return;
        _settings.McpToolsCustomized = true;
        UpdateMcpToolSummary();
        RunSwitchDebounced("mcptools", SaveMcpToolSettingsAsync, 320);
    }

    private async Task SaveMcpToolSettingsAsync()
    {
        if (_loadingSettings) return;
        _settings.McpAllowedTools = _mcpToolToggles
            .Where(pair => pair.Value.IsChecked == true)
            .Select(pair => pair.Key)
            .ToList();
        _settings.McpToolsCustomized = true;
        ApplyMcpToolPolicy();
        await SaveSettingsAsync();
    }

    private void McpModeRadio_Checked(object sender, RoutedEventArgs args)
    {
        if (_loadingSettings || _applyingMcpToolUi || sender is not RadioButton { Tag: string mode }) return;
        _settings.McpReadOnly = mode == "read";
        UpdateMcpModePill(animate: true);
        UpdateMcpWriteToolAvailability();
        ApplyMcpToolPolicy();
        RunSwitchDebounced("mcpmode", SaveMcpModeSettingAsync, 320);
    }

    private async Task SaveMcpModeSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.McpReadOnly = McpModeReadRadio.IsChecked == true;
        ApplyMcpToolPolicy();
        await SaveSettingsAsync();
    }

    private void UpdateMcpModePill(bool animate)
    {
        var target = McpModeEditRadio.IsChecked == true ? 58d : 0d;
        StopSidebar(McpModePillShift);
        if (!animate || !SidebarMotion)
        {
            McpModePillShift.X = target;
            return;
        }
        var from = McpModePillShift.X;
        McpModePillShift.X = target;
        var storyboard = new Storyboard();
        storyboard.Children.Add(Tween(McpModePillShift, "X", from, target, 260, (0.34, 1.56, 0.64, 1)));
        PlaySidebar(McpModePillShift, storyboard);
    }

    private void UpdateMcpWriteToolAvailability()
    {
        foreach (var tool in McpService.ToolCatalog.Where(item => item.Writes))
            if (_mcpToolToggles.TryGetValue(tool.Name, out var toggle))
                toggle.IsEnabled = !_settings.McpReadOnly;
        UpdateMcpToolSummary();
    }

    private void ApplyMcpToolTogglesState()
    {
        _applyingMcpToolUi = true;
        try
        {
            McpModeEditRadio.IsChecked = !_settings.McpReadOnly;
            McpModeReadRadio.IsChecked = _settings.McpReadOnly;
            UpdateMcpModePill(animate: false);
            foreach (var (name, toggle) in _mcpToolToggles)
                toggle.IsChecked = IsToolEnabledBySettings(name);
            foreach (var tool in McpService.ToolCatalog.Where(item => item.Writes))
                if (_mcpToolToggles.TryGetValue(tool.Name, out var toggle))
                    toggle.IsEnabled = !_settings.McpReadOnly;
        }
        finally { _applyingMcpToolUi = false; }
        UpdateMcpToolSummary();
    }

    private void ApplyMcpToolSettingsToUi()
    {
        _applyingMcpToolUi = true;
        try
        {
            McpModeEditRadio.IsChecked = !_settings.McpReadOnly;
            McpModeReadRadio.IsChecked = _settings.McpReadOnly;
            UpdateMcpModePill(animate: false);
        }
        finally { _applyingMcpToolUi = false; }
        if (_mcpToolTogglesBuilt) ApplyMcpToolTogglesState();
        else UpdateMcpToolSummary();
        ApplyMcpToolPolicy();
    }

    private void ApplyMcpToolPolicy()
    {
        _mcp.ReadOnlyMode = _settings.McpReadOnly;
        _mcp.AllowedTools = _settings.McpToolsCustomized
            ? new HashSet<string>(_settings.McpAllowedTools, StringComparer.Ordinal)
            : null;
    }

    private async Task ApplyMcpEnabledSettingAsync()
    {
        if (_loadingSettings) return;
        _settings.McpEnabled = McpEnabledCheckBox.IsChecked == true;
        try
        {
            if (_settings.McpEnabled) await StartMcpAsync();
            else await _mcp.StopAsync();
            UpdateMcpStatusUi();
            await SaveSettingsAsync();
        }
        catch (Exception error)
        {
            _settings.McpEnabled = false;
            McpEnabledCheckBox.IsChecked = false;
            UpdateMcpStatusUi();
            if (error is HttpListenerException)
                await ShowErrorAsync("启动 MCP 服务失败", new InvalidOperationException(
                    $"端口 {_settings.McpPort} 已被其他程序占用（可能另一个 Runvoke 正在运行），请关闭后重试。"));
            else
                await ShowErrorAsync("启动 MCP 服务失败", error);
        }
    }

    private string McpEndpoint => $"http://127.0.0.1:{_settings.McpPort}/mcp/";

    private string BuildMcpConfigJson()
    {
        var configuration = new
        {
            mcpServers = new
            {
                runvoke = new
                {
                    type = "streamable-http",
                    url = McpEndpoint,
                    headers = new { Authorization = $"Bearer {_settings.McpToken}" },
                },
            },
        };
        return JsonSerializer.Serialize(configuration, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    private void UpdateMcpStatusUi()
    {
        var enabled = _settings.McpEnabled;
        var running = enabled && _mcp.IsRunning;
        McpDetailsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        McpServiceNote.Text = enabled
            ? "仅监听本机 127.0.0.1，供本机 Agent 读取项目、日志并执行受控操作。"
            : "仅监听本机 127.0.0.1，供本机 Agent 读取项目、日志并执行受控操作。开启后会生成本机认证令牌并显示连接配置。";
        McpStatusChipText.Text = running ? "运行中" : enabled ? "未运行" : "已关闭";
        McpStatusChipText.Foreground = ThemedBrush(running ? "RunvokeAccentStrongBrush" : "RunvokeMutedBrush");
        McpStatusChip.BorderBrush = ThemedBrush(running ? "RunvokeAccentBrush" : "RunvokeLineBrush");
        McpStatusChipDot.Fill = ThemedBrush(running ? "RunvokeAccentBrush" : "RunvokeSubtleBrush");
        var endpoint = McpEndpoint;
        McpEndpointDisplay.Text = endpoint;
        ToolTipService.SetToolTip(McpEndpointDisplay, endpoint);
        McpTokenDisplay.Text = MaskMcpToken(_settings.McpToken);
        McpConfigText.Text = BuildMcpConfigJson();
    }

    /// <summary>The token row never renders the full secret; copying still yields the real value.</summary>
    private static string MaskMcpToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "尚未生成";
        return token.Length <= 12 ? "••••••••••••" : $"{token[..4]}••••••••{token[^4..]}";
    }

    private void SetMcpDisclosure(FrameworkElement panel, FontIcon icon, Button button, bool open, string name)
    {
        panel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        icon.Glyph = open ? "" : "";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, (open ? "收起" : "展开") + name);
    }

    private void McpConfigToggleButton_Click(object sender, RoutedEventArgs args)
    {
        var open = McpConfigPreview.Visibility != Visibility.Visible;
        SetMcpDisclosure(McpConfigPreview, McpConfigToggleIcon, McpConfigToggleButton, open, "客户端配置预览");
        McpConfigToggleText.Text = open ? "收起" : "预览";
    }

    private void McpToolsToggleButton_Click(object sender, RoutedEventArgs args)
    {
        EnsureMcpToolToggles();
        SetMcpDisclosure(McpToolsPanel, McpToolsToggleIcon, McpToolsToggleButton,
            McpToolsPanel.Visibility != Visibility.Visible, "工具清单");
    }

    private void McpToolsSelectAllButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string group }) return;
        var toggles = McpService.ToolCatalog
            .Where(tool => tool.Writes == (group == "write"))
            .Select(tool => _mcpToolToggles.GetValueOrDefault(tool.Name))
            .OfType<CheckBox>()
            .ToList();
        var check = toggles.Any(toggle => toggle.IsChecked != true);
        _applyingMcpToolUi = true;
        try { foreach (var toggle in toggles) toggle.IsChecked = check; }
        finally { _applyingMcpToolUi = false; }
        _settings.McpToolsCustomized = true;
        UpdateMcpToolSummary();
        RunSwitchDebounced("mcptools", SaveMcpToolSettingsAsync, 320);
    }

    private void UpdateMcpToolSummary()
    {
        int readTotal = 0, readOn = 0, writeTotal = 0, writeOn = 0;
        foreach (var tool in McpService.ToolCatalog)
        {
            var on = _mcpToolToggles.TryGetValue(tool.Name, out var toggle)
                ? toggle.IsChecked == true
                : IsToolEnabledBySettings(tool.Name);
            if (tool.Writes) { writeTotal++; if (on) writeOn++; }
            else { readTotal++; if (on) readOn++; }
        }
        McpReadToolsTitle.Text = $"读取工具 · {readOn}/{readTotal}";
        McpWriteToolsTitle.Text = _settings.McpReadOnly ? "写入工具 · 只读模式下停用" : $"写入工具 · {writeOn}/{writeTotal}";
        McpReadToolsAllButton.Content = readOn == readTotal ? "清空" : "全选";
        McpWriteToolsAllButton.Content = writeOn == writeTotal ? "清空" : "全选";
        McpWriteToolsAllButton.IsEnabled = !_settings.McpReadOnly;
        McpToolSummaryText.Text = _settings.McpReadOnly
            ? $"只读模式：开放 {readOn} 个查询工具，写入工具全部停用。"
            : $"编辑模式：已允许 {readOn + writeOn} / {readTotal + writeTotal} 个工具，可在工具清单中逐项调整。";
    }

    private async void CopyMcpEndpointButton_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            CopyText(McpEndpoint);
            ShowToast("MCP 端点已复制");
        }
        catch (Exception error) { await ShowErrorAsync("复制 MCP 端点失败", error); }
    }

    private async void CopyMcpTokenButton_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_settings.McpToken)) return;
            CopyText(_settings.McpToken);
            ShowToast("认证令牌已复制");
        }
        catch (Exception error) { await ShowErrorAsync("复制认证令牌失败", error); }
    }

    private async void CopyMcpConfigButton_Click(object sender, RoutedEventArgs args)
    {
        try
        {
            CopyText(BuildMcpConfigJson());
            ShowToast("MCP 配置已复制");
        }
        catch (Exception error) { await ShowErrorAsync("复制 MCP 配置失败", error); }
    }

    private async void CreateGroupButton_Click(object sender, RoutedEventArgs args) => await CreateGroupAsync(null);

    /// <summary>Creates a group; when <paramref name="moveProject"/> is given, that project is moved into it.</summary>
    private async Task CreateGroupAsync(ProjectConfig? moveProject)
    {
        var input = new TextBox { PlaceholderText = "例如：前端项目" };
        input.Loaded += (_, _) => input.Focus(FocusState.Programmatic);
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(input);
        if (moveProject is not null)
            form.Children.Add(new TextBlock
            {
                Text = $"创建后会将「{moveProject.Name}」移入此分组。",
                FontSize = 12,
                Opacity = 0.7,
                TextWrapping = TextWrapping.Wrap,
            });
        var dialog = new ContentDialog
        {
            Title = "新建分组",
            Content = form,
            PrimaryButtonText = moveProject is null ? "创建" : "创建并移入",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = DropRoot.ActualTheme,
        };
        dialog.Tag = "项目分组";
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        try
        {
            var group = new ProjectGroup { Id = Guid.NewGuid().ToString("N"), Name = input.Text.Trim() };
            await _core.SaveGroupAsync(group);
            if (moveProject is not null)
                await _core.MoveProjectAsync(moveProject.Id, group.Id, int.MaxValue);
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("创建分组失败", error); }
    }

    private async void ToggleAllGroupsButton_Click(object sender, RoutedEventArgs args)
    {
        if (!CanToggleAllGroups || _sidebarToggling || _dragActive || _savingDragOrder) return;
        var collapse = HasExpandedSection;
        var previousGroups = Groups.ToDictionary(group => group.Id, group => group.Collapsed);
        var previousUngrouped = _settings.UngroupedCollapsed;
        _sidebarToggling = true;
        ClearRowHovers();
        foreach (var header in SidebarRows.Where(row => row.IsHeader)) RotateChevron(header, collapse);
        if (collapse)
            await CollapseRowsAsync(row => row.Project is not null);
        else
            QueueExpand(Projects.Select(project => project.Id));
        // Update the sidebar first so the expand animation never waits on disk I/O.
        foreach (var group in Groups) group.Collapsed = collapse;
        _settings.UngroupedCollapsed = collapse;
        if (collapse) PadSidebarBeforeCollapse();
        RefreshVisibleProjects();
        ReleaseCollapsedRows();
        ClearExpandFlagsSoon();
        _suppressWorkspaceReload = true;
        try
        {
            if (Groups.Count > 0)
            {
                var workspace = await _core.LoadWorkspaceAsync();
                foreach (var group in workspace.Groups) group.Collapsed = collapse;
                await _core.SaveWorkspaceAsync(workspace);
            }
            await _settingsStore.SaveAsync(_settings);
        }
        catch (Exception error)
        {
            foreach (var group in Groups)
                if (previousGroups.TryGetValue(group.Id, out var was)) group.Collapsed = was;
            _settings.UngroupedCollapsed = previousUngrouped;
            RefreshVisibleProjects();
            SyncGroupChevrons();
            await ShowErrorAsync("保存分组状态失败", error);
        }
        finally
        {
            _suppressWorkspaceReload = false;
            _sidebarToggling = false;
        }
    }

    private async void RenameGroupButton_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.Tag is not ProjectGroup group) return;
        var input = new TextBox { Text = group.Name, PlaceholderText = "分组名称" };
        input.Loaded += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        var dialog = new ContentDialog
        {
            Title = "重命名分组",
            Content = input,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = DropRoot.ActualTheme,
        };
        dialog.Tag = "项目分组";
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(input.Text)) return;
        try
        {
            group.Name = input.Text.Trim();
            await _core.SaveGroupAsync(group);
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("重命名分组失败", error); }
    }

    private async void GitHubButton_Click(object sender, RoutedEventArgs args)
    {
        try { _logLinks.Open(new Uri("https://github.com/GezelligheidLin/Runvoke")); }
        catch (Exception error) { await ShowErrorAsync("打开 GitHub 仓库失败", error); }
    }

    private async void AddProjectButton_Click(object sender, RoutedEventArgs args) =>
        await ShowProjectEditorAsync(null);

    private async void EditProjectButton_Click(object sender, RoutedEventArgs args) =>
        await ShowProjectEditorAsync(SelectedProject);

    private async void DeleteProjectButton_Click(object sender, RoutedEventArgs args) =>
        await DeleteProjectAsync(SelectedProject, sender as FrameworkElement);

    private async Task DeleteProjectAsync(ProjectConfig? project, FrameworkElement? anchor)
    {
        if (project is null) return;
        var activeRuns = Runs
            .Where(run => run.ProjectId == project.Id && run.State is ("starting" or "running" or "stopping"))
            .ToArray();
        var message = activeRuns.Length == 0
            ? $"确定删除「{project.Name}」的配置吗？项目目录本身不会被删除。"
            : $"确定删除「{project.Name}」的配置吗？该项目当前有 {activeRuns.Length} 个运行实例，删除前会停止它们；项目目录本身不会被删除。";
        if (!await ConfirmAsync(anchor, message, "删除", true)) return;
        try
        {
            foreach (var run in activeRuns) _userStoppedRuns.Add(run.RunId);
            foreach (var run in activeRuns)
            {
                try { await _core.StopRunAsync(run.RunId); }
                catch (KeyNotFoundException) { }
            }
            await _core.DeleteProjectAsync(project.Id);
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("删除项目失败", error); }
    }

    // The sidebar row the project context menu was opened on; anchors confirmations after the menu closes.
    private FrameworkElement? _projectMenuAnchor;

    private static bool IsActiveRun(RuntimeStatus run) => run.State is "starting" or "running" or "stopping";

    /// <summary>
    /// Rebuilds the per-project parts of the context menu: task start/stop entries on top,
    /// the "open with" list and the group list, so every action is one click away.
    /// </summary>
    private void ProjectContextMenu_Opening(object? sender, object args)
    {
        if (sender is not MenuFlyout menu) return;
        var project = (menu.Target as FrameworkElement)?.DataContext is SidebarRow { Project: { } rowProject }
            ? rowProject
            : menu.Items.OfType<MenuFlyoutItem>().Select(item => item.Tag).OfType<ProjectConfig>().FirstOrDefault();
        if (project is null) return;
        _projectMenuAnchor = menu.Target as FrameworkElement;

        // Everything above the "open" submenu is generated; drop the previous batch first.
        while (menu.Items.Count > 0 && menu.Items[0] is not MenuFlyoutSubItem { Name: "ProjectOpenSubmenu" })
            menu.Items.RemoveAt(0);
        var index = 0;
        foreach (var task in project.Tasks)
        {
            var active = Runs.FirstOrDefault(run => run.ProjectId == project.Id && run.TaskId == task.Id && IsActiveRun(run));
            var item = new MenuFlyoutItem
            {
                Text = active is null ? $"启动「{task.Name}」" : $"停止「{task.Name}」",
                Icon = new FontIcon { Glyph = active is null ? "" : "" },
            };
            item.Click += async (_, _) => await ToggleProjectTaskAsync(project, task);
            menu.Items.Insert(index++, item);
        }
        if (index > 0) menu.Items.Insert(index, new MenuFlyoutSeparator());

        foreach (var submenu in menu.Items.OfType<MenuFlyoutSubItem>())
        {
            submenu.Items.Clear();
            if (submenu.Name == "ProjectOpenSubmenu") FillOpenSubmenu(submenu, project);
            else if (submenu.Name == "ProjectMoveSubmenu") FillMoveSubmenu(submenu, project);
        }
    }

    private void FillOpenSubmenu(MenuFlyoutSubItem submenu, ProjectConfig project)
    {
        foreach (var source in OpenSources)
        {
            var item = new MenuFlyoutItem { Text = $"用 {source.Name} 打开" };
            item.Click += async (_, _) =>
            {
                try { _core.OpenProjectWithSource(project.Directory, source); }
                catch (Exception error) { await ShowErrorAsync("打开项目失败", error); }
            };
            submenu.Items.Add(item);
        }
        if (OpenSources.Count == 0)
        {
            var code = new MenuFlyoutItem { Text = "用 VS Code 打开" };
            code.Click += async (_, _) =>
            {
                try { _core.OpenProjectInVisualStudioCode(project.Directory); }
                catch (Exception error) { await ShowErrorAsync("打开 VS Code 失败", error); }
            };
            submenu.Items.Add(code);
        }
        submenu.Items.Add(new MenuFlyoutSeparator());
        var explorer = new MenuFlyoutItem { Text = "在文件管理器中打开" };
        explorer.Click += async (_, _) =>
        {
            try { _core.OpenProjectDirectory(project.Directory); }
            catch (Exception error) { await ShowErrorAsync("打开项目目录失败", error); }
        };
        submenu.Items.Add(explorer);
    }

    private void FillMoveSubmenu(MenuFlyoutSubItem submenu, ProjectConfig project)
    {
        var targets = Groups.Select(group => ((string?)group.Id, group.Name)).ToList();
        targets.Add((null, "未分组"));
        foreach (var (id, name) in targets)
        {
            // The current group is checked, so the menu also answers "where is it now".
            var item = new RadioMenuFlyoutItem { Text = name, GroupName = "ProjectMoveTarget", IsChecked = id == project.GroupId };
            item.Click += async (_, _) => await MoveProjectToGroupAsync(project, id, name);
            submenu.Items.Add(item);
        }
        submenu.Items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutItem { Text = "新建分组…" };
        create.Click += async (_, _) => await CreateGroupAsync(project);
        submenu.Items.Add(create);
    }

    private async Task MoveProjectToGroupAsync(ProjectConfig project, string? groupId, string groupName)
    {
        if (project.GroupId == groupId) return;
        try
        {
            await _core.MoveProjectAsync(project.Id, groupId, int.MaxValue);
            await LoadWorkspaceAsync();
            ShowToast($"已移动到「{groupName}」");
        }
        catch (Exception error) { await ShowErrorAsync("移动项目失败", error); }
    }

    private async Task ToggleProjectTaskAsync(ProjectConfig project, ProjectTask task)
    {
        if (_installingUpdate) return;
        // Show the project so its run record and logs are visible right after the action.
        SelectedProject = project;
        var active = Runs.FirstOrDefault(run => run.ProjectId == project.Id && run.TaskId == task.Id && IsActiveRun(run));
        try
        {
            if (active is not null)
            {
                await ConfirmStopRunAsync(active, _projectMenuAnchor);
            }
            else
            {
                SelectedRun = await _core.StartTaskAsync(project.Id, task.Id);
                ShowToast($"已开始执行「{task.Name}」");
            }
        }
        catch (Exception error) { await ShowErrorAsync("任务操作失败", error); }
    }

    private async void ProjectContextEdit_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as MenuFlyoutItem)?.Tag is ProjectConfig project)
        {
            SelectedProject = project;
            await ShowProjectEditorAsync(project);
        }
    }

    private async void ProjectContextCopyPath_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as MenuFlyoutItem)?.Tag is not ProjectConfig project) return;
        try { CopyText(project.Directory); ShowToast("路径已复制"); }
        catch (Exception error) { await ShowErrorAsync("复制项目路径失败", error); }
    }

    private async void ProjectContextDelete_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as MenuFlyoutItem)?.Tag is ProjectConfig project)
            await DeleteProjectAsync(project, _projectMenuAnchor);
    }

    private async Task ShowProjectEditorAsync(ProjectConfig? source)
    {
        var project = source is null ? new ProjectConfig
        {
            Id = Guid.NewGuid().ToString("N"),
            Tasks = [],
        } : CloneProject(source);
        var taskRows = new List<TaskEditorRow>();
        StackPanel taskList = null!;
        Button addTask = null!;
        var name = new TextBox { Header = "项目名称", Text = project.Name, PlaceholderText = "留空时使用目录名" };
        var directory = new TextBox { Header = "项目目录", Text = project.Directory, PlaceholderText = "粘贴绝对路径，或点击右侧选择" };
        var chooseDirectory = new Button { Content = "选择目录…", VerticalAlignment = VerticalAlignment.Bottom };
        chooseDirectory.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null)
            {
                directory.Text = folder.Path;
                try
                {
                    var detected = await _core.DetectProjectAsync(folder.Path);
                    if (string.IsNullOrWhiteSpace(name.Text)) name.Text = detected.Name;
                    if (taskRows.Count == 0) AddTaskRow(detected.Tasks.FirstOrDefault() ?? new ProjectTask { Id = Guid.NewGuid().ToString("N"), Name = "开发服务器", Command = detected.Command, Mode = "service" });
                    else if (string.IsNullOrWhiteSpace(taskRows[0].Command.Text)) taskRows[0].Command.Text = detected.Command;
                }
                catch
                {
                    if (string.IsNullOrWhiteSpace(name.Text)) name.Text = folder.Name;
                }
            }
        };
        var groupOptions = new List<ProjectGroup?> { null };
        groupOptions.AddRange(Groups);
        var group = new ComboBox
        {
            Header = "分组",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = groupOptions.Select(item => item?.Name ?? "未分组").ToList(),
            SelectedIndex = Math.Max(0, groupOptions.FindIndex(item => item?.Id == project.GroupId)),
        };
        var port = new TextBox { Header = "本地端口（可选）", Text = project.Port?.ToString() ?? string.Empty, PlaceholderText = "例如 3000" };
        var form = new StackPanel { Spacing = 12, Width = 520 };
        taskList = new StackPanel { Spacing = 8 };
        var envRows = new List<EnvEditorRow>();
        var envList = new StackPanel { Spacing = 8 };
        addTask = new Button { Content = "＋ 新增任务", HorizontalAlignment = HorizontalAlignment.Left };
        var addEnv = new Button { Content = "＋ 新增环境变量", HorizontalAlignment = HorizontalAlignment.Left };
        void RefreshTaskControls()
        {
            // The last remaining task cannot be removed, and the list is capped at three.
            foreach (var row in taskRows) row.Remove.Visibility = taskRows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            addTask.IsEnabled = taskRows.Count < 3;
        }
        void AddTaskRow(ProjectTask task)
        {
            if (taskRows.Count >= 3) return;
            var row = new TaskEditorRow(task);
            taskRows.Add(row);
            row.Remove.Click += (_, _) =>
            {
                taskRows.Remove(row);
                taskList.Children.Remove(row.Root);
                RefreshTaskControls();
            };
            taskList.Children.Add(row.Root);
            RefreshTaskControls();
        }
        foreach (var task in project.Tasks.Take(3)) AddTaskRow(task);
        if (taskRows.Count == 0) AddTaskRow(new ProjectTask { Id = "default", Name = "开发服务器", Mode = "service" });
        addTask.Click += (_, _) => AddTaskRow(new ProjectTask { Id = Guid.NewGuid().ToString("N"), Name = $"任务 {taskRows.Count + 1}", Mode = "service" });
        void AddEnvRow(EnvVariable variable)
        {
            var row = new EnvEditorRow(variable);
            envRows.Add(row);
            row.Remove.Click += (_, _) => { envRows.Remove(row); envList.Children.Remove(row.Root); };
            envList.Children.Add(row.Root);
        }
        foreach (var variable in project.Env) AddEnvRow(variable);
        addEnv.Click += (_, _) => AddEnvRow(new EnvVariable());
        static Grid Pair(FrameworkElement wide, FrameworkElement narrow, GridLength narrowWidth)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = narrowWidth });
            Grid.SetColumn(narrow, 1);
            grid.Children.Add(wide);
            grid.Children.Add(narrow);
            return grid;
        }
        static StackPanel Section(string title, string hint)
        {
            var panel = new StackPanel { Spacing = 2, Margin = new Thickness(0, 6, 0, 0) };
            panel.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = hint, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
            return panel;
        }
        // Directory comes first: choosing it fills in the name and the first command.
        form.Children.Add(Pair(directory, chooseDirectory, GridLength.Auto));
        form.Children.Add(name);
        form.Children.Add(Pair(group, port, new GridLength(170)));
        form.Children.Add(Section("任务", "最多 3 条。常驻服务会持续运行，一次任务执行完即结束。"));
        form.Children.Add(taskList);
        form.Children.Add(addTask);
        form.Children.Add(Section("环境变量（可选）", "启动该项目的任务时注入，仅保存在本机。"));
        form.Children.Add(envList);
        form.Children.Add(addEnv);
        var errorBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var layout = new Grid { RowSpacing = 10 };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroller = new ScrollViewer
        {
            Content = form,
            Padding = new Thickness(0, 0, 14, 0),
            MaxHeight = 460,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        Grid.SetRow(errorBar, 1);
        layout.Children.Add(scroller);
        layout.Children.Add(errorBar);
        var dialog = new ContentDialog
        {
            Title = source is null ? "添加项目" : $"编辑「{source.Name}」",
            Content = layout,
            PrimaryButtonText = source is null ? "添加" : "保存",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = DropRoot.ActualTheme,
        };
        dialog.Resources["ContentDialogMaxWidth"] = 640d;
        dialog.Tag = "项目配置";
        string DirectoryText() => directory.Text.Trim().Trim('"').Trim();
        string? Validate()
        {
            var path = DirectoryText();
            if (path.Length == 0) return "请选择项目目录。";
            if (!Directory.Exists(path)) return "项目目录不存在，请检查路径。";
            var portText = port.Text.Trim();
            if (portText.Length > 0 && !(ushort.TryParse(portText, out var value) && value > 0)) return "端口需为 1–65535 之间的数字。";
            if (taskRows.All(row => string.IsNullOrWhiteSpace(row.Command.Text))) return "至少需要一条填写了命令的任务。";
            if (envRows.Any(row => row.Key.Text.Trim() is { Length: > 0 } key ? !IsValidEnvironmentKey(key) : row.Value.Text.Length > 0))
                return "环境变量名称不能为空，且只能包含字母、数字、下划线、短横线和点。";
            return null;
        }
        // Validate while the dialog is still open so a mistake never throws away what was typed.
        dialog.PrimaryButtonClick += (_, clickArgs) =>
        {
            if (Validate() is not { } problem) return;
            clickArgs.Cancel = true;
            errorBar.Message = problem;
            errorBar.IsOpen = true;
        };
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        project.Directory = DirectoryText();
        project.GroupId = group.SelectedIndex >= 0 ? groupOptions[group.SelectedIndex]?.Id : null;
        project.Port = ushort.TryParse(port.Text.Trim(), out var parsedPort) && parsedPort > 0 ? parsedPort : null;
        project.Env = envRows
            .Select(row => new EnvVariable { Key = row.Key.Text.Trim(), Value = row.Value.Text })
            .Where(variable => IsValidEnvironmentKey(variable.Key))
            .Take(64)
            .ToList();
        project.Name = string.IsNullOrWhiteSpace(name.Text) ? Path.GetFileName(project.Directory.TrimEnd(Path.DirectorySeparatorChar)) : name.Text.Trim();
        project.Tasks = taskRows
            .Select(row => new ProjectTask
            {
                Id = row.Task.Id,
                Name = string.IsNullOrWhiteSpace(row.Name.Text) ? "未命名任务" : row.Name.Text.Trim(),
                Command = row.Command.Text.Trim(),
                Mode = (row.Mode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "service",
            })
            .Where(task => !string.IsNullOrWhiteSpace(task.Command))
            .Take(3)
            .ToList();
        if (project.Tasks.Count == 0)
        {
            await ShowErrorAsync("保存项目失败", new InvalidOperationException("至少需要一条包含命令的任务。"));
            return;
        }
        project.Command = project.Tasks[0].Command;
        try
        {
            await _core.SaveProjectAsync(project);
            await LoadWorkspaceAsync();
            ShowToast(source is null ? "项目已接入启动器" : "项目配置已更新");
        }
        catch (Exception error) { await ShowErrorAsync("保存项目失败", error); }
    }

    private static ProjectConfig CloneProject(ProjectConfig source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Directory = source.Directory,
        GroupId = source.GroupId,
        Command = source.Command,
        Port = source.Port,
        Env = source.Env.Select(variable => new EnvVariable { Key = variable.Key, Value = variable.Value }).ToList(),
        Tasks = source.Tasks.Select(task => new ProjectTask { Id = task.Id, Name = task.Name, Command = task.Command, Mode = task.Mode }).ToList(),
    };

    private static bool IsValidEnvironmentKey(string key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 128 &&
        key.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.');

    private sealed class TaskEditorRow
    {
        public TaskEditorRow(ProjectTask task)
        {
            Task = task;
            Name = new TextBox { Header = "任务名称", Text = task.Name, PlaceholderText = "例如：开发服务器" };
            Command = new TextBox { Header = "命令", Text = task.Command, PlaceholderText = "例如：pnpm dev" };
            Mode = new ComboBox { Header = "类型", HorizontalAlignment = HorizontalAlignment.Stretch };
            Mode.Items.Add(new ComboBoxItem { Content = "常驻服务", Tag = "service" });
            Mode.Items.Add(new ComboBoxItem { Content = "一次任务", Tag = "once" });
            Mode.SelectedIndex = string.Equals(task.Mode, "once", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            Remove = new Button { Content = "移除", VerticalAlignment = VerticalAlignment.Bottom };
            ToolTipService.SetToolTip(Remove, "移除此任务");
            // Name and type share a line, the command gets the full width below.
            var fields = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn(Mode, 1);
            Grid.SetColumn(Remove, 2);
            Grid.SetRow(Command, 1);
            Grid.SetColumnSpan(Command, 3);
            fields.Children.Add(Name);
            fields.Children.Add(Mode);
            fields.Children.Add(Remove);
            fields.Children.Add(Command);
            Root = new Grid
            {
                Padding = new Thickness(12, 10, 12, 12),
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(1),
                // Neutral translucent line that reads in both light and dark themes.
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x40, 0x80, 0x80, 0x80)),
            };
            Root.Children.Add(fields);
        }

        public ProjectTask Task { get; }
        public TextBox Name { get; }
        public TextBox Command { get; }
        public ComboBox Mode { get; }
        public Button Remove { get; }
        public Grid Root { get; }
    }

    private sealed class EnvEditorRow
    {
        public EnvEditorRow(EnvVariable variable)
        {
            Key = new TextBox { PlaceholderText = "名称，例如 NODE_ENV", Text = variable.Key };
            Value = new TextBox { PlaceholderText = "值", Text = variable.Value };
            Remove = new Button { Content = "移除" };
            Root = new Grid { ColumnSpacing = 8 };
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(Value, 1);
            Grid.SetColumn(Remove, 2);
            Root.Children.Add(Key); Root.Children.Add(Value); Root.Children.Add(Remove);
        }
        public TextBox Key { get; }
        public TextBox Value { get; }
        public Button Remove { get; }
        public Grid Root { get; }
    }

    private async void DeleteGroupButton_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.Tag is not ProjectGroup group) return;
        if (!await ConfirmAsync(sender as FrameworkElement, $"删除「{group.Name}」后，组内项目会保留并移到未分组。", "删除", true)) return;
        try
        {
            await _core.DeleteGroupAsync(group.Id);
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("删除分组失败", error); }
    }

    private async Task PersistSidebarOrderAsync(string droppedId, bool dropped)
    {
        try
        {
            var workspace = await _core.LoadWorkspaceAsync();
            var byId = workspace.Projects.ToDictionary(project => project.Id);
            var visibleIds = SidebarRows.Where(row => row.Project is not null).Select(row => row.Project!.Id).ToHashSet();
            var hasHeaders = SidebarRows.Any(row => row.IsHeader);
            var currentGroup = hasHeaders ? SidebarRows.First(row => row.IsHeader).Group?.Id : null;
            var order = new List<string>();
            foreach (var row in SidebarRows)
            {
                if (row.IsHeader)
                {
                    currentGroup = row.Group?.Id;
                    if (row.Collapsed)
                        order.AddRange(Projects.Where(project => project.GroupId == currentGroup && !visibleIds.Contains(project.Id)).Select(project => project.Id));
                    continue;
                }
                if (row.Project is null || !byId.TryGetValue(row.Project.Id, out var moved)) continue;
                if (hasHeaders) moved.GroupId = currentGroup;
                order.Add(moved.Id);
            }
            var ordered = order.Distinct().Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            ordered.AddRange(workspace.Projects.Where(project => !order.Contains(project.Id)));
            workspace.Projects = ordered;
            _suppressWorkspaceReload = true;
            try { await _core.SaveWorkspaceAsync(workspace); }
            finally { _suppressWorkspaceReload = false; }
            await LoadWorkspaceAsync();
            if (dropped) SettleDroppedRow(droppedId);
        }
        catch (Exception error)
        {
            if (_projectOrderBeforeDrag is not null)
            {
                Projects.Clear();
                foreach (var project in _projectOrderBeforeDrag) Projects.Add(project);
                RefreshVisibleProjects();
            }
            await ShowErrorAsync("保存项目顺序失败", error);
        }
        finally
        {
            _projectOrderBeforeDrag = null;
        }
    }

    private async void StartTaskButton_Click(object sender, RoutedEventArgs args)
    {
        if (_installingUpdate) return;
        if ((sender as Button)?.Tag is not ProjectTask task || SelectedProject is null) return;
        var active = Runs.FirstOrDefault(run => run.ProjectId == SelectedProject.Id && run.TaskId == task.Id && run.State is ("starting" or "running" or "stopping"));
        try
        {
            if (active is not null)
            {
                await ConfirmStopRunAsync(active, sender as FrameworkElement);
            }
            else
            {
                SelectedRun = await _core.StartTaskAsync(SelectedProject.Id, task.Id);
                ShowToast($"已开始执行「{task.Name}」");
            }
        }
        catch (Exception error) { await ShowErrorAsync("任务操作失败", error); }
    }

    private async void RunTemporaryCommandButton_Click(object sender, RoutedEventArgs args)
    {
        if (_installingUpdate) return;
        if (SelectedProject is null || string.IsNullOrWhiteSpace(TemporaryCommandTextBox.Text)) return;
        try
        {
            SelectedRun = await _core.RunTemporaryCommandAsync(SelectedProject.Id, TemporaryCommandTextBox.Text);
            TemporaryCommandTextBox.Text = string.Empty;
            ShowToast("临时命令已执行");
        }
        catch (Exception error) { await ShowErrorAsync("运行临时命令失败", error); }
    }

    private async void OpenSourceButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedProject is null || (sender as FrameworkElement)?.Tag is not OpenSourceConfig source) return;
        try { _core.OpenProjectWithSource(SelectedProject.Directory, source); }
        catch (Exception error) { await ShowErrorAsync("打开项目失败", error); }
    }

    private async void AddSourceButton_Click(object sender, RoutedEventArgs args) => await ShowSourceEditorAsync(null);

    private async void EditSourceButton_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as Button)?.Tag is OpenSourceConfig source) await ShowSourceEditorAsync(source);
    }

    private async void DeleteSourceButton_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as Button)?.Tag is not OpenSourceConfig source) return;
        if (!await ConfirmAsync(sender as FrameworkElement, $"确定删除软件源「{source.Name}」吗？", "删除", true)) return;
        try
        {
            await _core.DeleteOpenSourceAsync(source.Id);
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("删除软件源失败", error); }
    }

    private async Task ShowSourceEditorAsync(OpenSourceConfig? source)
    {
        var model = source is null
            ? new OpenSourceConfig { Id = Guid.NewGuid().ToString("N"), Name = "新软件源", Arguments = "\"{directory}\"" }
            : new OpenSourceConfig { Id = source.Id, Name = source.Name, Executable = source.Executable, Arguments = source.Arguments };
        var name = new TextBox { Header = "名称", Text = model.Name };
        var executable = new TextBox { Header = "可执行程序路径或命令", Text = model.Executable, PlaceholderText = "例如 code 或 C:\\Program Files\\...\\Code.exe" };
        var arguments = new TextBox { Header = "参数模板", Text = model.Arguments, PlaceholderText = "使用 {directory} 表示项目目录" };
        var form = new StackPanel { Spacing = 8 };
        form.Children.Add(name); form.Children.Add(executable); form.Children.Add(arguments);
        var dialog = new ContentDialog
        {
            Title = source is null ? "新增软件源" : "编辑软件源",
            Content = form,
            PrimaryButtonText = "保存",
            CloseButtonText = "取消",
            XamlRoot = RootGrid.XamlRoot,
            RequestedTheme = DropRoot.ActualTheme,
        };
        dialog.Tag = "项目配置 / 打开方式";
        if (await ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        try
        {
            await _core.SaveOpenSourceAsync(new OpenSourceConfig
            {
                Id = model.Id,
                Name = name.Text.Trim(),
                Executable = executable.Text.Trim(),
                Arguments = arguments.Text,
            });
            await LoadWorkspaceAsync();
        }
        catch (Exception error) { await ShowErrorAsync("保存软件源失败", error); }
    }

    private async void StopButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedRun is null) return;
        await ConfirmStopRunAsync(SelectedRun, sender as FrameworkElement);
    }

    private async Task<bool> ConfirmStopRunAsync(RuntimeStatus run, FrameworkElement? anchor = null)
    {
        if (!await ConfirmAsync(anchor, $"确定停止「{run.TaskName}」吗？相关子进程也会被停止。", "停止任务", true)) return false;
        try
        {
            _userStoppedRuns.Add(run.RunId);
            SelectedRun = await _core.StopRunAsync(run.RunId);
            ShowToast("任务已停止");
            return true;
        }
        catch (Exception error) { await ShowErrorAsync("停止任务失败", error); return false; }
    }

    private async void StopAllButton_Click(object sender, RoutedEventArgs args)
    {
        if (ActiveRunCount == 0) return;
        if (!await ConfirmAsync(sender as FrameworkElement, $"确定停止所有项目当前运行的 {ActiveRunCount} 个任务吗？相关子进程也会一并回收。", "停止全部", true)) return;
        try
        {
            foreach (var run in Runs.Where(run => run.State is "starting" or "running" or "stopping"))
                _userStoppedRuns.Add(run.RunId);
            var stopped = ActiveRunCount;
            await StopAllForUserAsync();
            ShowToast($"已停止 {stopped} 个运行任务");
        }
        catch (Exception error) { await ShowErrorAsync("停止全部任务失败", error); }
    }

    private async void RemoveRunButton_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as Button)?.Tag is not RuntimeStatus run) return;
        if (run.State is "running" or "stopping")
        {
            await ShowErrorAsync("无法移除运行记录", new InvalidOperationException("活动运行实例必须先停止。"));
            return;
        }
        if (!await ConfirmAsync(sender as FrameworkElement, $"确定移除「{run.TaskName}」的运行记录和日志吗？", "移除", true)) return;
        _core.ForgetRun(run.RunId);
        var index = Runs.ToList().FindIndex(item => item.RunId == run.RunId);
        if (index >= 0) Runs.RemoveAt(index);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRunCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveRuns)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRunSummary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectCountSummary)));
        RefreshVisibleRuns();
        if (SelectedRun?.RunId == run.RunId) SelectedRun = null;
    }

    private async void ClearInactiveRunsButton_Click(object sender, RoutedEventArgs args)
    {
        var inactive = VisibleRuns.Where(run => run.State is not ("starting" or "running" or "stopping")).ToList();
        if (inactive.Count == 0) return;
        if (!await ConfirmAsync(sender as FrameworkElement, $"确定移除 {inactive.Count} 条已结束运行记录及其日志吗？", "清除", true)) return;
        foreach (var run in inactive) _core.ForgetRun(run.RunId);
        foreach (var run in inactive) Runs.Remove(run);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRunCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveRuns)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRunSummary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectCountSummary)));
        RefreshVisibleRuns();
        if (SelectedRun is not null && inactive.Any(run => run.RunId == SelectedRun.RunId)) SelectedRun = null;

    }

    private void ApplyRuntimeStatus(RuntimeStatus status)
    {
        if (status.State == "stopping") _userStoppedRuns.Add(status.RunId);
        if (status.State == "stopped") _userStoppedRuns.Remove(status.RunId);
        var index = Runs.ToList().FindIndex(run => run.RunId == status.RunId);
        if (index >= 0) Runs[index] = status;
        else Runs.Insert(0, status);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRunCount)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasActiveRuns)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveRunSummary)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ProjectCountSummary)));
        RefreshVisibleRuns();
        if (_sidebarRowCache.TryGetValue("p:" + status.ProjectId, out var row))
            row.State = SidebarRunState(status.ProjectId);
        if (SelectedProject?.Id == status.ProjectId)
            foreach (var task in SelectedTasks.Where(task => task.Id == status.TaskId))
                RefreshTaskRuntimeLabel(task, status.ProjectId);
        if (SelectedRun?.RunId == status.RunId ||
            (SelectedRun is null && status.State == "running" && SelectedProject?.Id == status.ProjectId))
            SelectedRun = status;
        if (status.State is "succeeded" or "failed")
        {
            var suppressed = _userStoppedRuns.Remove(status.RunId);
            var mainHandle = WindowNative.GetWindowHandle(this);
            var appActive = _windowActive || _companionWindow?.IsActive == true;
            var backgrounded = !appActive || IsIconic(mainHandle) || !IsWindowVisible(mainHandle);
            if (backgrounded && !suppressed)
            {
                var projectName = Projects.FirstOrDefault(project => project.Id == status.ProjectId)?.Name ?? "项目";
                var failed = status.State == "failed";
                _notifications.ShowAt(
                    new DesktopNotification(
                        $"「{status.TaskName}」任务已结束",
                        $"项目「{projectName}」的任务已结束。",
                        $"退出码 {(status.ExitCode is { } code ? code.ToString() : failed ? "未知" : "0")}",
                        failed,
                        status.RunId),
                    _settings.ReduceMotion,
                    _settings.NotificationPosition);
            }
        }
    }

    private void MarkLogsDirty(object? sender, LogEvent log)
    {
        if (Volatile.Read(ref _selectedRun)?.RunId == log.RunId) Interlocked.Exchange(ref _logsDirty, 1);
    }

    private void ScrollLogsToEnd()
    {
        if (AutoScrollCheckBox?.IsChecked != true || VisibleLogLines.Count == 0) return;
        if (_logScroller is null) { LogListView.ScrollIntoView(VisibleLogLines[^1]); return; }
        // Measure newly appended/wrapped rows before seeking the end; ScrollIntoView
        // can leave the trailing padding offscreen, breaking follow on the next batch.
        LogListView.UpdateLayout();
        _logScroller.ChangeView(null, _logScroller.ScrollableHeight, null, true);
    }

    private void LogList_Loaded(object sender, RoutedEventArgs args)
    {
        if (_logScroller is not null) _logScroller.ViewChanged -= LogScroll_ViewChanged;
        _logScroller = FindTemplateElement(LogListView, "ScrollViewer") as ScrollViewer;
        if (_logScroller is not null) _logScroller.ViewChanged += LogScroll_ViewChanged;
    }

    private void LogScroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_holdingLogSnapshot && !args.IsIntermediate && _logScroller is { } viewer &&
            viewer.ScrollableHeight - viewer.VerticalOffset <= 2)
            Interlocked.Exchange(ref _logsDirty, 1);
    }

    private void RefreshVisibleLogs(bool reset = false, IReadOnlyList<LogEvent>? retainedSnapshot = null)
    {
        var snapshot = retainedSnapshot ?? (SelectedRun is { } run
            ? _core.GetRecentLogs(run.RunId, LogHistoryStore.DisplayLimit)
            : Array.Empty<LogEvent>());
        var previousTail = VisibleLogLines.LastOrDefault()?.Source.RowId;
        var atBottom = _logScroller is null || _logScroller.ScrollableHeight - _logScroller.VerticalOffset <= 2;
        // If a burst evicts the line under the reader, retain this bounded view
        // until they reach the bottom or explicitly select a new run/filter.
        if (retainedSnapshot is null && !reset && !atBottom && snapshot.Count > 0 && LogListView.ItemsPanelRoot is ItemsStackPanel panel &&
            panel.FirstVisibleIndex >= 0 && panel.FirstVisibleIndex < VisibleLogLines.Count &&
            VisibleLogLines[panel.FirstVisibleIndex].Source.RowId < snapshot[0].RowId)
        {
            _holdingLogSnapshot = true;
            return;
        }
        _holdingLogSnapshot = false;
        if (reset) VisibleLogLines.Clear();
        _logSnapshot = snapshot;
        int index = 0;
        foreach (var row in snapshot)
        {
            if (_logFilter != "all" && row.Stream != _logFilter) continue;
            while (index < VisibleLogLines.Count && VisibleLogLines[index].Source.RowId < row.RowId)
                VisibleLogLines.RemoveAt(index);
            if (index == VisibleLogLines.Count)
                VisibleLogLines.Add(new LogLineView(row, _logLinks.Split(row.Message)));
            else if (VisibleLogLines[index].Source.RowId != row.RowId)
                VisibleLogLines.Insert(index, new LogLineView(row, _logLinks.Split(row.Message)));
            else if (!ReferenceEquals(VisibleLogLines[index].Source, row))
                VisibleLogLines[index].Update(row, _logLinks.Split(row.Message));
            index++;
        }
        while (VisibleLogLines.Count > index) VisibleLogLines.RemoveAt(VisibleLogLines.Count - 1);

        _localLogRowId = _logLinks.FindLocalRow(snapshot);
        foreach (var name in new[] { nameof(CanOpenLocalLogLink), nameof(LocalLogLinkVisibility),
                                      nameof(LogEmptyVisibility), nameof(LogEmptyText) })
            PropertyChanged?.Invoke(this, new(name));
        if (!reset && atBottom && VisibleLogLines.LastOrDefault()?.Source.RowId != previousTail)
            ScrollLogsToEnd();
    }

    private void AutoScrollCheckBox_Changed(object sender, RoutedEventArgs args)
    {
        var on = AutoScrollCheckBox.IsChecked == true;
        AutoScrollCheckBox.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(255,
                on ? (byte)0xC3 : (byte)0xD2,
                on ? (byte)0xDE : (byte)0xCD,
                on ? (byte)0xC1 : (byte)0xC4));
    }

    private void LogFilterButton_Click(object sender, RoutedEventArgs args)
    {
        if ((sender as Button)?.Tag is string filter)
        {
            _logFilter = filter;
            UpdateLogFilterButtons();
            RefreshVisibleLogs(reset: true);
        }
    }

    private async void CopyLogsButton_Click(object sender, RoutedEventArgs args)
    {
        if (VisibleLogLines.Count == 0) return;
        try
        {
            CopyText(string.Join(Environment.NewLine, VisibleLogLines.Select(line => line.Source).Select(log => $"[{DateTimeOffset.FromUnixTimeMilliseconds(log.Timestamp):HH:mm:ss}] {log.Stream.ToUpperInvariant()} {log.Message}")));
            ShowToast("日志已复制");
        }
        catch (Exception error) { await ShowErrorAsync("复制日志失败", error); }
    }

    private async void ClearLogsButton_Click(object sender, RoutedEventArgs args)
    {
        if (_logSnapshot.Count == 0) return;
        if (!await ConfirmAsync(sender as FrameworkElement, "确定清空当前运行实例的日志吗？", "清空", true)) return;
        if (SelectedRun is not null) _core.ClearLogs(SelectedRun.RunId);
        RefreshVisibleLogs(reset: true);
    }

    private void OpenLocalLogLinkButton_Click(object sender, RoutedEventArgs args)
    {
        if (_localLogRowId is not { } id) return;
        AutoScrollCheckBox.IsChecked = false;
        _logFilter = "all";
        UpdateLogFilterButtons();
        // Resolve the button's row against the same snapshot that produced it.
        RefreshVisibleLogs(retainedSnapshot: _logSnapshot);
        var target = VisibleLogLines.FirstOrDefault(line => line.Source.RowId == id);
        if (target is not null) LogListView.ScrollIntoView(target);
    }


    private static void CopyText(string value)
    {
        var package = new DataPackage();
        package.SetText(value);
        Clipboard.SetContent(package);
    }

    private DispatcherQueueTimer? _toastTimer;
    private TaskCompletionSource<bool>? _confirmCompletion;

    private void ShowToast(string message, bool error = false)
    {
        var dark = DropRoot.ActualTheme == ElementTheme.Dark;
        static Microsoft.UI.Xaml.Media.SolidColorBrush Brush(byte r, byte g, byte b) =>
            new(Microsoft.UI.ColorHelper.FromArgb(255, r, g, b));
        ToastCard.Background = error
            ? (dark ? Brush(0x35, 0x22, 0x1F) : Brush(0xFF, 0xF7, 0xF5))
            : (dark ? Brush(0x23, 0x33, 0x29) : Brush(0xF4, 0xF8, 0xF3));
        ToastCard.BorderBrush = error
            ? (dark ? Brush(0x8F, 0x4F, 0x49) : Brush(0xEC, 0xC9, 0xC4))
            : (dark ? Brush(0x52, 0x72, 0x57) : Brush(0xCB, 0xD7, 0xC9));
        ToastText.Foreground = error
            ? (dark ? Brush(0xF1, 0xB1, 0xAA) : Brush(0x8B, 0x42, 0x3A))
            : (dark ? Brush(0xC8, 0xDF, 0xC6) : Brush(0x3B, 0x55, 0x40));
        ToastText.Text = message;
        ToastCard.Visibility = Visibility.Visible;
        AnimateToast(show: true);
        _toastTimer ??= DispatcherQueue.CreateTimer();
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(3200);
        _toastTimer.Tick -= ToastTimer_Tick;
        _toastTimer.Tick += ToastTimer_Tick;
        _toastTimer.Start();
    }

    private void ToastTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        AnimateToast(show: false);
    }

    private FrameworkElement? _confirmAnchor;

    private Task<bool> ConfirmAsync(FrameworkElement? anchor, string message, string primaryText = "确定", bool danger = false)
    {
        var dark = DropRoot.ActualTheme == ElementTheme.Dark;
        static Microsoft.UI.Xaml.Media.SolidColorBrush Brush(byte r, byte g, byte b) =>
            new(Microsoft.UI.ColorHelper.FromArgb(255, r, g, b));
        _confirmAnchor = anchor;
        ConfirmMessage.Text = message;
        ConfirmMessageScroller.ChangeView(null, 0, null, true);
        ConfirmPrimaryButton.Content = primaryText;
        var primary = danger
            ? (dark ? Brush(0xE4, 0x87, 0x7B) : Brush(0xA9, 0x56, 0x4D))
            : (dark ? Brush(0xAF, 0xD0, 0xAD) : Brush(0x4F, 0x69, 0x55));
        ConfirmPrimaryButton.Background = primary;
        ConfirmPrimaryButton.BorderBrush = primary;
        ConfirmPrimaryButton.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Microsoft.UI.ColorHelper.FromArgb(255, dark ? (byte)0x17 : (byte)0xFF, dark ? (byte)0x20 : (byte)0xFD, dark ? (byte)0x19 : (byte)0xF9));
        ConfirmLayer.Visibility = Visibility.Visible;
        PositionConfirmPopover();
        AnimateConfirm(show: true);
        DispatcherQueue.TryEnqueue(() =>
        {
            PositionConfirmPopover();
            ConfirmCancelButton.Focus(FocusState.Programmatic);
        });
        _confirmCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return _confirmCompletion.Task;
    }

    private void PositionConfirmPopover()
    {
        const double width = 280, offset = 8, padding = 12, chromeHeight = 26 + 12 + 30;
        // Long messages (e.g. update notes) scroll inside the popover; cap them so the
        // action buttons always stay inside the window, then place by the real height.
        ConfirmMessageScroller.MaxHeight = Math.Max(60, Math.Min(320, RootGrid.ActualHeight - 2 * padding - chromeHeight));
        ConfirmPopover.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
        var estimatedHeight = Math.Max(120, ConfirmPopover.DesiredSize.Height);
        var left = Math.Max(padding, RootGrid.ActualWidth - width - 40);
        var top = 88.0;
        if (_confirmAnchor is { ActualWidth: > 0 } anchor)
        {
            try
            {
                var origin = anchor.TransformToVisual(RootGrid).TransformPoint(new Windows.Foundation.Point(0, 0));
                var right = origin.X + anchor.ActualWidth;
                var bottom = origin.Y + anchor.ActualHeight;
                var viewportWidth = RootGrid.ActualWidth;
                var viewportHeight = RootGrid.ActualHeight;
                var below = bottom + offset;
                top = below + estimatedHeight <= viewportHeight - padding
                    ? below
                    : Math.Max(padding, origin.Y - offset - estimatedHeight);
                left = Math.Min(Math.Max(padding, right - width), viewportWidth - width - padding);
                left = Math.Max(padding, left);
                top = Math.Min(top, Math.Max(padding, viewportHeight - estimatedHeight - padding));
            }
            catch (ArgumentException) { /* anchor lives in a popup; keep fallback position */ }
        }
        ConfirmPopover.Margin = new Thickness(left, top, 0, 0);
    }

    private void ConfirmPrimaryButton_Click(object sender, RoutedEventArgs args) => CompleteConfirm(true);

    private void ConfirmCancelButton_Click(object sender, RoutedEventArgs args) => CompleteConfirm(false);

    private void ConfirmLayer_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape) return;
        CompleteConfirm(false);
        args.Handled = true;
    }

    private void ConfirmLayer_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, ConfirmLayer)) return;
        CompleteConfirm(false);
        args.Handled = true;
    }

    private void CompleteConfirm(bool result)
    {
        AnimateConfirm(show: false);
        var completion = _confirmCompletion;
        _confirmCompletion = null;
        completion?.TrySetResult(result);
    }

    private static Microsoft.UI.Xaml.Media.Animation.DoubleAnimation Fade(double from, double to, int durationMs) =>
        new()
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut },
        };

    private void AnimateToast(bool show)
    {
        if (_settings.ReduceMotion)
        {
            if (!show) ToastCard.Visibility = Visibility.Collapsed;
            ToastCard.Opacity = 1;
            ToastShift.Y = 0;
            return;
        }
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var fade = Fade(show ? 0 : 1, show ? 1 : 0, 180);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, ToastCard);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var slide = Fade(show ? 8 : 0, show ? 0 : 8, 180);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, ToastShift);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "Y");
        storyboard.Children.Add(slide);
        if (!show) storyboard.Completed += (_, _) => { if (ToastCard.Opacity < 0.05) ToastCard.Visibility = Visibility.Collapsed; };
        storyboard.Begin();
    }

    private void AnimateConfirm(bool show)
    {
        if (_settings.ReduceMotion)
        {
            if (!show) ConfirmLayer.Visibility = Visibility.Collapsed;
            ConfirmLayer.Opacity = 1;
            return;
        }
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var fade = Fade(show ? 0 : 1, show ? 1 : 0, 160);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, ConfirmLayer);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        if (!show) storyboard.Completed += (_, _) => { if (ConfirmLayer.Opacity < 0.05) ConfirmLayer.Visibility = Visibility.Collapsed; };
        storyboard.Begin();
    }

    private Task ShowErrorAsync(string title, Exception error)
    {
        DiagnosticLog.Error(title, error);
        ShowToast(DiagnosticLog.Redact($"{title}：{error.Message}"), true);
        return Task.CompletedTask;
    }
}
