using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using A2A;
using Dsh.Transport;
using Microsoft.Extensions.Logging.Abstractions;

namespace Dsh.A2A;

/**
 * 自备 A2A 宿主: 核心 A2A SDK 的 A2AServer 承载协议语义, 这里只做 HTTP 路由(well-known card + JSON-RPC)
 * 与 SSE 帧。刻意不引 A2A.AspNetCore, 以免宿主整体依赖 ASP.NET Core 共享框架。
 */
public sealed class A2aHost : IDisposable
{
    private const string CardPath = "/.well-known/agent-card.json";
    private const int MaxBodyBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = A2AJsonUtilities.DefaultOptions;
    private static readonly HttpStatus RequestTimeout = new(408, "Request Timeout");
    private static readonly HttpStatus PayloadTooLarge = new(413, "Payload Too Large");
    private static readonly HttpStatus ServiceUnavailable = new(503, "Service Unavailable");

    private const string BearerPrefix = "Bearer ";

    /**
     * 拆机时等待在途请求的上限。取消已经会中止 agent 的 LLM 请求, 这里只是兜底:
     * 一个卡住的子任务不该让宿主(及其测试)永远退不出去。
     */
    private static readonly TimeSpan TeardownWait = TimeSpan.FromSeconds(5);

    private readonly A2AServer _server;
    private readonly DshAgentHandler _handler;
    private AgentCard? _card;
    private readonly A2aHostOptions _options;
    private readonly string _host;
    private string _authority;
    private readonly TcpListener _listener;
    private readonly Dictionary<TcpClient, Task> _clients = [];
    private readonly SemaphoreSlim _intakeGate;
    private readonly CancellationTokenSource _stop = new();
    private readonly byte[]? _authToken;
    private Task? _loop;
    private int _disposed;

    public A2aHost(DshAgentHandler handler, A2aHostOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.MaxConcurrentIntake, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RequestHeadTimeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(options.RequestBodyTimeout, TimeSpan.Zero);
        _options = options;
        _intakeGate = new SemaphoreSlim(options.MaxConcurrentIntake, options.MaxConcurrentIntake);
        var port = options.Port > 0 ? options.Port : 0;
        var host = string.IsNullOrWhiteSpace(options.Host) ? "127.0.0.1" : options.Host;
        // The endpoint runs agent turns with the user's tools, so an unauthenticated listener must stay unreachable from other machines.
        if (string.IsNullOrEmpty(options.AuthToken) && !IsLoopbackHost(host))
            throw new InvalidOperationException($"a2a.host \"{host}\" is not a loopback address; set a2a.authToken before exposing the A2A server");
        _authToken = string.IsNullOrEmpty(options.AuthToken) ? null : Encoding.UTF8.GetBytes(options.AuthToken);
        _host = host;
        _authority = $"{host}:{port}";
        Endpoint = $"http://{_authority}";
        _listener = new TcpListener(BindAddress(host), port);
        _server = new A2AServer(handler, new InMemoryTaskStore(), new ChannelEventNotifier(), NullLogger<A2AServer>.Instance);
        _handler = handler;
    }

    /** The actual bound endpoint is published by Start, after the socket owns its assigned port. */
    public string Endpoint { get; private set; }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_loop is not null)
            return;
        _listener.Start();
        _authority = $"{_host}:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        Endpoint = $"http://{_authority}";
        _card = BuildCard(_options.PublicUrl ?? Endpoint, _options);
        _loop = AcceptLoopAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop.Cancel();
        _listener.Stop();
        WaitQuietly(_loop);
        TcpClient[] clients;
        Task[] handlers;
        lock (_clients)
        {
            clients = [.. _clients.Keys];
            handlers = [.. _clients.Values];
        }
        foreach (var client in clients)
            client.Dispose();
        WaitQuietly(Task.WhenAll(handlers));
        _intakeGate.Dispose();
        WaitQuietly(_server.DisposeAsync().AsTask());
        _stop.Dispose();
    }

    /**
     * 等在途任务收尾, 最多等 TeardownWait。取消已经会中止 agent 的 LLM 请求, 这里只是兜底:
     * 一个卡住的子任务不该让宿主(及其测试)永远退不出去。
     * 用 WhenAny 而不是 Wait —— 被等的任务失败或被取消都无所谓, 拆机途中没有补救动作。
     */
    private static void WaitQuietly(Task? task)
    {
        if (task is null)
            return;
        Task.WhenAny(task, Task.Delay(TeardownWait)).GetAwaiter().GetResult();
    }

    private async Task AcceptLoopAsync()
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                break;
            }
            var stream = client.GetStream();
            lock (_clients)
            {
                var handler = HandleClientAsync(client, stream);
                if (!handler.IsCompleted)
                    _clients.Add(client, handler);
            }
        }
    }

    private readonly record struct IntakeResult(
        JsonRpcRequest? Rpc = null,
        bool ServeAgentCard = false,
        HttpStatus? FailureStatus = null,
        string? FailureMessage = null,
        string? ExtraHeaders = null,
        bool ParseError = false);

    private async Task HandleClientAsync(TcpClient client, Stream stream)
    {
        using (client)
        {
            try
            {
                if (!_intakeGate.Wait(0))
                {
                    await TryFailAsync(stream, ServiceUnavailable, "too many concurrent requests").ConfigureAwait(false);
                    return;
                }
                IntakeResult outcome;
                try
                {
                    outcome = await ReadIntakeAsync(stream).ConfigureAwait(false);
                }
                finally
                {
                    // Release intake before writing any response so a client reading 408/error never races the slot.
                    ReleaseIntakeGate();
                }
                await WriteIntakeOutcomeOrDispatchAsync(stream, outcome).ConfigureAwait(false);
            }
            catch (HttpBodyTooLargeException error)
            {
                await TryFailAsync(stream, PayloadTooLarge, error.Message).ConfigureAwait(false);
            }
            catch (InvalidDataException error)
            {
                await TryFailAsync(stream, HttpStatus.BadRequest, error.Message).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
            catch (Exception)
            {
                await TryFailAsync(stream, HttpStatus.InternalServerError, "").ConfigureAwait(false);
            }
            finally
            {
                client.Dispose();
                lock (_clients)
                    _clients.Remove(client);
            }
        }
    }

    private async Task<IntakeResult> ReadIntakeAsync(Stream stream)
    {
        var (head, headTimedOut) = await ReadHeadWithTimeoutAsync(stream).ConfigureAwait(false);
        if (headTimedOut)
            return new IntakeResult(FailureStatus: RequestTimeout, FailureMessage: "request head timed out");
        if (head is null)
            return default;
        if (ValidateRequestHead(head) is { } earlyOutcome)
            return earlyOutcome;
        var (body, bodyTimedOut) = await ReadBodyWithTimeoutAsync(stream, head).ConfigureAwait(false);
        if (bodyTimedOut)
            return new IntakeResult(FailureStatus: RequestTimeout, FailureMessage: "request body timed out");
        if (body is null)
            return default;
        return DeserializeRpcOrParseError(body);
    }

    private IntakeResult? ValidateRequestHead(HttpRequestHead head)
    {
        // Preserve host routing so a loopback socket cannot accept a DNS-rebound browser origin.
        var host = head.Header("Host");
        if (_host is not ("+" or "*") && !string.Equals(host, _authority, StringComparison.OrdinalIgnoreCase)
            && !(_listener.LocalEndpoint is IPEndPoint { Port: 80 } && string.Equals(host, _host, StringComparison.OrdinalIgnoreCase)))
        {
            return new IntakeResult(FailureStatus: HttpStatus.Forbidden, FailureMessage: "unexpected Host header");
        }
        if (!IsAuthorized(head))
            return new IntakeResult(FailureStatus: HttpStatus.Unauthorized, FailureMessage: "", ExtraHeaders: "WWW-Authenticate: Bearer\r\n");
        if (head.Method == "GET")
        {
            return head.Path.EndsWith(CardPath, StringComparison.OrdinalIgnoreCase)
                ? new IntakeResult(ServeAgentCard: true)
                : new IntakeResult(FailureStatus: HttpStatus.NotFound, FailureMessage: "");
        }
        if (head.Method != "POST" || head.Path.EndsWith(CardPath, StringComparison.OrdinalIgnoreCase))
            return new IntakeResult(FailureStatus: HttpStatus.MethodNotAllowed, FailureMessage: "");
        return null;
    }

    private static IntakeResult DeserializeRpcOrParseError(byte[] body)
    {
        try
        {
            var rpc = JsonSerializer.Deserialize<JsonRpcRequest>(body, Json);
            return rpc is null ? new IntakeResult(ParseError: true) : new IntakeResult(Rpc: rpc);
        }
        catch (JsonException)
        {
            return new IntakeResult(ParseError: true);
        }
    }

    private async Task WriteIntakeOutcomeOrDispatchAsync(Stream stream, IntakeResult outcome)
    {
        if (outcome.FailureStatus is { } failureStatus)
        {
            if (outcome.ExtraHeaders is { } headers)
                await HttpResponse.WriteAsync(stream, failureStatus, ReadOnlyMemory<byte>.Empty, HttpResponse.PlainText, headers, _stop.Token).ConfigureAwait(false);
            else if (failureStatus.Code == RequestTimeout.Code)
                await TryFailAsync(stream, failureStatus, outcome.FailureMessage ?? "").ConfigureAwait(false);
            else
                await HttpResponse.WriteTextAsync(stream, failureStatus, outcome.FailureMessage ?? "", _stop.Token).ConfigureAwait(false);
            return;
        }
        if (outcome.ServeAgentCard)
        {
            await WriteJsonAsync(stream, _card!).ConfigureAwait(false);
            return;
        }
        if (outcome.ParseError)
        {
            await WriteJsonAsync(stream, JsonRpcResponse.ParseErrorResponse(default)).ConfigureAwait(false);
            return;
        }
        if (outcome.Rpc is { } rpc)
            await DispatchAsync(stream, rpc, _stop.Token).ConfigureAwait(false);
    }

    private async Task<(HttpRequestHead? Head, bool TimedOut)> ReadHeadWithTimeoutAsync(Stream stream)
    {
        using var headCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        headCts.CancelAfter(_options.RequestHeadTimeout);
        try
        {
            return (await HttpRequestReader.ReadHeadAsync(stream, headCts.Token).ConfigureAwait(false), false);
        }
        catch (OperationCanceledException) when (headCts.IsCancellationRequested && !_stop.IsCancellationRequested)
        {
            return (null, true);
        }
    }

    private async Task<(byte[]? Body, bool TimedOut)> ReadBodyWithTimeoutAsync(Stream stream, HttpRequestHead head)
    {
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        bodyCts.CancelAfter(_options.RequestBodyTimeout);
        try
        {
            var body = await HttpRequestReader.ReadBodyAsync(
                stream, head, MaxBodyBytes, allowChunked: true, allowExpectContinue: true, bodyCts.Token).ConfigureAwait(false);
            return (body, false);
        }
        catch (OperationCanceledException) when (bodyCts.IsCancellationRequested && !_stop.IsCancellationRequested)
        {
            return (null, true);
        }
    }

    private void ReleaseIntakeGate()
    {
        try
        {
            _intakeGate.Release();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task DispatchAsync(Stream stream, JsonRpcRequest rpc, CancellationToken cancellationToken)
    {
        try
        {
            switch (rpc.Method)
            {
                case A2AMethods.SendMessage:
                    await WriteJsonAsync(stream, JsonRpcResponse.CreateJsonRpcResponse(rpc.Id,
                        await _server.SendMessageAsync(Require<SendMessageRequest>(rpc), null, cancellationToken)));
                    return;
                case A2AMethods.GetTask:
                    await WriteJsonAsync(stream, JsonRpcResponse.CreateJsonRpcResponse(rpc.Id,
                        await _server.GetTaskAsync(Require<GetTaskRequest>(rpc), null, cancellationToken)));
                    return;
                case A2AMethods.ListTasks:
                    await WriteJsonAsync(stream, JsonRpcResponse.CreateJsonRpcResponse(rpc.Id,
                        await _server.ListTasksAsync(Require<ListTasksRequest>(rpc), null, cancellationToken)));
                    return;
                case A2AMethods.CancelTask:
                    var cancelRequest = Require<CancelTaskRequest>(rpc);
                    // 先让真正在跑的 agent 停手, 再交给 SDK 改任务状态: SDK 那条路要与事件通知器抢锁,
                    // 而锁正被卡在 LLM 请求上的执行体持有, 两边对调就是一个谁都退不出来的等。
                    var agentStopped = _handler.CancelAgentForTask(cancelRequest.Id);
                    await WriteJsonAsync(stream, JsonRpcResponse.CreateJsonRpcResponse(rpc.Id,
                        await CancelTaskAsync(cancelRequest, agentStopped, cancellationToken)));
                    return;
                case A2AMethods.SendStreamingMessage:
                    await WriteStreamAsync(stream, rpc.Id, _server.SendStreamingMessageAsync(Require<SendMessageRequest>(rpc), null, cancellationToken), cancellationToken);
                    return;
                case A2AMethods.SubscribeToTask:
                    await WriteStreamAsync(stream, rpc.Id, _server.SubscribeToTaskAsync(Require<SubscribeToTaskRequest>(rpc), null, cancellationToken), cancellationToken);
                    return;
                default:
                    await WriteJsonAsync(stream, JsonRpcResponse.MethodNotFoundResponse(rpc.Id, $"unknown method: {rpc.Method}"));
                    return;
            }
        }
        catch (A2AException error)
        {
            await WriteJsonAsync(stream, JsonRpcResponse.CreateJsonRpcErrorResponse(rpc.Id, error));
        }
        catch (Exception error) when (error is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            await WriteJsonAsync(stream, JsonRpcResponse.InternalErrorResponse(rpc.Id, error.Message));
        }
    }

    /**
     * 取消任务。agent 已经被抢先停掉时, 执行体自己会把任务标成 canceled,
     * 于是 SDK 看到"已是终态"并报错 —— 那正是取消要的结果, 所以这里按成功返回该任务;
     * 其它终态(已完成/已失败)仍按错误上报。
     */
    private async Task<AgentTask> CancelTaskAsync(CancelTaskRequest request, bool agentStopped, CancellationToken cancellationToken)
    {
        try
        {
            return await _server.CancelTaskAsync(request, null, cancellationToken);
        }
        catch (A2AException)
        {
            // 只有"我们刚刚亲自停掉了 agent"才可能撞上这个终态: 执行体先一步把任务标成 canceled。
            // 对本来就已取消/已完成的任务, 错误照旧上报 —— 重复取消应当失败。
            if (!agentStopped)
                throw;
            var task = await _server.GetTaskAsync(new GetTaskRequest { Id = request.Id }, null, cancellationToken);
            if (task.Status.State == TaskState.Canceled)
                return task;
            throw;
        }
    }

    private static T Require<T>(JsonRpcRequest rpc)
    {
        if (rpc.Params is not { } parameters)
            throw new A2AException($"method {rpc.Method} requires params", A2AErrorCode.InvalidParams);
        return parameters.Deserialize<T>(Json)
            ?? throw new A2AException($"invalid params for {rpc.Method}", A2AErrorCode.InvalidParams);
    }

    private static async Task WriteStreamAsync(Stream stream, JsonRpcId id, IAsyncEnumerable<StreamResponse> events, CancellationToken cancellationToken)
    {
        await HttpResponse.WriteHeadAsync(stream, HttpStatus.Ok, "text/event-stream", null, "", cancellationToken).ConfigureAwait(false);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
        await foreach (var streamEvent in events.WithCancellation(cancellationToken))
        {
            var frame = JsonRpcResponse.CreateJsonRpcResponse(id, streamEvent);
            await writer.WriteAsync($"data: {JsonSerializer.Serialize(frame, Json)}\n\n");
            await writer.FlushAsync();
        }
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task WriteJsonAsync(Stream stream, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        return HttpResponse.WriteAsync(stream, HttpStatus.Ok, bytes, HttpResponse.Json, "", _stop.Token);
    }

    private bool IsAuthorized(HttpRequestHead request)
    {
        if (_authToken is null)
            return true;
        var header = request.Header("Authorization");
        if (header is null || !header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        var presented = Encoding.UTF8.GetBytes(header[BearerPrefix.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(presented, _authToken);
    }

    /** Wildcards and unspecified addresses bind every interface, so only literal loopback names count. */
    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    private async Task TryFailAsync(Stream stream, HttpStatus status, string message)
    {
        try
        {
            await HttpResponse.WriteTextAsync(stream, status, message, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static IPAddress BindAddress(string host)
    {
        if (host is "+" or "*")
            return IPAddress.Any;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        return IPAddress.TryParse(host.Trim('[', ']'), out var address) ? address : Dns.GetHostAddresses(host)[0];
    }

    private static AgentCard BuildCard(string url, A2aHostOptions options)
    {
        var skill = options.Skill;
        return new AgentCard
        {
            Name = "deepseek-harness",
            Description = "DeepSeek Harness agent exposed over the A2A protocol",
            Version = typeof(A2aHost).Assembly.GetName().Version?.ToString() ?? "0.0.1",
            SupportedInterfaces = [new AgentInterface { Url = url, ProtocolBinding = "JSONRPC", ProtocolVersion = "1.0" }],
            Capabilities = new AgentCapabilities { Streaming = true, PushNotifications = false },
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            Skills = [new AgentSkill { Id = skill.Id, Name = skill.Name, Description = skill.Description, Tags = [.. skill.EffectiveTags] }],
        };
    }
}
