using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Runvoke.WinUI.Core;

internal sealed record AiMessage(string role, string content);

internal sealed class AiTransport
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
    private static string? Field(JsonElement node, string key) => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static HttpRequestMessage Request(AiService profile, string key, string path, HttpMethod method)
    {
        var root = AiCatalog.Normalize(profile.BaseUrl);
        if (new Uri(root).AbsolutePath == "/") root += "/v1";
        var request = new HttpRequestMessage(method, root + "/" + path);
        if (profile.Protocol == AiProtocol.Anthropic)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
            if (key.Length > 0) request.Headers.Add("x-api-key", key);
        }
        else if (key.Length > 0) request.Headers.Authorization = new("Bearer", key);
        return request;
    }

    private static void Check(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        throw new AiException((int)response.StatusCode switch { 401 or 403 => "鉴权失败，请编辑服务并检查密钥和模型权限。", 404 => "未找到接口或模型，请检查 Base URL、请求类型和模型 ID。", 429 => "服务限流或额度不足，请稍后重试。", >= 300 and < 400 => "服务返回重定向，请直接配置最终服务地址。", _ => $"服务请求失败（HTTP {(int)response.StatusCode}）。" });
    }

    public async Task<string[]> ModelsAsync(AiService profile, string key, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var models = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>();
        var path = "models";
        while (true)
        {
            using var request = Request(profile, key, path, HttpMethod.Get);
            using var reply = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            Check(reply);
            await reply.Content.LoadIntoBufferAsync(4 * 1024 * 1024).WaitAsync(deadline.Token).ConfigureAwait(false);
            using var body = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
            if (!body.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) throw new AiException("服务未返回模型列表，可手动添加模型 ID。");
            foreach (var entry in data.EnumerateArray()) if (Field(entry, "id") is { Length: > 0 } id) models.Add(id);
            if (profile.Protocol != AiProtocol.Anthropic || !body.RootElement.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.True) break;
            var cursor = Field(body.RootElement, "last_id");
            if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor) || cursors.Count > 100) throw new AiException("模型分页响应异常，已保留上次的列表。");
            path = "models?after_id=" + Uri.EscapeDataString(cursor);
        }
        return models.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal async Task<string> ReadTextAsync(AiService profile, string key, string model, IReadOnlyList<AiMessage> messages,
        string instructions, int maxLength, CancellationToken token)
    {
        var reply = new ChatTurn(string.Empty, model);
        await foreach (var update in Stream(profile, key, model, messages, token, instructions: instructions).ConfigureAwait(false))
        {
            if (update.Kind != AiPartKind.Text) continue;
            reply.Apply(update);
            if (reply.Answer.Length >= maxLength) break;
        }
        return reply.Answer.ToString();
    }

    public async IAsyncEnumerable<AiStreamUpdate> Stream(
        AiService profile,
        string key,
        string model,
        IReadOnlyList<AiMessage> messages,
        [EnumeratorCancellation] CancellationToken token,
        AiThinkingSettings? thinking = null,
        string? thinkingValue = null,
        Stopwatch? execution = null,
        string? instructions = null)
    {
        var protocol = profile.Protocol;
        var path = protocol switch { AiProtocol.Responses => "responses", AiProtocol.Anthropic => "messages", _ => "chat/completions" };
        using var request = Request(profile, key, path, HttpMethod.Post);
        var serializedMessages = JsonSerializer.SerializeToNode(messages);
        var payload = protocol switch
        {
            AiProtocol.Responses => new JsonObject { ["model"] = model, ["input"] = serializedMessages, ["stream"] = true, ["store"] = false },
            AiProtocol.Anthropic => new JsonObject { ["model"] = model, ["messages"] = serializedMessages, ["stream"] = true, ["max_tokens"] = 4096 },
            _ => new JsonObject { ["model"] = model, ["messages"] = serializedMessages, ["stream"] = true },
        };
        if (instructions != null)
        {
            if (protocol == AiProtocol.ChatCompletions)
                payload["messages"]!.AsArray().Insert(0, new JsonObject { ["role"] = "system", ["content"] = instructions });
            else payload[protocol == AiProtocol.Responses ? "instructions" : "system"] = instructions;
        }
        if (thinking is { Enabled: true } && thinkingValue is not null &&
            thinking.Options.Any(option => option.Value == thinkingValue))
        {
            foreach (var line in thinking.AdditionalParameters ?? [])
            {
                var separator = line.IndexOf('=');
                if (separator > 0) SetPath(payload, line[..separator], JsonNode.Parse(line[(separator + 1)..]));
            }
            if (!string.IsNullOrWhiteSpace(thinking.ParameterPath))
                SetPath(payload, thinking.ParameterPath, ParseValue(thinkingValue));
            if (protocol == AiProtocol.Responses && payload["reasoning"] is JsonObject reasoning && !reasoning.ContainsKey("summary"))
                reasoning["summary"] = "auto";
        }
        request.Content = JsonContent.Create(payload);
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var timeout = TimeSpan.FromSeconds(90);
        idle.CancelAfter(timeout);
        execution?.Start();
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, idle.Token).ConfigureAwait(false);
        Check(response);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false));
        var data = new StringBuilder();
        var produced = false;
        var complete = false;
        var parser = new AiStreamParser(protocol);
        while (!complete)
        {
            idle.CancelAfter(timeout);
            var line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
            if (line?.StartsWith("data:", StringComparison.Ordinal) == true)
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart());
                if (data.Length > 2_000_000) throw new AiException("回复事件过大。");
                continue;
            }
            if (line is { Length: > 0 }) continue;
            if (data.Length != 0)
            {
                var json = data.ToString(); data.Clear();
                if (json == "[DONE]" && protocol == AiProtocol.ChatCompletions) complete = true;
                else
                {
                    using var doc = JsonDocument.Parse(json);
                    foreach (var update in parser.Read(doc.RootElement))
                    {
                        produced = true;
                        yield return update;
                    }
                    complete = parser.Complete;
                }
            }
            if (line == null && !complete) throw new AiException("回复中断，未收到结束标记。");
        }
        if (!produced) throw new AiException("服务没有返回可显示内容，请检查模型及请求类型。");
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

    public static string Describe(Exception error) => error switch { AiException e => e.Message, OperationCanceledException => "请求超时，可以重试。", HttpRequestException => "无法连接服务，请检查网络和服务地址。", JsonException => "服务返回的数据格式与请求类型不匹配。", _ => "操作失败，请检查服务配置后重试。" };
}
