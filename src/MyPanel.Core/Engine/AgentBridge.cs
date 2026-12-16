using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MyPanel.Core.Infrastructure;
using MyPanel.Core.Models;

namespace MyPanel.Core.Engine;

/// <summary>
/// 本地 API 桥：只在 127.0.0.1 监听，供 MCP / CLI 客户端调用唯一的面板引擎。
/// 引擎始终只有一个（跑在 GUI 进程里），避免第二个进程重复造引擎抢端口、重复写配置。
/// 命令以 JSON-RPC 风格交互：POST /，body = {"method":"...","params":{...}}。
/// </summary>
public sealed class AgentBridge : IDisposable
{
    public const int DefaultPort = 19731;
    public const string TokenHeader = "X-MyPanel-Token";
    internal const string EndpointFileName = "agent-bridge.json";

    private readonly PanelEngine _engine;
    private readonly HttpListener _listener = new();
    private readonly string _token;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _port;

    public int Port => _port;
    public string Token => _token;
    public string EndpointFile => Path.Combine(_engine.Paths.DataDir, EndpointFileName);

    private AgentBridge(PanelEngine engine, string token)
    {
        _engine = engine;
        _token = token;
    }

    public static AgentBridge Start(PanelEngine engine)
    {
        var token = Guid.NewGuid().ToString("N");
        var bridge = new AgentBridge(engine, token);
        bridge.Listen();
        return bridge;
    }

    private void Listen()
    {
        Directory.CreateDirectory(_engine.Paths.DataDir);
        var port = DefaultPort;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                _listener.Prefixes.Clear();
                _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                _listener.Start();
                _port = port;
                break;
            }
            catch
            {
                port++;
            }
        }
        if (!_listener.IsListening)
            throw new InvalidOperationException("无法启动本地 Agent 桥（端口均被占用）");

        // 端口与令牌合并进一个 JSON 文件原子写入：分两个文件写会出现「端口已写、令牌还是旧的」竞态，
        // 导致客户端用旧令牌连新端口拿到 401。用临时文件 + Move 保证客户端要么读到旧的完整版、
        // 要么读到新的完整版，不会读到半份。
        var endpoint = new JsonObject { ["port"] = _port, ["token"] = _token };
        var temp = EndpointFile + ".tmp";
        File.WriteAllText(temp, endpoint.ToJsonString(), new UTF8Encoding(false));
        if (File.Exists(EndpointFile)) File.Delete(EndpointFile);
        File.Move(temp, EndpointFile);

        _cts = new CancellationTokenSource();
        _loop = Task.Run(ServeAsync);
        PanelLog.Info($"Agent bridge started at 127.0.0.1:{_port}");
    }

    private async Task ServeAsync()
    {
        while (_cts?.IsCancellationRequested != true)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var response = ctx.Response;
        try
        {
            var supplied = ctx.Request.Headers[TokenHeader];
            if (!string.Equals(supplied, _token, StringComparison.Ordinal))
            {
                response.StatusCode = 401;
                await WriteAsync(response, "{\"error\":\"unauthorized\"}").ConfigureAwait(false);
                return;
            }

            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync().ConfigureAwait(false);
            var request = JsonNode.Parse(body) as JsonObject;
            var method = request?["method"]?.GetValue<string>() ?? "";
            var parameters = request?["params"] as JsonObject ?? new JsonObject();
            var result = await AgentCommands.DispatchAsync(_engine, method, parameters).ConfigureAwait(false);
            await WriteAsync(response, result.ToJsonString(AgentJson.Options)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            response.StatusCode = 500;
            var err = new JsonObject { ["error"] = ex.Message };
            await WriteAsync(response, err.ToJsonString(AgentJson.Options)).ConfigureAwait(false);
        }
        finally
        {
            try { response.Close(); } catch { /* ignore */ }
        }
    }

    private static async Task WriteAsync(HttpListenerResponse response, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _listener.Stop(); } catch { /* ignore */ }
        try { _listener.Close(); } catch { /* ignore */ }
        try { File.Delete(EndpointFile); } catch { /* ignore */ }
        try { File.Delete(EndpointFile + ".tmp"); } catch { /* ignore */ }
    }
}

/// <summary>MCP / CLI 客户端：找到本地桥并调用引擎。</summary>
public sealed class AgentClient : IDisposable
{
    private readonly HttpClient _http = new();
    private readonly PanelPaths _paths;
    private int _port;
    private string _token = "";

    public AgentClient(PanelPaths paths)
    {
        _paths = paths;
        if (!TryConnect(paths, out _port, out _token))
        {
            // 面板没开时自动以托盘模式拉起：agent 首次调用无需用户手动开面板
            TryStartPanel(paths);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline && !TryConnect(paths, out _port, out _token))
                Thread.Sleep(200);
        }
        if (_port == 0)
            throw new InvalidOperationException("无法连接 MyPanel 执行服务：面板启动超时，请手动打开 MyPanel 后重试。");
    }

    private static bool TryConnect(PanelPaths paths, out int port, out string token)
    {
        port = 0;
        token = "";
        try
        {
            var file = Path.Combine(paths.DataDir, AgentBridge.EndpointFileName);
            if (!File.Exists(file)) return false;
            var json = JsonNode.Parse(File.ReadAllText(file).TrimStart('\ufeff')) as JsonObject;
            port = json?["port"]?.GetValue<int>() ?? 0;
            token = json?["token"]?.GetValue<string>() ?? "";
            return port > 0 && token.Length > 0;
        }
        catch { return false; }
    }

    private static void TryStartPanel(PanelPaths paths)
    {
        try
        {
            var exe = Path.Combine(paths.AppDir, "MyPanel.exe");
            if (!File.Exists(exe)) return;
            var psi = new ProcessStartInfo(exe, "--tray")
            {
                UseShellExecute = true,
                WorkingDirectory = paths.AppDir
            };
            Process.Start(psi);
        }
        catch { /* 拉起失败由后续超时提示兜底 */ }
    }

    public async Task<JsonObject> CallAsync(string method, JsonObject? parameters = null)
    {
        // DeepClone：调用方传入的 parameters 通常已挂在另一个 JsonObject（MCP 请求）下，
        // 直接复用会抛「The node already has a parent」
        var body = new JsonObject
        {
            ["method"] = method,
            ["params"] = parameters is null ? new JsonObject() : parameters.DeepClone()
        };
        var payload = body.ToJsonString(AgentJson.Options);

        // 面板可能在两次调用之间重启（端口/令牌都换了），401 或连不上时重读端点重试一次
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/");
                request.Headers.Add(AgentBridge.TokenHeader, _token);
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
                {
                    if (TryConnect(_paths, out _port, out _token)) continue;
                }
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
            }
            catch (HttpRequestException) when (attempt == 0)
            {
                if (!TryConnect(_paths, out _port, out _token)) break;
            }
        }
        throw new InvalidOperationException("无法连接 MyPanel 执行服务：面板可能已退出。");
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>JSON 序列化选项： Somos 用驼峰、缩进关闭，便于 stdio 逐行传输。</summary>
public static class AgentJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };
}
