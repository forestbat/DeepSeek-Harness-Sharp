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
        LspLimits? limits = null,
        Logger? logger = null)
    {
        var surface = new LspToolSurface(providers, limits);
        Endpoint endpoint;
        try
        {
            endpoint = new Endpoint(surface, host, port, workingDirectory, logger);
        }
        catch
        {
            surface.Dispose();
            throw;
        }
        surface.StartWarmup(workingDirectory);
        return endpoint;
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

    /**
     * 一个监听中的端点: 收请求、喂给 MCP 的 streamable-http 传输、写回响应。
     *
     * 端口被旧进程暂占(启动竞态)或监听意外中断时自动重建监听, 端点不用等人重启。
     */
    private sealed class Endpoint : IDisposable
    {
        /** 绑定失败后每秒重试一次: 旧进程让出端口后一秒内即可接管, 长期冲突时也不会刷屏(不可用与恢复各记一条)。 */
        private static readonly TimeSpan BindRetryInterval = TimeSpan.FromSeconds(1);

        /** Windows http.sys 的端口占用与重复注册错误码: ERROR_SHARING_VIOLATION(32)、ERROR_ALREADY_EXISTS(183)。 */
        private const int ErrorSharingViolation = 32;
        private const int ErrorAlreadyExists = 183;

        /**
         * Unix 托管 HttpListener 的端口冲突错误码: 同前缀已被注册时抛 400(实测 Linux),
         * 端口被普通 socket 占住时抛 errno EADDRINUSE(Linux 98、macOS 48)。
         * 只认 Windows 错误码会让 Linux/macOS 上端口被旧进程暂占时直接抛错、永不重试接管。
         */
        private const int UnixPrefixConflict = 400;
        private const int LinuxAddressInUse = 98;
        private const int MacOsAddressInUse = 48;

        private readonly LspToolSurface _surface;
        private readonly string _host;
        private readonly int _port;
        private readonly Logger? _logger;
        private readonly StreamableHttpServerTransport _transport;
        private readonly McpServer _server;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private readonly Task _running;
        private volatile HttpListener? _listener;
        private readonly Exception? _startupFailure;

        public Endpoint(LspToolSurface surface, string host, int port, string workingDirectory, Logger? logger)
        {
            _surface = surface;
            _host = host;
            _port = port;
            _logger = logger;
            _listener = TryListen(out var failure);
            _startupFailure = failure;
            _transport = new StreamableHttpServerTransport(NullLoggerFactory.Instance) { Stateless = true };
            _server = McpServer.Create(_transport, OptionsFor(surface, workingDirectory));
            _running = _server.RunAsync(_stop.Token);
            _accepting = Task.Run(() => SuperviseAsync(_stop.Token));
        }

        /** 停止监听并释放工具面; 收尾走后台, 免得在 UI 线程上同步等异步(task)造成退出卡死。 */
        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _listener?.Close();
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

        /** 让端点一直有监听: 绑不上就隔一会再试, 接受循环停了就重建监听。 */
        private async Task SuperviseAsync(CancellationToken stop)
        {
            var failure = _startupFailure;
            var reported = false;
            while (!stop.IsCancellationRequested)
            {
                var listener = _listener;
                if (listener is null)
                {
                    if (!reported && failure is not null)
                    {
                        _logger?.Warn($"LSP MCP endpoint {LspMcpServer.Url(_host, _port)} is unavailable: {failure.Message}; retrying in the background");
                        reported = true;
                    }
                    if (!await DelayAsync(BindRetryInterval, stop).ConfigureAwait(false))
                        break;
                    try
                    {
                        listener = TryListen(out failure);
                    }
                    catch (Exception error) when (error is HttpListenerException or System.Net.Sockets.SocketException)
                    {
                        failure = error;
                        continue;
                    }
                    if (listener is null)
                        continue;
                    _listener = listener;
                    reported = false;
                    _logger?.Info($"LSP MCP endpoint {LspMcpServer.Url(_host, _port)} is listening");
                }

                await AcceptAsync(listener, stop).ConfigureAwait(false);
                if (stop.IsCancellationRequested)
                    break;
                // 接受循环意外结束(监听被系统关闭等): 关掉旧监听后重建一份。
                listener.Close();
                _listener = null;
                failure = new IOException("the listener stopped while the endpoint was still running");
            }
        }

        /**
         * 绑一次端口: 只有"端口被别的进程暂占"这类冲突返回 null 交给调用方重试,
         * 其余绑定错误(前缀非法、权限不足)立刻抛出, 不把配置问题藏进无限重试。
         */
        private HttpListener? TryListen(out Exception? failure)
        {
            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add($"http://{Address(_host, _port)}{EndpointPath}/");
                listener.Start();
                failure = null;
                return listener;
            }
            catch (Exception error) when (error is HttpListenerException or System.Net.Sockets.SocketException)
            {
                listener.Close();
                if (!IsRetryableBindFailure(error))
                    throw;
                failure = error;
                return null;
            }
        }

        private static bool IsRetryableBindFailure(Exception error)
        {
            for (var current = error; current is not null; current = current.InnerException)
            {
                switch (current)
                {
                    case HttpListenerException { ErrorCode: ErrorSharingViolation or ErrorAlreadyExists }:
                    case HttpListenerException { ErrorCode: UnixPrefixConflict or LinuxAddressInUse or MacOsAddressInUse }
                        when !OperatingSystem.IsWindows():
                    case System.Net.Sockets.SocketException { SocketErrorCode: System.Net.Sockets.SocketError.AddressAlreadyInUse }:
                        return true;
                }
            }
            return false;
        }

        private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken stop)
        {
            try
            {
                await Task.Delay(delay, stop).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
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

        private async Task AcceptAsync(HttpListener listener, CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().ConfigureAwait(false);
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
