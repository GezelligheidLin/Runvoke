using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Runvoke.WinUI.Core;

/// <summary>Single-turn, authenticated MCP endpoint for the project agent. Serializes user approvals.</summary>
internal sealed class AiTerminalBridge : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop;
    private readonly Task _loop;
    private readonly AiTerminal _terminal;
    internal string Url { get; }
    private readonly string _authorization = "Bearer " + Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    internal object Config => new { type = "remote", url = Url, headers = new { Authorization = _authorization }, oauth = false, timeout = 600000 };

    internal AiTerminalBridge(AiTerminal terminal, CancellationToken token)
    {
        _terminal = terminal;
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/terminal/";
        probe.Stop();
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        _loop = Serve(_stop.Token);
    }

    private async Task Serve(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            using var response = context.Response;
            try
            {
                var request = context.Request;
                if (request.Headers["Authorization"] != _authorization || request.Headers["Origin"] != null ||
                    request.Url?.AbsoluteUri != Url) { response.StatusCode = 401; continue; }
                if (request.HttpMethod != "POST") { response.StatusCode = 405; continue; }
                if (request.ContentLength64 is < 1 or > 65536) { response.StatusCode = 413; continue; }
                using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                read.CancelAfter(TimeSpan.FromSeconds(5));
                var body = new byte[(int)request.ContentLength64];
                await request.InputStream.ReadExactlyAsync(body, read.Token);
                var packet = JsonNode.Parse(body);
                if (packet?["id"] is not { } id) { response.StatusCode = 202; continue; }
                var result = await Handle(packet, token);
                object envelope = result == null
                    ? new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Unsupported" } }
                    : new { jsonrpc = "2.0", id, result };
                var data = JsonSerializer.SerializeToUtf8Bytes(envelope);
                response.ContentType = "application/json";
                response.ContentLength64 = data.Length;
                await response.OutputStream.WriteAsync(data, token);
            }
            catch (Exception) when (token.IsCancellationRequested) { break; }
            catch (Exception) { response.Abort(); }
        }
    }

    private async Task<object?> Handle(JsonNode packet, CancellationToken token)
    {
        switch (packet["method"]?.ToString())
        {
            case "initialize":
                return new { protocolVersion = "2025-06-18", capabilities = new { tools = new { } },
                    serverInfo = new { name = "terminal", version = "1" } };
            case "ping": return new { };
            case "tools/list":
                return new { tools = new[] { new { name = "powershell",
                    description = "Run one single-line Windows PowerShell command in the REAL project directory. No interactive input. Submit commands individually.",
                    inputSchema = new { type = "object", properties = new { command = new { type = "string", maxLength = 8000 } },
                        required = new[] { "command" }, additionalProperties = false } } } };
            case "tools/call" when (packet["params"]?["name"]?.ToString() == "powershell"):
                var command = packet["params"]?["arguments"]?["command"]?.GetValue<string>() ?? "";
                TerminalResult result;
                try { result = await _terminal.Invoke(command, token); }
                catch (Exception) when (!token.IsCancellationRequested) { result = new(false, "终端操作失败，请检查执行环境。"); }
                return new { content = new[] { new { type = "text", text = result.Text } }, isError = !result.Success };
            default: return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Close();
        try { await _loop; }
        finally { _stop.Dispose(); }
    }
}
