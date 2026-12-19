using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Tools;
using Dsh.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Dsh.Lsp;

/**
 * LSP 工具面的 MCP 端点: 进程内的 streamable-http 服务, 客户端按 URL 登记。
 *
 * 工具名不带服务端前缀: 客户端注册时会加上自己的前缀(mcp 加服务端名再加工具名),
 * 所以 "outline" 在模型侧就是 mcp_lsp_outline。
 *
 * 状态无关(stateless): 每个 POST 自带完整请求, 没有跨请求的会话;
 * GET/DELETE 由规范允许的方式回答(405), 因为这套工具没有服务端发起的消息。
 */
public static class LspMcpServer
{
    public const string ServerName = "dsh-lsp";

    /** 端点路径: 完整地址是 http 加上 host、port 与这段路径, 例如 http://127.0.0.1:7801/mcp。 */
    public const string EndpointPath = "/mcp";

    public const string DefaultHost = "127.0.0.1";

    public const int DefaultPort = 7801;

    /** 插件参数: 监听地址、端口与开关。 */
    private const string HostKey = "mcp_host";
    private const string PortKey = "mcp_port";
    private const string EnabledKey = "mcp_enabled";

    /** 插件参数里的监听地址; 默认只监听回环。 */
    public static string HostOf(object? config)
    {
        var host = StringOf(config, HostKey);
        return string.IsNullOrWhiteSpace(host) ? DefaultHost : host;
    }

    public static int PortOf(object? config)
    {
        var value = ValueOf(config, PortKey);
        return value switch
        {
            long port => (int)port,
            int port => port,
            _ => DefaultPort,
        };
    }

    public static bool EnabledOf(object? config) => ValueOf(config, EnabledKey) is not false;

    public static string Url(string host, int port) => $"http://{Address(host, port)}{EndpointPath}";

    /**
     * 在已装配好的 provider 注册表上开一个端点; 返回的监听器被释放时停止服务。
     *
     * 注册表必须由调用方的能力装配给出(LspCapability.Create), 不能在这里新建:
     * 各 adapter 插件注册进的是插件上下文里的那一个实例, 端点读另一个实例就永远看不到它们。
     */
    public static IDisposable Start(
        LspProviderRegistry providers,
        string host,
        int port,
        string workingDirectory,
        LspLimits? limits = null)
    {
        var surface = new LspToolSurface(providers, limits);
        var listener = new HttpListener();
        try
        {
            listener.Prefixes.Add($"http://{Address(host, port)}{EndpointPath}/");
            listener.Start();
        }
        catch
        {
            listener.Close();
            surface.Dispose();
            throw;
        }

        surface.StartWarmup(workingDirectory);
        return new Endpoint(listener, surface, workingDirectory);
    }

    /** 工具清单与调用: 形状都在这里定, 与传输层无关。 */
    internal static McpServerOptions OptionsFor(LspToolSurface surface, string workingDirectory) => new()
    {
        ServerInfo = new Implementation { Name = ServerName, Version = "1.0" },
        Handlers = new McpServerHandlers
        {
            ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = Describe(surface) }),
            CallToolHandler = (request, signal) => CallAsync(surface, request.Params, workingDirectory, signal),
        },
    };

    internal static List<Tool> Describe(LspToolSurface surface) => [.. surface.Tools.Select(Describe)];

    private static Tool Describe(LspTool tool) => new()
    {
        Name = tool.Name,
        Description = tool.Description,
        InputSchema = JsonSerializer.SerializeToElement(tool.Parameters, McpJsonUtilities.DefaultOptions),
    };

    internal static async ValueTask<CallToolResult> CallAsync(
        LspToolSurface surface,
        CallToolRequestParams? request,
        string workingDirectory,
        CancellationToken signal)
    {
        if (request?.Name is not { } name || surface.Find(name) is not { } tool)
            return Failure($"unknown tool \"{request?.Name}\"");
        try
        {
            var result = await tool.Execute(Arguments(request), new LspToolCall(workingDirectory, signal))
                .ConfigureAwait(false);
            return new CallToolResult { Content = [new TextContentBlock { Text = Text(result) }] };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Failure($"{tool.Name} failed: {error.Message}");
        }
    }

    /** MCP 的入参是无类型字典; 工具面按 JsonElement 取值, 所以在这里还原成对象。 */
    private static JsonElement Arguments(CallToolRequestParams request)
    {
        var json = new JsonObject();
        foreach (var (name, value) in request.Arguments ?? new Dictionary<string, JsonElement>())
            json[name] = JsonNode.Parse(value.GetRawText());
        return JsonSerializer.SerializeToElement(json, McpJsonUtilities.DefaultOptions);
    }

    private static string Text(object? result)
        => result is null ? "null" : JsonSerializer.Serialize(result, McpJsonUtilities.DefaultOptions);

    private static CallToolResult Failure(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    /** HttpListener 的地址前缀: 通配地址用 "+", 其余按字面写。 */
    private static string Address(string host, int port)
        => host is "0.0.0.0" or "*" or "+" ? $"+:{port}" : $"{host}:{port}";

    private static IReadOnlyDictionary<string, object?>? Map(object? config)
        => config as IReadOnlyDictionary<string, object?>;

    private static object? ValueOf(object? config, string key)
        => Map(config)?.GetValueOrDefault(key);

    private static string? StringOf(object? config, string key)
        => ValueOf(config, key) as string;

    /** 一个监听中的端点: 收请求、喂给 MCP 的 streamable-http 传输、写回响应。 */
    private sealed class Endpoint : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly LspToolSurface _surface;
        private readonly StreamableHttpServerTransport _transport;
        private readonly McpServer _server;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private readonly Task _running;

        public Endpoint(HttpListener listener, LspToolSurface surface, string workingDirectory)
        {
            _listener = listener;
            _surface = surface;
            _transport = new StreamableHttpServerTransport(NullLoggerFactory.Instance) { Stateless = true };
            _server = McpServer.Create(_transport, OptionsFor(surface, workingDirectory));
            _running = _server.RunAsync(_stop.Token);
            _accepting = Task.Run(() => AcceptAsync(_stop.Token));
        }

        /** 停止监听并释放工具面; 收尾走后台, 免得在 UI 线程上同步等异步(task)造成退出卡死。 */
        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _listener.Close();
            }
            catch (ObjectDisposedException)
            {
            }
            _ = StopAsync();
        }

        private async Task StopAsync()
        {
            await IgnoreAsync(_accepting).ConfigureAwait(false);
            await IgnoreAsync(_running).ConfigureAwait(false);
            await _server.DisposeAsync().ConfigureAwait(false);
            await _transport.DisposeAsync().ConfigureAwait(false);
            _stop.Dispose();
            _surface.Dispose();
        }

        private static async Task IgnoreAsync(Task task)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or HttpListenerException)
            {
            }
        }

        private async Task AcceptAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                _ = Task.Run(() => ServeAsync(context, stop), CancellationToken.None);
            }
        }

        private async Task ServeAsync(HttpListenerContext http, CancellationToken stop)
        {
            var response = http.Response;
            try
            {
                if (!string.Equals(http.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                    return;
                }

                if (await ReadAsync(http.Request, stop).ConfigureAwait(false) is not { } message)
                {
                    response.StatusCode = (int)HttpStatusCode.BadRequest;
                    return;
                }

                using var body = new MemoryStream();
                if (!await _transport.HandlePostRequestAsync(message, body, _ => Started(), stop).ConfigureAwait(false))
                {
                    // 通知类消息: 规范建议空 202。
                    response.StatusCode = (int)HttpStatusCode.Accepted;
                    return;
                }

                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "text/event-stream";
                body.Position = 0;
                await body.CopyToAsync(response.OutputStream, stop).ConfigureAwait(false);

                ValueTask Started()
                {
                    response.StatusCode = (int)HttpStatusCode.OK;
                    response.ContentType = "text/event-stream";
                    return ValueTask.CompletedTask;
                }
            }
            catch (Exception error) when (error is IOException or HttpListenerException or OperationCanceledException)
            {
                response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
            }
            finally
            {
                response.Close();
            }
        }

        private static async Task<JsonRpcMessage?> ReadAsync(HttpListenerRequest request, CancellationToken stop)
        {
            using var body = new MemoryStream();
            await request.InputStream.CopyToAsync(body, stop).ConfigureAwait(false);
            if (body.Length == 0)
                return null;
            try
            {
                return JsonSerializer.Deserialize<JsonRpcMessage>(
                    body.ToArray().AsSpan(),
                    McpJsonUtilities.DefaultOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
