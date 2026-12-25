using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace Runvoke.WinUI.Core;

internal enum AiProtocol { ChatCompletions, Responses, Anthropic }

internal sealed record AiThinkingOption(string Label, string Value);

internal sealed record AiThinkingSettings(bool Enabled, string ParameterPath, AiThinkingOption[] Options, string? SelectedValue)
{
    public string[] AdditionalParameters { get; init; } = [];
}

internal sealed record AiService(Guid Id, string Name, string BaseUrl, AiProtocol Protocol, string Credential, string[] Manual, string[] Discovered)
{
    public Dictionary<string, AiThinkingSettings> Thinking { get; init; } = new(StringComparer.Ordinal);
    [JsonIgnore] public IEnumerable<string> Models => Manual.Concat(Discovered).Distinct(StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore] public string Label => Protocol switch { AiProtocol.ChatCompletions => "Chat Completions", AiProtocol.Responses => "Responses", _ => "Anthropic" };
    public override string ToString() => Name;
}

internal sealed record AiConfiguration(List<AiService> Services, Guid? SelectedService = null, string? SelectedModel = null);

internal sealed class AiCatalog
{
    private readonly string _path;
    private AiConfiguration _data;
    private readonly IAiCredentials _keys;
    public event Action? Changed;
    public IReadOnlyList<AiService> Services => _data.Services;
    public Guid? SelectedService => _data.SelectedService;
    public string? SelectedModel => _data.SelectedModel;
    internal AiToolTimings ToolTimings { get; }

    public AiCatalog(string path, IAiCredentials keys)
    {
        _path = path;
        _keys = keys;
        ToolTimings = new(Path.ChangeExtension(path, ".tool-times.json"));
        _data = File.Exists(path) ? JsonSerializer.Deserialize<AiConfiguration>(File.ReadAllText(path)) ?? throw new InvalidDataException() : new([]);
        if (_data.Services == null || _data.Services.Any(s => s == null || s.Manual == null || s.Discovered == null || !Enum.IsDefined(s.Protocol) || Normalize(s.BaseUrl) != s.BaseUrl)) throw new InvalidDataException();
    }

    public static string Normalize(string value)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new AiException("请输入 HTTPS Base URL，本机回环地址也可使用 HTTP。地址中不能包含密钥、查询参数或片段。");
        return uri.AbsoluteUri.TrimEnd('/');
    }

    public AiService Save(Guid? id, string name, string url, AiProtocol protocol, string password, IEnumerable<string> manual)
    {
        url = Normalize(url);
        if (string.IsNullOrWhiteSpace(name)) throw new AiException("请输入服务名称。");
        var old = Services.FirstOrDefault(s => s.Id == id);
        var sameAddress = old?.BaseUrl == url;
        if (!sameAddress && !url.StartsWith("http://", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(password)) throw new AiException("请为这个地址输入 API Key。");
        if (password.Any(char.IsControl)) throw new AiException("API Key 不能包含换行或控制字符。");
        var fresh = !string.IsNullOrWhiteSpace(password);
        var key = fresh ? Guid.NewGuid().ToString("N") : sameAddress ? old!.Credential : string.Empty;
        var manualModels = manual.Select(m => m.Trim()).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var discoveredModels = sameAddress && old!.Protocol == protocol ? old.Discovered : [];
        var thinking = sameAddress && old!.Thinking is not null
            ? new Dictionary<string, AiThinkingSettings>(old.Thinking, StringComparer.Ordinal)
            : new Dictionary<string, AiThinkingSettings>(StringComparer.Ordinal);
        if (sameAddress && old!.Protocol != protocol)
        {
            var defaultPath = DefaultThinking(protocol).ParameterPath;
            thinking = thinking.ToDictionary(pair => pair.Key, pair => pair.Value with { ParameterPath = defaultPath }, StringComparer.Ordinal);
        }
        var profile = new AiService(sameAddress ? old!.Id : Guid.NewGuid(), name.Trim(), url, protocol, key, manualModels, discoveredModels)
        {
            Thinking = thinking,
        };
        var profiles = Services.ToList();
        if (old == null) profiles.Add(profile); else profiles[profiles.IndexOf(old)] = profile;
        if (fresh) _keys.Write(key, password.Trim());
        try { Persist(_data with { Services = profiles }); }
        catch { if (fresh) _keys.Delete(key); throw; }
        if (old is not null && old.Credential != key) _keys.Delete(old.Credential);
        Changed?.Invoke();
        return profile;
    }

    public void Remove(Guid id)
    {
        var old = Services.First(s => s.Id == id);
        Persist(_data with { Services = Services.Where(s => s.Id != id).ToList() });
        _keys.Delete(old.Credential);
        Changed?.Invoke();
    }

    public string Key(AiService profile) => profile.Credential.Length == 0 ? string.Empty : _keys.Read(profile.Credential);

    public static AiThinkingSettings DefaultThinking(AiProtocol protocol) => protocol == AiProtocol.Anthropic
        ? new AiThinkingSettings(false, "output_config.effort", [new("低", "low"), new("中", "medium"), new("高", "high"), new("最大", "max")], "medium")
            { AdditionalParameters = ["thinking.type=\"adaptive\""] }
        : new(false, protocol == AiProtocol.Responses ? "reasoning.effort" : "reasoning_effort",
            [new("最小", "minimal"), new("低", "low"), new("中", "medium"), new("高", "high"), new("极高", "xhigh"), new("最大", "max")], "medium");

    public AiThinkingSettings ThinkingFor(AiService service, string model) =>
        service.Thinking is not null && service.Thinking.TryGetValue(model, out var setting) ? setting : DefaultThinking(service.Protocol);

    public void SaveThinking(AiService service, string model, AiThinkingSettings setting)
    {
        if (string.IsNullOrWhiteSpace(model) || !Services.Any(item => item.Id == service.Id && item.Models.Contains(model)))
            throw new AiException("请先保存服务和模型。");
        var saved = ValidateThinking(setting);
        Persist(_data with { Services = Services.Select(item => item.Id == service.Id
            ? item with { Thinking = new Dictionary<string, AiThinkingSettings>(item.Thinking ?? new(StringComparer.Ordinal), StringComparer.Ordinal) { [model] = saved } }
            : item).ToList() });
        Changed?.Invoke();
    }

    internal static AiThinkingSettings ValidateThinking(AiThinkingSettings setting)
    {
        var additionalParameters = setting.AdditionalParameters ?? [];
        if (!Regex.IsMatch(setting.ParameterPath, @"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*){0,5}$"))
            throw new AiException("请求字段路径格式无效。");
        if (setting.Options.Length is < 1 or > 12 || setting.Options.Any(option => string.IsNullOrWhiteSpace(option.Label) || option.Label.Length > 24 || string.IsNullOrWhiteSpace(option.Value) || option.Value.Length > 40 || option.Value.Any(char.IsControl)))
            throw new AiException("思考强度需要 1 到 12 个有效选项，每行填写显示名=请求值。");
        if (setting.Options.Select(option => option.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != setting.Options.Length ||
            setting.Options.Select(option => option.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count() != setting.Options.Length)
            throw new AiException("思考强度的显示名和请求值都不能重复。");
        if (additionalParameters.Length > 8 || additionalParameters.Any(line =>
        {
            var separator = line.IndexOf('=');
            if (separator <= 0 || separator == line.Length - 1 || !Regex.IsMatch(line[..separator], @"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*){0,5}$")) return true;
            try { return JsonNode.Parse(line[(separator + 1)..]) is null; }
            catch (JsonException) { return true; }
        }))
            throw new AiException("附加请求字段请按“字段路径=JSON 值”填写，最多 8 项。");
        var selected = setting.Options.Any(option => option.Value == setting.SelectedValue) ? setting.SelectedValue : setting.Options[0].Value;
        return setting with { SelectedValue = selected, AdditionalParameters = additionalParameters };
    }

    public void UpdateModelsAndThinking(AiService service, string[] discovered, IReadOnlyDictionary<string, AiThinkingSettings> thinkingUpdates)
    {
        var current = Services.FirstOrDefault(item => item.Id == service.Id) ?? throw new AiException("服务已被删除，请重新保存。");
        var validated = thinkingUpdates.ToDictionary(pair => pair.Key, pair => ValidateThinking(pair.Value), StringComparer.Ordinal);
        var manualSet = current.Manual.ToHashSet(StringComparer.Ordinal);
        var cleanDiscovered = (discovered ?? []).Select(m => m.Trim()).Where(m => m.Length > 0 && !manualSet.Contains(m)).Distinct(StringComparer.Ordinal).ToArray();
        var available = current.Manual.Concat(cleanDiscovered).ToHashSet(StringComparer.Ordinal);
        var merged = new Dictionary<string, AiThinkingSettings>(current.Thinking ?? new(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var pair in validated) if (available.Contains(pair.Key)) merged[pair.Key] = pair.Value;
        Persist(_data with { Services = Services.Select(item => item.Id == current.Id ? item with { Discovered = cleanDiscovered, Thinking = merged } : item).ToList() });
        Changed?.Invoke();
    }

    public void SelectThinking(Guid serviceId, string model, string value)
    {
        // A menu can stay open across several saves. Always resolve the latest profile.
        var service = Services.FirstOrDefault(item => item.Id == serviceId && item.Models.Contains(model))
            ?? throw new AiException("模型已不可用，请重新选择。");
        var current = ThinkingFor(service, model);
        if (!current.Enabled || !current.Options.Any(option => option.Value == value))
            throw new AiException("思考强度已变更，请重新选择。");
        if (current.SelectedValue == value) return;
        SaveThinking(service, model, current with { SelectedValue = value });
    }

    public void SetModels(AiService snapshot, string[] models)
    {
        if (!Services.Any(s => ReferenceEquals(s, snapshot))) return;
        Persist(_data with { Services = Services.Select(s => s.Id == snapshot.Id ? s with { Discovered = models } : s).ToList() });
        Changed?.Invoke();
    }

    public void Select(Guid service, string model)
    {
        if (!Services.Any(item => item.Id == service && item.Models.Contains(model)))
            throw new AiException("模型已不可用，请重新选择。");
        var next = _data with { SelectedService = service, SelectedModel = model };
        if (next == _data) return;
        Persist(next);
    }

    private void Persist(AiConfiguration next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(next));
        File.Move(temporary, _path, true);
        _data = next;
    }
}

internal sealed class AiException(string message) : Exception(message);

internal interface IAiCredentials
{
    void Write(string id, string value);
    string Read(string id);
    void Delete(string id);
}
