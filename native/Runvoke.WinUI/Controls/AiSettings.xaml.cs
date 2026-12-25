using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI.Controls;

public sealed partial class AiSettings : UserControl
{
    private sealed class ThinkingRaw
    {
        public bool Enabled;
        public string Path = "";
        public string Options = "";
        public string Additional = "";

        public ThinkingRaw WithEnabled(bool enabled) => new() { Enabled = enabled, Path = Path, Options = Options, Additional = Additional };
        public ThinkingRaw WithPath(string path) => new() { Enabled = Enabled, Path = path, Options = Options, Additional = Additional };
        public ThinkingRaw WithOptions(string options) => new() { Enabled = Enabled, Path = Path, Options = options, Additional = Additional };
        public ThinkingRaw WithAdditional(string additional) => new() { Enabled = Enabled, Path = Path, Options = Options, Additional = additional };
    }

    private sealed class ServiceDraft
    {
        public Guid Key;
        public Guid? SavedId;
        public string Name = "";
        public string Url = "";
        public AiProtocol Protocol = AiProtocol.ChatCompletions;
        public string Password = "";
        public List<string> Manual = [];
        public List<string> Discovered = [];
        public Dictionary<string, ThinkingRaw> ThinkingEdits = new(StringComparer.Ordinal);
        public string? ExpandedModel;
        public HashSet<string> AdvancedOpen = new(StringComparer.Ordinal);
    }

    private sealed record ServicePreset(string Name, string Url, AiProtocol Protocol);

    private static readonly ServicePreset[] Presets =
    [
        new("DeepSeek", "https://api.deepseek.com", AiProtocol.ChatCompletions),
        new("OpenAI", "https://api.openai.com/v1", AiProtocol.ChatCompletions),
        new("Anthropic", "https://api.anthropic.com/v1", AiProtocol.Anthropic),
        new("Kimi", "https://api.moonshot.cn/v1", AiProtocol.ChatCompletions),
        new("智谱 GLM", "https://open.bigmodel.cn/api/paas/v4", AiProtocol.ChatCompletions),
        new("通义千问", "https://dashscope.aliyuncs.com/compatible-mode/v1", AiProtocol.ChatCompletions),
        new("Ollama", "http://127.0.0.1:11434/v1", AiProtocol.ChatCompletions),
    ];

    private AiCatalog? _catalog;
    private readonly AiTransport _api = new();
    private readonly Dictionary<Guid, ServiceDraft> _drafts = [];
    private readonly Dictionary<string, ModelRowItem> _rowViews = new(StringComparer.Ordinal);
    private ServiceDraft _current = new();
    private bool _loading = true;
    private bool _updatingRail;
    private bool _busy;
    private bool _saving;
    private bool _lastFeedbackError;
    private CancellationTokenSource? _job;

    internal Action? OpenChatRequested;

    public AiSettings()
    {
        try
        {
            InitializeComponent();
            ActualThemeChanged += (_, _) => ApplyFeedbackBrush();
            _loading = false;
        }
        catch (Exception error)
        {
            DiagnosticLog.Error("AI.Settings.Xaml", error);
            throw;
        }
    }

    internal void Initialize(AiCatalog catalog)
    {
        var firstTime = !ReferenceEquals(_catalog, catalog);
        _catalog = catalog;
        if (firstTime || !DraftExists(_current))
        {
            var initial = catalog.Services.FirstOrDefault(s => s.Id == catalog.SelectedService) ?? catalog.Services.FirstOrDefault();
            if (initial is not null) SelectDraft(initial.Id);
            else SelectDraft(Guid.Empty, forceNew: true);
        }
        else
        {
            RenderRail();
            UpdateChrome();
        }
    }

    private bool DraftExists(ServiceDraft draft) => draft.SavedId is null || _catalog?.Services.Any(s => s.Id == draft.SavedId) == true;

    private AiService? CurrentSaved() => _catalog?.Services.FirstOrDefault(s => s.Id == _current.SavedId);

    private void SelectDraft(Guid key, bool forceNew = false, bool captureCurrent = true)
    {
        if (captureCurrent) CaptureForm(_current);
        CancelJob();
        if (key == Guid.Empty)
        {
            if (forceNew || !_drafts.TryGetValue(Guid.Empty, out _))
                _drafts[Guid.Empty] = new ServiceDraft { Key = Guid.Empty };
            _current = _drafts[Guid.Empty];
        }
        else
        {
            var service = _catalog!.Services.FirstOrDefault(s => s.Id == key);
            if (service is null) return;
            if (!_drafts.TryGetValue(key, out var draft)) _drafts[key] = draft = CreateDraft(service);
            _current = draft;
        }
        LoadForm();
        RenderModelList();
        RenderRail();
        UpdateChrome();
        ShowFeedback("所有修改将在点击「保存服务」后统一生效。", isError: false);
    }

    private static ServiceDraft CreateDraft(AiService service) => new()
    {
        Key = service.Id,
        SavedId = service.Id,
        Name = service.Name,
        Url = service.BaseUrl,
        Protocol = service.Protocol,
        Manual = [.. service.Manual],
        Discovered = [.. service.Discovered],
    };

    private void CaptureForm(ServiceDraft draft)
    {
        draft.Name = ServiceName.Text;
        draft.Url = Endpoint.Text;
        draft.Protocol = (AiProtocol)Math.Max(0, Protocol.SelectedIndex);
        draft.Password = Secret.Password;
    }

    private void LoadForm()
    {
        _loading = true;
        ServiceName.Text = _current.Name;
        Endpoint.Text = _current.Url;
        Secret.Password = _current.Password;
        Protocol.SelectedIndex = (int)_current.Protocol;
        PresetComboBox.SelectedIndex = 0;
        Secret.PlaceholderText = CurrentSaved() is { Credential.Length: > 0 }
            ? "已保存 ••••••••（留空则沿用原密钥）"
            : "输入 API Key，本机服务可留空";
        _loading = false;
    }

    private void RenderRail()
    {
        if (_catalog is null) return;
        var items = new List<ServiceRailItem>();
        foreach (var service in _catalog.Services)
        {
            var draft = service.Id == _current.SavedId ? _current : _drafts.TryGetValue(service.Id, out var d) ? d : null;
            var dirty = draft is not null && IsDirty(draft, service);
            var name = draft is not null && !string.IsNullOrWhiteSpace(draft.Name.Trim()) ? draft.Name.Trim() : service.Name;
            items.Add(new ServiceRailItem
            {
                Key = service.Id,
                Name = name,
                Subtitle = dirty ? $"{service.Label} · 未保存" : service.Label,
                IsSelected = _current.SavedId == service.Id,
                IsDirty = dirty,
            });
        }
        if (_drafts.TryGetValue(Guid.Empty, out var newDraft) && (_current.SavedId is null || IsDirty(newDraft, null)))
        {
            var selected = ReferenceEquals(newDraft, _current);
            items.Add(new ServiceRailItem
            {
                Key = Guid.Empty,
                Name = string.IsNullOrWhiteSpace(newDraft.Name) ? "新服务" : newDraft.Name.Trim(),
                Subtitle = $"{(newDraft.Protocol switch { AiProtocol.ChatCompletions => "Chat Completions", AiProtocol.Responses => "Responses", _ => "Anthropic" })} · 未保存",
                IsSelected = selected,
                IsDirty = IsDirty(newDraft, null),
            });
        }
        _updatingRail = true;
        ServiceListItems.ItemsSource = items;
        _updatingRail = false;
    }

    private void ServiceRail_Checked(object sender, RoutedEventArgs args)
    {
        if (_loading || _updatingRail || sender is not RadioButton { DataContext: ServiceRailItem item }) return;
        if (_current.SavedId == (item.Key == Guid.Empty ? null : item.Key)) return;
        SelectDraft(item.Key);
        ShowFeedback("已切换服务商；之前未保存的修改已暂存在草稿中。", isError: false);
    }

    private void AddService(object sender, RoutedEventArgs args)
    {
        if (_current.SavedId is null || _drafts.TryGetValue(Guid.Empty, out var pending) && IsDirty(pending, null))
        {
            if (_current.SavedId is not null) SelectDraft(Guid.Empty);
            ShowFeedback("当前有未保存的新服务草稿，请先保存或放弃更改后再添加其他服务。", isError: false);
        }
        else
        {
            SelectDraft(Guid.Empty, forceNew: true);
            ShowFeedback("选择快速模板可自动填入地址与接口类型，填好 API Key 后点击底部「保存服务」。", isError: false);
        }
        ServiceName.Focus(FocusState.Programmatic);
    }

    private bool IsDirty(ServiceDraft draft, AiService? saved)
    {
        if (saved is null)
            return !string.IsNullOrWhiteSpace(draft.Name) || !string.IsNullOrWhiteSpace(draft.Url) ||
                !string.IsNullOrWhiteSpace(draft.Password) || draft.Manual.Count > 0 || draft.Discovered.Count > 0 || draft.ThinkingEdits.Count > 0;
        if (!string.Equals(draft.Name.Trim(), saved.Name, StringComparison.Ordinal) ||
            !string.Equals(draft.Url.Trim(), saved.BaseUrl, StringComparison.Ordinal) ||
            draft.Protocol != saved.Protocol || draft.Password.Length > 0) return true;
        if (!draft.Manual.ToHashSet(StringComparer.Ordinal).SetEquals(saved.Manual)) return true;
        if (!draft.Discovered.ToHashSet(StringComparer.Ordinal).SetEquals(saved.Discovered)) return true;
        foreach (var pair in draft.ThinkingEdits)
        {
            var baseline = BaselineThinking(saved, pair.Key, draft.Protocol);
            if (!RawEquals(pair.Value, baseline)) return true;
        }
        return false;
    }

    private void UpdateChrome()
    {
        var saved = CurrentSaved();
        var title = ServiceName.Text.Trim();
        ServiceTitle.Text = string.IsNullOrEmpty(title) ? (saved is null ? "新服务" : saved.Name) : title;
        ServiceSubtitle.Text = saved is null
            ? "尚未保存 · 保存后可在 AI 对话中使用"
            : $"{saved.Label} · 共 {AllModels().Count} 个模型";
        var dirty = IsDirty(_current, saved);
        DirtyBadge.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        RevertButton.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.Visibility = saved is not null ? Visibility.Visible : Visibility.Collapsed;
        SecretNote.Text = saved is { Credential.Length: > 0 } && string.Equals(Endpoint.Text.Trim().TrimEnd('/'), saved.BaseUrl, StringComparison.Ordinal)
            ? "密钥已保存在本机凭据管理器；留空沿用原密钥，更换地址需重新输入。"
            : saved is { Credential.Length: > 0 }
                ? "服务地址已更改，请重新输入新地址对应的 API Key。"
                : "密钥仅保存在 Windows 当前用户凭据管理器中，不会写入配置文件。";
        RenderRail();
    }

    private void FormField_Changed(object sender, RoutedEventArgs args)
    {
        if (_loading) return;
        CaptureForm(_current);
        UpdateChrome();
    }

    private void EndpointChanged(object sender, TextChangedEventArgs args)
    {
        if (_loading) return;
        CaptureForm(_current);
        UpdateChrome();
    }

    private void ProtocolChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loading) return;
        CaptureForm(_current);
        RenderModelList();
        UpdateChrome();
    }

    private void PresetChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_loading || PresetComboBox.SelectedIndex <= 0 || PresetComboBox.SelectedIndex > Presets.Length) return;
        var preset = Presets[PresetComboBox.SelectedIndex - 1];
        _loading = true;
        if (string.IsNullOrWhiteSpace(ServiceName.Text) || Presets.Any(p => p.Name == ServiceName.Text.Trim())) ServiceName.Text = preset.Name;
        Endpoint.Text = preset.Url;
        Protocol.SelectedIndex = (int)preset.Protocol;
        PresetComboBox.SelectedIndex = 0;
        _loading = false;
        CaptureForm(_current);
        RenderModelList();
        UpdateChrome();
        ShowFeedback($"已填入 {preset.Name} 的服务地址与接口类型，输入 API Key 后点击「获取模型」或「保存服务」。", isError: false);
    }

    private void RevertChanges(object sender, RoutedEventArgs args)
    {
        var wasNew = _current.SavedId is null;
        var previousId = _current.SavedId;
        _drafts.Remove(_current.Key);
        SelectDraft(previousId ?? Guid.Empty, forceNew: wasNew, captureCurrent: false);
        ShowFeedback("已放弃未保存的更改，恢复为上次保存的配置。", isError: false);
    }

    private List<string> AllModels() => _current.Manual.Concat(_current.Discovered).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToList();

    private void RenderModelList()
    {
        var models = AllModels();
        _rowViews.Clear();
        var rows = new List<ModelRowItem>();
        for (var i = 0; i < models.Count; i++)
        {
            var model = models[i];
            var raw = GetRaw(_current, CurrentSaved(), model);
            var row = new ModelRowItem { Model = model };
            ApplyRawToRow(row, raw, isLast: i == models.Count - 1, expanded: _current.ExpandedModel == model, advanced: _current.AdvancedOpen.Contains(model));
            _rowViews[model] = row;
            rows.Add(row);
        }
        ModelListItems.ItemsSource = rows;
        ModelEmptyText.Visibility = models.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModelCountText.Text = models.Count == 0 ? "" : $"共 {models.Count} 个";
        UpdateChrome();
    }

    private void ApplyRawToRow(ModelRowItem row, ThinkingRaw raw, bool isLast, bool expanded, bool advanced, bool refreshText = true)
    {
        var saved = CurrentSaved();
        var protocol = (AiProtocol)Protocol.SelectedIndex;
        var selectedValue = saved is not null ? _catalog!.ThinkingFor(saved, row.Model).SelectedValue : AiCatalog.DefaultThinking(protocol).SelectedValue;
        string label;
        try
        {
            var settings = BuildSettings(raw, selectedValue, fallbackOptions: true, protocol);
            var current = settings.Options.FirstOrDefault(o => o.Value == settings.SelectedValue) ?? settings.Options.FirstOrDefault();
            label = current is not null ? $"思考 · {current.Label}" : "思考已开启";
        }
        catch (AiException) { label = "思考已开启"; }

        row.SetThinking(raw.Enabled, label, refreshText ? (raw.Options, raw.Path, raw.Additional) : ((string, string, string)?)null);
        row.SetExpansion(expanded, advanced, isLast);
    }

    private ThinkingRaw GetRaw(ServiceDraft draft, AiService? saved, string model) =>
        draft.ThinkingEdits.TryGetValue(model, out var edited) ? edited : BaselineThinking(saved, model, draft.Protocol);

    private ThinkingRaw BaselineThinking(AiService? saved, string model, AiProtocol draftProtocol)
    {
        if (saved is not null)
        {
            var configured = _catalog!.ThinkingFor(saved, model);
            var effective = draftProtocol == saved.Protocol
                ? configured
                : AiCatalog.DefaultThinking(draftProtocol) with { Enabled = configured.Enabled, Options = configured.Options, SelectedValue = configured.SelectedValue };
            return ToRaw(effective);
        }
        return ToRaw(AiCatalog.DefaultThinking(draftProtocol));
    }

    private static ThinkingRaw ToRaw(AiThinkingSettings settings) => new()
    {
        Enabled = settings.Enabled,
        Path = settings.ParameterPath,
        Options = string.Join("\n", settings.Options.Select(o => $"{o.Label}={o.Value}")),
        Additional = string.Join("\n", (settings.AdditionalParameters ?? []).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim())),
    };

    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool RawEquals(ThinkingRaw a, ThinkingRaw b) =>
        a.Enabled == b.Enabled && a.Path.Trim() == b.Path.Trim() &&
        Lines(a.Options).SequenceEqual(Lines(b.Options), StringComparer.Ordinal) &&
        Lines(a.Additional).SequenceEqual(Lines(b.Additional), StringComparer.Ordinal);

    private AiThinkingSettings BuildSettings(ThinkingRaw raw, string? selectedValue, bool fallbackOptions = false, AiProtocol? protocol = null)
    {
        var optionLines = Lines(raw.Options);
        var options = optionLines.Length == 0 && fallbackOptions
            ? AiCatalog.DefaultThinking(protocol ?? (AiProtocol)Protocol.SelectedIndex).Options
            : optionLines
                .Select(line =>
                {
                    var parts = line.Split('=', 2, StringSplitOptions.TrimEntries);
                    if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0) throw new AiException("思考等级请按“显示名=请求值”每行填写一项。");
                    return new AiThinkingOption(parts[0], parts[1]);
                }).ToArray();
        return new AiThinkingSettings(raw.Enabled, raw.Path.Trim(), options, selectedValue)
        {
            AdditionalParameters = Lines(raw.Additional),
        };
    }

    private void StoreEditorField(string model, Func<ThinkingRaw, ThinkingRaw> update)
    {
        var currentRaw = GetRaw(_current, CurrentSaved(), model);
        _current.ThinkingEdits[model] = update(currentRaw);
        if (_rowViews.TryGetValue(model, out var row)) RefreshSingleRow(row);
        UpdateChrome();
    }

    private void RefreshSingleRow(ModelRowItem row, bool refreshText = false)
    {
        var models = AllModels();
        ApplyRawToRow(row, GetRaw(_current, CurrentSaved(), row.Model), isLast: models.LastOrDefault() == row.Model,
            expanded: _current.ExpandedModel == row.Model, advanced: _current.AdvancedOpen.Contains(row.Model), refreshText: refreshText);
    }

    private void ThinkingEnabled_Changed(object sender, RoutedEventArgs args)
    {
        if (sender is CheckBox { Tag: string model, IsChecked: { } enabled })
            StoreEditorField(model, raw => raw.WithEnabled(enabled));
    }

    private void ThinkingOptions_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox { Tag: string model, Text: var text }) StoreEditorField(model, raw => raw.WithOptions(text));
    }

    private void ThinkingPath_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox { Tag: string model, Text: var text }) StoreEditorField(model, raw => raw.WithPath(text));
    }

    private void ThinkingAdditional_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (sender is TextBox { Tag: string model, Text: var text }) StoreEditorField(model, raw => raw.WithAdditional(text));
    }

    private void ResetThinking_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string model } || !_rowViews.TryGetValue(model, out var row)) return;
        _current.ThinkingEdits.Remove(model);
        RefreshSingleRow(row, refreshText: true);
        UpdateChrome();
        ShowFeedback($"已将 {model} 的思考参数恢复为默认。", isError: false);
    }

    private void ModelThinkingToggle_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string model }) return;
        _current.ExpandedModel = _current.ExpandedModel == model ? null : model;
        foreach (var pair in _rowViews) RefreshSingleRow(pair.Value);
    }

    private void ThinkingAdvanced_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string model } || !_rowViews.TryGetValue(model, out var row)) return;
        if (!_current.AdvancedOpen.Remove(model)) _current.AdvancedOpen.Add(model);
        RefreshSingleRow(row);
    }

    private void ModelId_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        AddModelsFromInput();
    }

    private void AddModels(object sender, RoutedEventArgs args) => AddModelsFromInput();

    private void AddModelsFromInput()
    {
        var tokens = ModelId.Text.Split([',', '，', ';', '；', '\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (tokens.Length == 0)
        {
            ShowFeedback("请输入要添加的模型 ID，例如 gpt-4o。", isError: true);
            ModelId.Focus(FocusState.Programmatic);
            return;
        }
        var added = 0;
        foreach (var model in tokens)
        {
            if (_current.Manual.Contains(model, StringComparer.Ordinal) || _current.Discovered.Contains(model, StringComparer.Ordinal)) continue;
            _current.Manual.Add(model);
            added++;
        }
        ModelId.Text = string.Empty;
        RenderModelList();
        ShowFeedback(added > 0 ? $"已加入 {added} 个模型，点击底部「保存服务」后生效。" : "输入的模型已经在列表中。", isError: false);
    }

    private void ModelRemove_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string model }) return;
        _current.Manual.Remove(model);
        _current.Discovered.Remove(model);
        _current.ThinkingEdits.Remove(model);
        if (_current.ExpandedModel == model) _current.ExpandedModel = null;
        RenderModelList();
        ShowFeedback($"已从列表移除 {model}，点击「保存服务」后生效。", isError: false);
    }

    private async void RefreshModels(object sender, RoutedEventArgs args) => await FetchModelsAsync(autoPersist: false);

    private async Task FetchModelsAsync(bool autoPersist)
    {
        if (_catalog is null || _busy) return;
        var draft = _current;
        AiService profile;
        string key;
        try
        {
            (profile, key) = BuildDraftConnection();
        }
        catch (Exception error)
        {
            ShowFeedback(AiTransport.Describe(error), isError: true);
            return;
        }

        CancelJob();
        SetBusy(true);
        ShowFeedback("正在获取模型列表…", isError: false);
        var stop = new CancellationTokenSource();
        _job = stop;
        try
        {
            var models = await _api.ModelsAsync(profile, key, stop.Token);
            if (!ReferenceEquals(_current, draft) || stop.IsCancellationRequested) return;
            draft.Discovered = models.Where(m => !draft.Manual.Contains(m, StringComparer.Ordinal)).ToList();
            if (autoPersist && CurrentSaved() is { } freshSaved)
            {
                _catalog.UpdateModelsAndThinking(freshSaved, draft.Discovered.ToArray(), new Dictionary<string, AiThinkingSettings>());
                var savedId = freshSaved.Id;
                RefreshSavedDraftFromCatalog(draft, savedId);
                LoadForm();
                RenderModelList();
                ShowFeedback($"已保存服务并获取到 {models.Length} 个模型。", isError: false);
                return;
            }
            RenderModelList();
            ShowFeedback($"获取到 {models.Length} 个模型，点击「保存服务」后正式生效。", isError: false);
        }
        catch (Exception error)
        {
            if (!ReferenceEquals(_current, draft) || stop.IsCancellationRequested) return;
            ShowFeedback(AiTransport.Describe(error) + (draft.Manual.Count + draft.Discovered.Count == 0 ? " 也可以手动添加模型 ID。" : " 已保留列表中的模型。"), isError: true);
        }
        finally
        {
            if (ReferenceEquals(_job, stop)) { _job = null; SetBusy(false); }
            stop.Dispose();
        }
    }

    private void RefreshSavedDraftFromCatalog(ServiceDraft draft, Guid savedId)
    {
        var oldKey = draft.Key;
        var fresh = _catalog!.Services.First(s => s.Id == savedId);
        draft.Key = fresh.Id;
        draft.SavedId = fresh.Id;
        draft.Name = fresh.Name;
        draft.Url = fresh.BaseUrl;
        draft.Protocol = fresh.Protocol;
        draft.Password = "";
        draft.Manual = [.. fresh.Manual];
        draft.Discovered = [.. fresh.Discovered];
        draft.ThinkingEdits.Clear();
        _drafts.Remove(oldKey);
        _drafts[fresh.Id] = draft;
    }

    private void CancelJob()
    {
        var previous = _job;
        _job = null;
        if (previous is null) return;
        try { previous.Cancel(); } catch (ObjectDisposedException) { }
        previous.Dispose();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
    }

    private void ShowFeedback(string text, bool isError)
    {
        _lastFeedbackError = isError;
        Feedback.Text = text;
        ApplyFeedbackBrush();
    }

    private void ApplyFeedbackBrush()
    {
        var theme = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        var key = _lastFeedbackError ? "RunvokeDangerBrush" : "RunvokeMutedBrush";
        if (Application.Current.Resources.ThemeDictionaries.TryGetValue(theme, out var dictObj) && dictObj is ResourceDictionary dict &&
            dict.TryGetValue(key, out var brushObj) && brushObj is SolidColorBrush brush)
            Feedback.Foreground = brush;
    }

    private (AiService Profile, string Key) BuildDraftConnection()
    {
        if (_catalog is null) throw new AiException("配置尚未就绪，请稍后再试。");
        var url = AiCatalog.Normalize(Endpoint.Text);
        var protocol = (AiProtocol)Protocol.SelectedIndex;
        var saved = CurrentSaved();
        string key;
        if (!string.IsNullOrWhiteSpace(Secret.Password)) key = Secret.Password.Trim();
        else if (saved is { Credential.Length: > 0 } && saved.BaseUrl == url) key = _catalog.Key(saved);
        else key = string.Empty;
        return (new AiService(saved?.Id ?? Guid.NewGuid(), string.IsNullOrWhiteSpace(ServiceName.Text) ? "测试服务" : ServiceName.Text.Trim(), url, protocol, "", [], []), key);
    }

    private async void ModelTest_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string model } || _catalog is null || _busy) return;
        AiService profile;
        string key;
        try
        {
            (profile, key) = BuildDraftConnection();
        }
        catch (Exception error)
        {
            ShowFeedback(AiTransport.Describe(error), isError: true);
            return;
        }
        CancelJob();
        SetBusy(true);
        ShowFeedback($"正在测试模型 {model} …", isError: false);
        var stop = new CancellationTokenSource();
        _job = stop;
        try
        {
            await foreach (var _ in _api.Stream(profile, key, model, [new("user", "请只回复 OK。")], stop.Token)) { }
            if (!stop.IsCancellationRequested) ShowFeedback($"模型 {model} 测试通过，可以正常对话。", isError: false);
        }
        catch (Exception error)
        {
            if (!stop.IsCancellationRequested) ShowFeedback($"{model} 测试失败：{AiTransport.Describe(error)}", isError: true);
        }
        finally
        {
            if (ReferenceEquals(_job, stop)) { _job = null; SetBusy(false); }
            stop.Dispose();
        }
    }

    private async void SaveService(object sender, RoutedEventArgs args) => await SaveServiceAsync();

    private async Task SaveServiceAsync()
    {
        if (_catalog is null || _busy || _saving) return;
        CaptureForm(_current);
        var draft = _current;
        var wasNew = draft.SavedId is null || CurrentSaved() is null;
        try
        {
            var savedForBaseline = CurrentSaved();
            var protocol = (AiProtocol)Protocol.SelectedIndex;
            var thinkingUpdates = new Dictionary<string, AiThinkingSettings>(StringComparer.Ordinal);
            var listModels = AllModels();
            foreach (var pair in draft.ThinkingEdits)
            {
                if (!listModels.Contains(pair.Key, StringComparer.Ordinal)) continue;
                var baseline = BaselineThinking(savedForBaseline, pair.Key, protocol);
                if (RawEquals(pair.Value, baseline)) continue;
                var selectedValue = savedForBaseline is not null ? _catalog.ThinkingFor(savedForBaseline, pair.Key).SelectedValue : AiCatalog.DefaultThinking(protocol).SelectedValue;
                var settings = BuildSettings(pair.Value, selectedValue, fallbackOptions: true, protocol);
                AiCatalog.ValidateThinking(settings);
                thinkingUpdates[pair.Key] = settings;
            }

            _saving = true;
            SaveButton.IsEnabled = false;
            ShowFeedback("正在保存服务…", isError: false);
            var saved = _catalog.Save(_current.SavedId, draft.Name, draft.Url, protocol, draft.Password, draft.Manual);
            _catalog.UpdateModelsAndThinking(saved, draft.Discovered.ToArray(), thinkingUpdates);
            _drafts.Remove(draft.Key);
            var freshDraft = CreateDraft(_catalog.Services.First(s => s.Id == saved.Id));
            freshDraft.ExpandedModel = _current.ExpandedModel;
            freshDraft.AdvancedOpen = [.. _current.AdvancedOpen];
            _drafts[freshDraft.Key] = freshDraft;
            _current = freshDraft;
            LoadForm();
            RenderModelList();
            ShowFeedback($"已保存「{saved.Name}」的服务信息、模型列表和思考强度设置。", isError: false);
            if (wasNew && AllModels().Count == 0) await FetchModelsAsync(autoPersist: true);
        }
        catch (Exception error)
        {
            ShowFeedback(AiTransport.Describe(error), isError: true);
        }
        finally
        {
            _saving = false;
            if (!_busy) SaveButton.IsEnabled = true;
        }
    }

    private async void DeleteService(object sender, RoutedEventArgs args)
    {
        if (_catalog is null || CurrentSaved() is not { } service) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = "删除 AI 服务？",
            Tag = "设置 / AI 服务",
            Content = $"确定删除「{service.Name}」吗？将同时移除本机保存的 API Key。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        try
        {
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            _catalog.Remove(service.Id);
            _drafts.Remove(service.Id);
            var next = _catalog.Services.FirstOrDefault();
            if (next is not null) SelectDraft(next.Id, captureCurrent: false);
            else SelectDraft(Guid.Empty, forceNew: true, captureCurrent: false);
            ShowFeedback("已删除该服务及其本机密钥。", isError: false);
        }
        catch (Exception error)
        {
            ShowFeedback(AiTransport.Describe(error), isError: true);
        }
    }

    private async void Root_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.S) return;
        var controlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control);
        if (!controlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
        args.Handled = true;
        await SaveServiceAsync();
    }

    private void OpenChat(object sender, RoutedEventArgs args) => OpenChatRequested?.Invoke();
}

public sealed class ServiceRailItem
{
    public Guid Key { get; set; }
    public string Name { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public bool IsSelected { get; set; }
    public bool IsDirty { get; set; }
    public Visibility DirtyDotVisibility => IsDirty ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class ModelRowItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private string _badgeText = "思考设置";
    private Visibility _thinkingOnVisibility = Visibility.Collapsed;
    private Visibility _thinkingOffVisibility = Visibility.Visible;
    private Visibility _editorVisibility = Visibility.Collapsed;
    private bool _thinkingEnabled;
    private string _optionsText = "";
    private string _pathText = "";
    private string _additionalText = "";
    private Visibility _advancedVisibility = Visibility.Collapsed;
    private string _advancedGlyph = "\uE76C";

    public string Model { get; set; } = "";
    public string BadgeText => _badgeText;
    public Visibility ThinkingOnVisibility => _thinkingOnVisibility;
    public Visibility ThinkingOffVisibility => _thinkingOffVisibility;
    public Visibility EditorVisibility => _editorVisibility;
    public bool ThinkingEnabled => _thinkingEnabled;
    public bool InputsEnabled => _thinkingEnabled;
    public string OptionsText => _optionsText;
    public string PathText => _pathText;
    public string AdditionalText => _additionalText;
    public Visibility AdvancedVisibility => _advancedVisibility;
    public string AdvancedGlyph => _advancedGlyph;
    public Visibility DividerVisibility { get; private set; } = Visibility.Visible;
    public string ThinkingAutomationName => $"配置模型 {Model} 的思考强度";
    public string TestAutomationName => $"测试模型 {Model}";
    public string RemoveAutomationName => $"移除模型 {Model}";

    public void SetThinking(bool enabled, string badgeText, (string Options, string Path, string Additional)? values)
    {
        _thinkingEnabled = enabled;
        _thinkingOnVisibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        _thinkingOffVisibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        _badgeText = enabled ? badgeText : "思考设置";
        Notify(nameof(ThinkingEnabled));
        Notify(nameof(InputsEnabled));
        Notify(nameof(ThinkingOnVisibility));
        Notify(nameof(ThinkingOffVisibility));
        Notify(nameof(BadgeText));
        Notify(nameof(ThinkingAutomationName));
        if (values is not { } text) return;
        _optionsText = text.Options;
        _pathText = text.Path;
        _additionalText = text.Additional;
        Notify(nameof(OptionsText));
        Notify(nameof(PathText));
        Notify(nameof(AdditionalText));
    }

    public void SetExpansion(bool expanded, bool advanced, bool isLast)
    {
        _editorVisibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _advancedVisibility = advanced ? Visibility.Visible : Visibility.Collapsed;
        _advancedGlyph = advanced ? "\uE70D" : "\uE76C";
        DividerVisibility = isLast ? Visibility.Collapsed : Visibility.Visible;
        Notify(nameof(EditorVisibility));
        Notify(nameof(AdvancedVisibility));
        Notify(nameof(AdvancedGlyph));
        Notify(nameof(DividerVisibility));
    }
}
