using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Dsh.Core;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Dsh.Host;

/**
 * In-process Streamable HTTP MCP endpoint hosted inside Dsh.Host on loopback.
 * Reuses the LspMcpServer ModelContextProtocol transport pattern and authenticates external ACP/CLI agents with per-session tokens.
 */
internal sealed class HostOrchestratorMcpServer : IAsyncDisposable
{
    public const string PropName = "hostOrchestratorMcpServer";
    public const string ServerName = "dsh-orchestrator";
    private const string EndpointPrefix = "/mcp";
    private const string SessionSegment = "/mcp/session/";

    private static readonly AsyncLocal<InteropCaller?> CurrentCaller = new();

    private readonly Dictionary<string, HostInteropToolSpec> _tools;
    private readonly List<Tool> _mcpTools;
    private readonly HttpListener _listener;
    private readonly StreamableHttpServerTransport _transport;
    private readonly McpServer _server;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, InteropCaller> _sessionTokens = new(StringComparer.Ordinal);
    private readonly byte[] _hostTokenBytes;
    private readonly Task _accepting;
    private readonly Task _running;
    private bool _disposed;

    private HostOrchestratorMcpServer(
        HostInteropToolSurface surface,
        HttpListener listener,
        int port,
        string hostToken)
    {
        var specs = surface.BuildTools();
        _tools = specs.ToDictionary(item => item.Name, StringComparer.Ordinal);
        _mcpTools = [.. specs.Select(spec => new Tool
        {
            Name = spec.Name,
            Description = spec.Description,
            InputSchema = JsonSerializer.SerializeToElement(spec.Parameters, DshHostJsonContext.Default.JsonObject),
        })];
        _listener = listener;
        Port = port;
        HostToken = hostToken;
        _hostTokenBytes = Encoding.UTF8.GetBytes(hostToken);
        BaseUrl = $"http://127.0.0.1:{port}{EndpointPrefix}";

        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = ServerName, Version = "1.0" },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = _mcpTools }),
                CallToolHandler = (request, signal) => CallAsync(request.Params, signal),
            },
        };
        _transport = new StreamableHttpServerTransport(NullLoggerFactory.Instance) { Stateless = true };
        _server = McpServer.Create(_transport, options);
        _running = _server.RunAsync(_stop.Token);
        _accepting = Task.Run(() => AcceptLoopAsync(_stop.Token), CancellationToken.None);
    }

    public int Port { get; }
    public string BaseUrl { get; }
    public string HostToken { get; }

    public static HostOrchestratorMcpServer Start(HostInteropToolSurface surface)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var port = ReserveLoopbackPort();
            var listener = new HttpListener();
            try
            {
                listener.Prefixes.Add($"http://127.0.0.1:{port}{EndpointPrefix}/");
                listener.Start();
                var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
                return new HostOrchestratorMcpServer(surface, listener, port, token);
            }
            catch (HttpListenerException)
            {
                listener.Close();
            }
        }
        throw new IOException("unable to bind host orchestrator MCP HTTP listener on loopback");
    }

    /** Registers a scoped session token URL allowing an ACP/Terminal child agent to call back with peer attribution without environment config. */
    public string IssueSessionUrl(string sessionId, string agentKind, string? displayName = null)
    {
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
        _sessionTokens[token] = new InteropCaller(
            sessionId,
            displayName ?? agentKind,
            PrincipalKind.Agent,
            MessageTrustLevel.TrustedPeerAgent,
            sessionId);
        return $"http://127.0.0.1:{Port}{SessionSegment}{token}";
    }

    public void RebindSessionId(string fromSessionId, string toSessionId)
    {
        if (string.Equals(fromSessionId, toSessionId, StringComparison.Ordinal))
            return;
        foreach (var (token, caller) in _sessionTokens)
        {
            if (string.Equals(caller.SessionId, fromSessionId, StringComparison.Ordinal))
            {
                _sessionTokens.TryUpdate(
                    token,
                    caller with { SenderId = toSessionId, SessionId = toSessionId },
                    caller);
            }
        }
    }

    public void RevokeSessionTokens(string sessionId)
    {
        foreach (var (token, caller) in _sessionTokens)
        {
            if (string.Equals(caller.SessionId, sessionId, StringComparison.Ordinal))
                _sessionTokens.TryRemove(token, out _);
        }
    }

    public IReadOnlyList<JsonElement> BuildAcpMcpServers(string sessionId, string agentKind, string? displayName, bool supportsHttp, string? homeRoot)
    {
        var url = IssueSessionUrl(sessionId, agentKind, displayName);
        if (supportsHttp || string.IsNullOrWhiteSpace(homeRoot) || !IsHarnessExecutable())
        {
            var httpEntry = new JsonObject
            {
                ["type"] = "http",
                ["name"] = ServerName,
                ["url"] = url,
                ["headers"] = new JsonArray(),
            };
            return [JsonSerializer.SerializeToElement(httpEntry, DshHostJsonContext.Default.JsonObject)];
        }

        var exe = Environment.ProcessPath!;
        var stdioEntry = new JsonObject
        {
            ["name"] = ServerName,
            ["command"] = exe,
            ["args"] = new JsonArray("host", "mcp", "--home-root", homeRoot, "--caller-session", sessionId),
            ["env"] = new JsonArray(),
        };
        return [JsonSerializer.SerializeToElement(stdioEntry, DshHostJsonContext.Default.JsonObject)];
    }

    private async ValueTask<CallToolResult> CallAsync(CallToolRequestParams? request, CancellationToken signal)
    {
        if (request?.Name is not { } name || !_tools.TryGetValue(name, out var tool))
            return Failure($"unknown tool \"{request?.Name}\"");
        var caller = CurrentCaller.Value
            ?? new InteropCaller("host", "dsh-host", PrincipalKind.System, MessageTrustLevel.OwnerHuman);
        try
        {
            var args = ToJsonElement(request.Arguments);
            var result = await tool.Execute(args, caller, signal).ConfigureAwait(false);
            return new CallToolResult { Content = [new TextContentBlock { Text = result.GetRawText() }] };
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Failure($"{tool.Name} failed: {error.Message}");
        }
    }

    private async Task AcceptLoopAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            HttpListenerContext http;
            try
            {
                http = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            _ = Task.Run(() => ServeAsync(http, stop), CancellationToken.None);
        }
    }

    private async Task ServeAsync(HttpListenerContext http, CancellationToken stop)
    {
        var response = http.Response;
        try
        {
            if (!TryAuthenticate(http.Request, out var caller))
            {
                response.StatusCode = (int)HttpStatusCode.Unauthorized;
                return;
            }
            if (!string.Equals(http.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                return;
            }
            if (await ReadRequestMessageAsync(http.Request, stop).ConfigureAwait(false) is not { } message)
            {
                response.StatusCode = (int)HttpStatusCode.BadRequest;
                return;
            }
            var prior = CurrentCaller.Value;
            CurrentCaller.Value = caller;
            try
            {
                using var body = new MemoryStream();
                if (!await _transport.HandlePostRequestAsync(message, body, _ => Started(response), stop).ConfigureAwait(false))
                {
                    response.StatusCode = (int)HttpStatusCode.Accepted;
                    return;
                }
                response.StatusCode = (int)HttpStatusCode.OK;
                response.ContentType = "text/event-stream";
                body.Position = 0;
                await body.CopyToAsync(response.OutputStream, stop).ConfigureAwait(false);
            }
            finally
            {
                CurrentCaller.Value = prior;
            }
        }
        catch (Exception error) when (error is IOException or HttpListenerException or OperationCanceledException)
        {
            try { response.StatusCode = (int)HttpStatusCode.ServiceUnavailable; } catch (ObjectDisposedException) { }
        }
        finally
        {
            try { response.Close(); } catch (ObjectDisposedException) { }
        }
    }

    private bool TryAuthenticate(HttpListenerRequest request, out InteropCaller caller)
    {
        var path = request.Url?.AbsolutePath ?? "";
        if (path.StartsWith(SessionSegment, StringComparison.Ordinal))
        {
            var token = path[SessionSegment.Length..].TrimEnd('/');
            if (_sessionTokens.TryGetValue(token, out var registered))
            {
                caller = registered;
                return true;
            }
        }
        var auth = request.Headers["Authorization"];
        if (auth is not null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var presented = Encoding.UTF8.GetBytes(auth["Bearer ".Length..].Trim());
            if (CryptographicOperations.FixedTimeEquals(presented, _hostTokenBytes))
            {
                caller = new InteropCaller("host", "dsh-host", PrincipalKind.Human, MessageTrustLevel.OwnerHuman);
                return true;
            }
        }
        caller = default!;
        return false;
    }

    private static ValueTask Started(HttpListenerResponse response)
    {
        response.StatusCode = (int)HttpStatusCode.OK;
        response.ContentType = "text/event-stream";
        return ValueTask.CompletedTask;
    }

    private static async Task<JsonRpcMessage?> ReadRequestMessageAsync(HttpListenerRequest request, CancellationToken stop)
    {
        using var body = new MemoryStream();
        await request.InputStream.CopyToAsync(body, stop).ConfigureAwait(false);
        if (body.Length == 0)
            return null;
        try
        {
            var typeInfo = (JsonTypeInfo<JsonRpcMessage>)McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage));
            return JsonSerializer.Deserialize(body.ToArray().AsSpan(), typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static JsonElement ToJsonElement(IDictionary<string, JsonElement>? arguments)
    {
        var obj = new JsonObject();
        if (arguments is not null)
        {
            foreach (var (key, value) in arguments)
                obj[key] = JsonNode.Parse(value.GetRawText());
        }
        return JsonSerializer.SerializeToElement(obj, DshHostJsonContext.Default.JsonObject);
    }

    private static CallToolResult Failure(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };

    private static int ReserveLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static bool IsHarnessExecutable()
    {
        var name = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        return string.Equals(name, "dsharp", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "dsh-gui", StringComparison.OrdinalIgnoreCase);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _stop.CancelAsync().ConfigureAwait(false);
        try { _listener.Close(); } catch (ObjectDisposedException) { }
        await IgnoreAsync(_accepting).ConfigureAwait(false);
        await IgnoreAsync(_running).ConfigureAwait(false);
        await _server.DisposeAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
        _stop.Dispose();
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
}
