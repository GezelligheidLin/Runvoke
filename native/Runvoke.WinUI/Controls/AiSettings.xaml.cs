using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Runvoke.WinUI.Core;

namespace Runvoke.WinUI.Controls;

public sealed partial class AiSettings : UserControl
{
    private AiCatalog? _catalog;
    private readonly AiTransport _api = new();
    private AiService? _editing;
    private readonly List<string> _manualModels = [];
    // XAML assigns SelectedIndex before controls declared later are available.
    private bool _loading = true;
    private CancellationTokenSource? _job;
    internal Action? OpenChatRequested;
    public AiSettings()
    {
        try
        {
            InitializeComponent();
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
        if (ReferenceEquals(_catalog, catalog)) return;
        _catalog = catalog; ShowProfile(catalog.Services.FirstOrDefault());
    }
    private void ShowProfile(AiService? p)
    {
        _job?.Cancel(); _loading = true; _editing = p;
        Profiles.ItemsSource = _catalog!.Services.ToArray(); Profiles.SelectedItem = p;
        ServiceName.Text = p?.Name ?? string.Empty; Endpoint.Text = p?.BaseUrl ?? string.Empty; Secret.Password = string.Empty;
        Secret.PlaceholderText = p?.Credential.Length > 0 ? "已保存 ••••••••（留空沿用）" : "输入密钥，本机服务可留空";
        Protocol.SelectedIndex = (int)(p?.Protocol ?? AiProtocol.ChatCompletions);
        _manualModels.Clear(); _manualModels.AddRange(p?.Manual ?? []);
        ModelId.Text = string.Empty;
        var models = p?.Models.ToArray() ?? []; TestModel.ItemsSource = models; TestModel.SelectedIndex = models.Length == 0 ? -1 : 0;
        ThinkingModel.ItemsSource = models;
        ThinkingModel.SelectedIndex = models.Length == 0 ? -1 : 0;
        RefreshButton.IsEnabled = DeleteButton.IsEnabled = p != null; TestButton.IsEnabled = models.Length > 0; Feedback.Text = string.Empty; _loading = false;
        LoadThinkingEditor();
    }
    private void AddressChanged(object sender, TextChangedEventArgs args)
    {
        if (_loading || _editing == null) return;
        if (Endpoint.Text.Trim().TrimEnd('/') != _editing.BaseUrl) Secret.PlaceholderText = "更换地址后请重新输入密钥";
    }
    private void ProfileChanged(object sender, SelectionChangedEventArgs args) { if (!_loading && Profiles.SelectedItem is AiService p) ShowProfile(p); }
    private void AddService(object sender, RoutedEventArgs args) { ShowProfile(null); ServiceName.Focus(FocusState.Programmatic); }
    private async void SaveService(object sender, RoutedEventArgs args)
    {
        if (_catalog == null) return;
        try
        {
            var p = _catalog.Save(_editing?.Id, ServiceName.Text, Endpoint.Text, (AiProtocol)Protocol.SelectedIndex, Secret.Password, _manualModels);
            ShowProfile(p); await RunJob(p, test: false);
        }
        catch (Exception error) { Feedback.Text = AiTransport.Describe(error); }
    }
    private async void DeleteService(object sender, RoutedEventArgs args)
    {
        if (_editing is not { } p) return;
        var dialog = new ContentDialog { XamlRoot = XamlRoot, RequestedTheme = ActualTheme, Title = "删除 AI 服务？", Content = p.Name, PrimaryButtonText = "删除", CloseButtonText = "取消" };
        try { if (await dialog.ShowAsync() == ContentDialogResult.Primary) { _catalog!.Remove(p.Id); ShowProfile(_catalog.Services.FirstOrDefault()); } }
        catch (Exception error) { Feedback.Text = AiTransport.Describe(error); }
    }
    private async void RefreshModels(object sender, RoutedEventArgs args) { if (_editing != null) await RunJob(_editing, false); }
    private async void TestChat(object sender, RoutedEventArgs args) { if (_editing != null) await RunJob(_editing, true); }
    private async Task RunJob(AiService p, bool test)
    {
        _job?.Cancel(); using var stop = new CancellationTokenSource(); _job = stop;
        RefreshButton.IsEnabled = TestButton.IsEnabled = false;
        Feedback.Text = test ? "正在测试对话…" : "正在获取模型…";
        try
        {
            var key = _catalog!.Key(p);
            if (test && TestModel.SelectedItem is string model)
            {
                await foreach (var _ in _api.Stream(p, key, model, [new("user", "请只回复 OK。")], stop.Token)) { }
                if (!stop.IsCancellationRequested) Feedback.Text = "对话可用。";
            }
            else
            {
                var models = await _api.ModelsAsync(p, key, stop.Token);
                if (stop.IsCancellationRequested) return;
                _catalog.SetModels(p, models);
                _editing = _catalog.Services.First(s => s.Id == p.Id);
                var selected = TestModel.SelectedItem as string;
                TestModel.ItemsSource = _editing.Models.ToArray(); TestModel.SelectedItem = selected;
                if (TestModel.SelectedIndex < 0 && TestModel.Items.Count > 0) TestModel.SelectedIndex = 0;
                selected = ThinkingModel.SelectedItem as string;
                ThinkingModel.ItemsSource = _editing.Models.ToArray();
                ThinkingModel.SelectedItem = selected;
                if (ThinkingModel.SelectedIndex < 0 && ThinkingModel.Items.Count > 0) ThinkingModel.SelectedIndex = 0;
                LoadThinkingEditor();
                Feedback.Text = $"获取到 {models.Length} 个模型。";
            }
        }
        catch (Exception error) { if (!stop.IsCancellationRequested) Feedback.Text = AiTransport.Describe(error) + (test ? string.Empty : " 已保留已有模型，也可以手动添加。"); }

        finally { if (ReferenceEquals(_job, stop)) { _job = null; RefreshButton.IsEnabled = _editing != null; TestButton.IsEnabled = TestModel.SelectedItem != null; } }
    }

    private void AddModel(object sender, RoutedEventArgs args)
    {
        var model = ModelId.Text.Trim();
        if (model.Length == 0) { Feedback.Text = "请输入模型 ID。"; return; }
        if (_editing?.Discovered.Contains(model, StringComparer.Ordinal) == true)
        {
            ThinkingModel.SelectedItem = model;
            Feedback.Text = "这个模型已由服务自动发现。";
            return;
        }
        if (!_manualModels.Contains(model, StringComparer.Ordinal)) _manualModels.Add(model);
        var models = (_editing?.Models ?? []).Concat(_manualModels).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        ThinkingModel.ItemsSource = models;
        ThinkingModel.SelectedItem = model;
        TestModel.ItemsSource = models;
        TestModel.SelectedItem = model;
        ModelId.Text = string.Empty;
        Feedback.Text = _editing is null ? "请先保存服务，再保存该模型的思考设置。" : "模型已添加，点击“保存服务”后可配置思考强度。";
        UpdateThinkingEditorEnabled();
    }

    private void RemoveModel(object sender, RoutedEventArgs args)
    {
        if (ThinkingModel.SelectedItem is not string model || !_manualModels.Remove(model)) return;
        var models = (_editing?.Discovered ?? []).Concat(_manualModels).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        ThinkingModel.ItemsSource = models;
        ThinkingModel.SelectedIndex = models.Length == 0 ? -1 : 0;
        TestModel.ItemsSource = models;
        TestModel.SelectedIndex = models.Length == 0 ? -1 : 0;
        Feedback.Text = "已移除手动模型，点击“保存服务”使更改生效。";
        UpdateThinkingEditorEnabled();
    }

    private void ThinkingModelChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_loading) LoadThinkingEditor();
    }

    private void ProtocolChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_loading && ThinkingModel.SelectedItem is not null) LoadThinkingEditor();
    }

    private void EnableThinking_Click(object sender, RoutedEventArgs args) => UpdateThinkingEditorEnabled();

    private void LoadThinkingEditor()
    {
        var model = ThinkingModel.SelectedItem as string;
        var selectedProtocol = (AiProtocol)Protocol.SelectedIndex;
        var defaults = AiCatalog.DefaultThinking(selectedProtocol);
        var settings = model is null || _editing is null
            ? defaults
            : _catalog!.ThinkingFor(_editing, model) is { } saved &&
                selectedProtocol == _editing.Protocol
                    ? saved
                    : defaults with
                    {
                        Enabled = _catalog.ThinkingFor(_editing, model).Enabled,
                        Options = _catalog.ThinkingFor(_editing, model).Options,
                        SelectedValue = _catalog.ThinkingFor(_editing, model).SelectedValue,
                    };
        _loading = true;
        EnableThinking.IsChecked = settings.Enabled;
        ThinkingParameter.Text = settings.ParameterPath;
        ThinkingOptions.Text = string.Join(Environment.NewLine, settings.Options.Select(option => $"{option.Label}={option.Value}"));
        ThinkingAdditional.Text = string.Join(Environment.NewLine, settings.AdditionalParameters ?? []);
        _loading = false;
        UpdateThinkingEditorEnabled();
    }

    private void UpdateThinkingEditorEnabled()
    {
        var hasModel = ThinkingModel.SelectedItem is string;
        EnableThinking.IsEnabled = hasModel;
        ThinkingParameter.IsEnabled = hasModel && EnableThinking.IsChecked == true;
        ThinkingOptions.IsEnabled = hasModel && EnableThinking.IsChecked == true;
        ThinkingAdditional.IsEnabled = hasModel && EnableThinking.IsChecked == true;
        SaveThinkingButton.IsEnabled = hasModel && _editing?.Models.Contains(ThinkingModel.SelectedItem as string ?? string.Empty) == true;
        RemoveModelButton.IsEnabled = ThinkingModel.SelectedItem is string model && _manualModels.Contains(model, StringComparer.Ordinal);
    }

    private void SaveThinking(object sender, RoutedEventArgs args)
    {
        if (_editing is null || ThinkingModel.SelectedItem is not string model) return;
        try
        {
            var options = ThinkingOptions.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
                .Select(parts => parts.Length == 2 ? new AiThinkingOption(parts[0], parts[1]) : throw new AiException("每个选项请按“显示名=请求值”填写。"))
                .ToArray();
            _catalog!.SaveThinking(_editing, model, new AiThinkingSettings(
                EnableThinking.IsChecked == true,
                ThinkingParameter.Text.Trim(),
                options,
                _catalog.ThinkingFor(_editing, model).SelectedValue)
            {
                AdditionalParameters = ThinkingAdditional.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            });
            _editing = _catalog.Services.First(service => service.Id == _editing.Id);
            Feedback.Text = EnableThinking.IsChecked == true ? $"已保存 {model} 的思考强度选项。" : $"已关闭 {model} 的思考强度选择。";
        }
        catch (Exception error) { Feedback.Text = AiTransport.Describe(error); }
    }

    private void OpenChat(object sender, RoutedEventArgs args) => OpenChatRequested?.Invoke();
}
