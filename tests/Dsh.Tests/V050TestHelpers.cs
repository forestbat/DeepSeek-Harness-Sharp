using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Subprocess;
using Dsh.Tools;
using Dsh.Workspace;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Dsh.Tests;

internal static class V050TestHelpers
{
    public static IDisposable NoopDisposable { get; } = new NoopDisposableImpl();

    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(10, cancellationToken);
    }

    public static string ComputeHmacHex(string secret, string payload)
    {
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash);
    }

    public static string[] TextSse(string text) =>
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        $$$$"""data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":{{{{JsonSerializer.Serialize(text)}}}}}}""",
        "",
        "event: content_block_stop",
        """data: {"type":"content_block_stop","index":0}""",
        "",
        "event: message_delta",
        """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":2}}""",
        "",
        "event: message_stop",
        """data: {"type":"message_stop"}""",
        "",
    ];

    public static string[] ToolCallSse(string callId, string toolName, string argumentsJson) =>
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        $$$$"""data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":{{{{JsonSerializer.Serialize(callId)}}}},"name":{{{{JsonSerializer.Serialize(toolName)}}}},"input":{}}}""",
        "",
        "event: content_block_delta",
        $$$$"""data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":{{{{JsonSerializer.Serialize(argumentsJson)}}}}}}""",
        "",
        "event: content_block_stop",
        """data: {"type":"content_block_stop","index":0}""",
        "",
        "event: message_delta",
        """data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":4}}""",
        "",
        "event: message_stop",
        """data: {"type":"message_stop"}""",
        "",
    ];

    public static async Task<JsonElement> ExecuteToolAsync(ToolRuntime tools, string name, string argumentsJson)
    {
        var result = await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = name,
            Arguments = JsonDocument.Parse(argumentsJson).RootElement,
            RawArguments = argumentsJson,
            Signal = TestContext.Current.CancellationToken,
        });
        var success = Assert.IsType<ToolExecutionResult.Success>(result);
        return success.Value;
    }

    private sealed class NoopDisposableImpl : IDisposable
    {
        public void Dispose() { }
    }

    public static Context CreateScriptedLlmContext(Func<GenerateOptions, CancellationToken, Task<string>> respond)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var llm = new LlmRuntime(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        llm.RegisterAdapter(["test-provider"], new AsyncScriptedAdapter("test-provider", respond));
        return ctx;
    }

    public static async Task WriteA2aTaskRpcAsync(
        HttpContext http,
        JsonNode id,
        string taskId,
        string contextId,
        string state,
        string? text,
        CancellationToken ct,
        bool wrapInTask = true)
    {
        var parts = text is null ? new JsonArray() : new JsonArray { new JsonObject { ["text"] = text } };
        var taskObj = new JsonObject
        {
            ["id"] = taskId,
            ["contextId"] = contextId,
            ["status"] = new JsonObject
            {
                ["state"] = state,
                ["message"] = new JsonObject
                {
                    ["role"] = "ROLE_AGENT",
                    ["messageId"] = $"msg-{Guid.NewGuid():N}",
                    ["parts"] = parts,
                },
            },
        };
        var response = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = wrapInTask ? new JsonObject { ["task"] = taskObj } : taskObj,
        };
        http.Response.ContentType = "application/json";
        await http.Response.WriteAsync(response.ToJsonString(), ct);
    }

    private sealed class AsyncScriptedAdapter(
        string provider,
        Func<GenerateOptions, CancellationToken, Task<string>> respond) : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new(provider, provider);
        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override async IAsyncEnumerable<StreamChunk> Stream(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var text = await respond(options, cancellationToken);
            yield return new StreamChunk.BlockStart(0, "text");
            yield return new StreamChunk.TextDelta(0, text);
            yield return new StreamChunk.BlockEnd(0, new TextBlock(text));
            yield return new StreamChunk.Finish(new FinishReason.Stop());
        }
    }
}

internal sealed class V050MockDeepSeekServer : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly Func<string, (int StatusCode, IReadOnlyList<string> Lines)> _script;

    private V050MockDeepSeekServer(Func<string, (int StatusCode, IReadOnlyList<string> Lines)> script)
    {
        _script = script;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _application = builder.Build();
        _application.Run(Serve);
    }

    public static Task<V050MockDeepSeekServer> StartAsync(
        Func<string, IReadOnlyList<string>> script,
        CancellationToken cancellationToken = default)
        => StartAsync(body => (StatusCodes.Status200OK, script(body)), cancellationToken);

    public static async Task<V050MockDeepSeekServer> StartAsync(
        Func<string, (int StatusCode, IReadOnlyList<string> Lines)> script,
        CancellationToken cancellationToken = default)
    {
        var server = new V050MockDeepSeekServer(script);
        try
        {
            var effectiveCt = cancellationToken == default ? TestContext.Current.CancellationToken : cancellationToken;
            await server._application.StartAsync(effectiveCt);
            server.Port = new Uri(server._application.Urls.Single()).Port;
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public int Port { get; private set; }
    public string BaseUrl => $"http://127.0.0.1:{Port}";
    public List<string> RequestBodies { get; } = [];

    private async Task Serve(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        lock (RequestBodies)
            RequestBodies.Add(body);
        var (statusCode, lines) = _script(body);
        if (statusCode >= StatusCodes.Status400BadRequest)
        {
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = "application/json";
            var payload = JsonSerializer.Serialize(new { error = new { message = lines.FirstOrDefault() ?? "bad request" } });
            await context.Response.WriteAsync(payload, context.RequestAborted);
            return;
        }

        context.Response.ContentType = "text/event-stream";
        foreach (var line in lines)
        {
            var bytes = Encoding.UTF8.GetBytes($"{line}\n");
            await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
    }

    public ValueTask DisposeAsync() => _application.DisposeAsync();
}

internal sealed class V050AgentRuntimeHarness : IDisposable
{
    private readonly List<IDisposable> _disposables = [];

    public Context Ctx { get; } = new();
    public HarnessHome Home { get; }
    public DshPaths Paths { get; }
    public SessionStore Sessions { get; }
    public ToolRuntime Tools { get; }
    public AgentRegistry Agents { get; }
    public ISessionPersistence SessionPersistence { get; }
    public JsonAgentProfileStore ProfileStore { get; }
    public JsonOfflineMailboxStore MailboxStore { get; }
    public PersistentAgentManager Manager { get; }
    public AgentMessageBus Bus { get; }
    public AgentExecutionRouter Router { get; }
    public string WorkspaceDir { get; }

    public V050AgentRuntimeHarness(
        string root,
        string? llmBaseUrl = null,
        bool useDatabase = false)
    {
        Home = HarnessHome.Resolve(Path.Combine(root, "home"));
        WorkspaceDir = Path.Combine(root, "workspace");
        Directory.CreateDirectory(Home.Root);
        Directory.CreateDirectory(WorkspaceDir);
        Paths = DshPaths.Default(Home.Root);
        Ctx.SetOwn(DshPaths.PropName, Paths);
        Ctx.SetOwn("harnessOptions", new HarnessOptions(Home));

        Sessions = new SessionStore(Ctx);
        _ = new SessionProjectionRegistry(Ctx);
        _ = new SystemPrompt(Ctx, new SystemPromptConfig());
        Tools = new ToolRuntime(Ctx);
        var llm = new LlmRuntime(Ctx);
        Agents = new AgentRegistry(Ctx);

        if (useDatabase)
        {
            var db = new DatabaseSessionPersistence(Path.Combine(Paths.SessionsPath, "sessions.db"), warn: _ => { });
            SessionPersistence = db;
            _disposables.Add(db);
        }
        else
        {
            var jsonl = new JsonlSessionPersistence(Paths.SessionsPath);
            SessionPersistence = jsonl;
            _disposables.Add(jsonl);
        }
        Ctx.Provide(ISessionPersistence.ServiceName, SessionPersistence);
        _disposables.Add(Dsh.Persistence.PersistenceWiring.WirePersistence(Ctx, SessionPersistence));

        var agentsRoot = Paths.Path("agents");
        ProfileStore = new JsonAgentProfileStore(Ctx, agentsRoot);
        _disposables.Add(ProfileStore);
        MailboxStore = new JsonOfflineMailboxStore(Ctx, agentsRoot);

        _ = new AgentLoop(ctx: Ctx, persistenceFor: _ => SessionPersistence);
        Manager = new PersistentAgentManager(Ctx);
        _disposables.Add(Manager);
        Bus = new AgentMessageBus(Ctx);
        _disposables.Add(Bus);
        Router = new AgentExecutionRouter(Ctx);
        _disposables.Add(AgentCoordinationTools.Register(Ctx));

        if (llmBaseUrl is not null)
        {
            var connection = new Dsh.Llm.DeepSeek.DeepSeekConnectionOptions(
                llmBaseUrl,
                "TEST_KEY",
                new Dsh.Llm.DeepSeek.RequestDefaults(),
                Dsh.Llm.DeepSeek.DeepSeekConnectionOptions.DefaultMaxTokens,
                Dsh.Llm.DeepSeek.DeepSeekConnectionOptions.DefaultContextWindowValue,
                [new ProviderModelSpec("test-model", SystemPromptUpdate: SystemPromptUpdateModes.InHistory)],
                new Dsh.Llm.DeepSeek.DeepSeekModelListing([new Dsh.Llm.DeepSeek.DeepSeekListedModel("test-model")]),
                Dsh.Llm.DeepSeek.DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
                ResolvedRetryPolicy.Resolve(null, "test"));
            var adapter = new Dsh.Llm.DeepSeek.DeepSeekAdapter("test-provider", new Dsh.Llm.DeepSeek.DeepSeekAdapterOptions
            {
                Options = () => connection,
                ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.Bearer)),
                ResolveUserId = () => "test-user",
            });
            llm.RegisterAdapter(["test-provider"], adapter);
        }
    }

    public void Track(IDisposable disposable) => _disposables.Add(disposable);

    public void Dispose()
    {
        for (var index = _disposables.Count - 1; index >= 0; index--)
            _disposables[index].Dispose();
    }
}

internal sealed class MemoryMachineCatalog(params MachineSpec[] machines) : IMachineCatalog
{
    private readonly FleetConfig _config = new([.. machines], new DeploySettings());

    public string FilePath => "memory://fleet";
    public FleetConfig Load() => _config;
    public void Save(FleetConfig config) { }
    public bool Remove(string name) => false;
    public void Validate(IReadOnlyList<MachineSpec> list) { }
}

internal sealed class TestFleetClient(
    Func<CancellationToken, Task>? waitSettled = null,
    params IWorkspaceMachine[] machines) : IWorkspaceClient
{
    public TestFleetClient(params IWorkspaceMachine[] machines)
        : this(null, machines)
    {
    }

    public Task WhenDisposed => Task.CompletedTask;
    public event Action? Changed;
    public IReadOnlyList<IWorkspaceMachine> Machines => machines;
    public IWorkspaceMachine? Find(string name)
        => machines.FirstOrDefault(m => string.Equals(m.Machine.Name, name, StringComparison.Ordinal));
    public void Start() => Changed?.Invoke();
    public Task WaitSettledAsync(CancellationToken cancellationToken)
        => waitSettled?.Invoke(cancellationToken) ?? Task.CompletedTask;
    public IReadOnlyList<FleetMachineStatus> Statuses() => [];
    public IReadOnlyList<FleetSession> Sessions() => [];
    public IReadOnlyList<FleetMachineGroup> Groups() => [];
    public IReadOnlyList<FleetPendingItem> Pending() => [];
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal class TestFleetMachine(
    MachineSpec spec,
    IWorkspaceHost? host,
    MachineConnectionState state = MachineConnectionState.Connected,
    bool hangWaitConnected = false,
    Func<IReadOnlyList<RemoteSessionSummary>>? sessions = null) : IWorkspaceMachine
{
    public MachineSpec Machine { get; } = spec;
    public MachineConnectionState State { get; } = state;
    public string? Detail => State == MachineConnectionState.Connected ? null : "unreachable";
    public HostInfo? Info => State == MachineConnectionState.Connected
        ? new(HostProtocol.Version, "1.0.0", "linux", "/tmp/remote-home")
        : null;
    public HostHelloResponse? Hello => host?.Hello;
    public IReadOnlyList<RemoteSessionSummary> Sessions => sessions?.Invoke() ?? [];
    public RemotePendingList Pending => new([], []);
    public RemoteNotifyPage? Notifications => null;
    public int UnreadNotifications => 0;
    public IWorkspaceMachineNetwork Network => throw new NotSupportedException();
    public event Action<IWorkspaceMachine>? StateChanged { add { } remove { } }
    public event Action<IWorkspaceMachine>? SessionsChanged { add { } remove { } }
    public event Action<IWorkspaceMachine>? SubagentsChanged { add { } remove { } }
    public event Action<IWorkspaceMachine>? PendingChanged { add { } remove { } }
    public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged { add { } remove { } }
    public void Start() { }
    public void RequestReconnect() { }
    public IWorkspaceHost? CurrentClient => State == MachineConnectionState.Connected ? host : null;
    public Task WaitSettledAsync(CancellationToken cancellationToken)
        => hangWaitConnected ? Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken) : Task.CompletedTask;
    public Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
    {
        if (hangWaitConnected)
        {
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken)
                .ContinueWith<WorkspaceHostLease>(_ => throw new OperationCanceledException(cancellationToken), cancellationToken);
        }
        if (host is null)
            throw new InvalidOperationException("offline");
        return Task.FromResult(new WorkspaceHostLease(host, cancellationToken, Task.CompletedTask));
    }
    public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
        => host is not null ? host.SubscribeAsync(sessionId, fromSeq, cancellationToken) : throw new NotSupportedException();
    public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
        Func<IWorkspaceHost, CancellationToken, Task>? prepare = null) => throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal abstract class InMemoryWorkspaceHost : IWorkspaceHost
{
    protected readonly Dictionary<string, List<SessionEvent>> Events = new(StringComparer.Ordinal);
    protected readonly List<RemoteSessionSummary> Summaries = [];

    public IReadOnlyList<RemoteSessionSummary> AllSummaries => Summaries;
    public virtual HostHelloResponse Hello { get; } = new(true, HostProtocol.Version, "1.0.0", null, []);
    public virtual bool Supports(string capability) => false;
    public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);
    public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new HostInfo(HostProtocol.Version, "1.0.0", "linux", "/tmp/remote-home"));
    public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    public virtual IWorkspaceAgents Agent => throw new NotSupportedException();
    public virtual T? GetCapability<T>() where T : class => null;
    public IWorkspaceFiles Files => throw new NotSupportedException();
    public IWorkspaceGit Git => throw new NotSupportedException();
    public IWorkspaceNotifications Notifications => throw new NotSupportedException();
    public virtual IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
    public virtual IWorkspacePlugins Plugins => throw new NotSupportedException();
    public IWorkspaceNetwork Network => throw new NotSupportedException();
    public IWorkspaceTerminals Pty => throw new NotSupportedException();
    public virtual IWorkspaceSoftware Software => throw new NotSupportedException();

    public virtual Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        lock (Events)
            return Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([.. Summaries]);
    }

    public virtual Task<RemoteSessionSummary> CreateSessionAsync(
        RemoteSessionCreateRequest request,
        CancellationToken cancellationToken = default)
        => CreateSessionAsync(request.Cwd, cancellationToken, request.Route, request.Provider);

    public virtual Task<RemoteSessionSummary> CreateSessionAsync(
        string cwd,
        CancellationToken cancellationToken = default,
        RemoteModelRoute? route = null,
        RemoteProviderSpec? provider = null)
    {
        var id = $"sess-{Guid.NewGuid():N}";
        var summary = new RemoteSessionSummary(id, cwd, HostSessionStatuses.Idle, 0, id, null, 0);
        lock (Events)
        {
            Summaries.Add(summary);
            Events[id] = [];
        }
        return Task.FromResult(summary);
    }

    public virtual Task<RemoteSessionSummary> ResumeSessionAsync(
        string sessionId,
        CancellationToken cancellationToken = default,
        RemoteModelRoute? route = null,
        RemoteProviderSpec? provider = null)
    {
        lock (Events)
            return Task.FromResult(Summaries.First(s => s.SessionId == sessionId));
    }

    public virtual Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        => GetSessionSnapshotFromAsync(sessionId, 0, cancellationToken);

    public virtual Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default)
    {
        lock (Events)
        {
            var list = Events.TryGetValue(sessionId, out var existing) ? existing : [];
            var slice = fromEvent == 0 ? list.ToList() : list.Where(ev => ev.Seq >= fromEvent).ToList();
            return Task.FromResult(new RemoteSessionSnapshot(
                new SessionHeader { Version = 0, Id = SessionId.Create(sessionId), CreatedAt = 0, IsSeeded = false },
                slice,
                list.Count));
        }
    }

    public virtual async IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(
        string sessionId,
        long fromSeq,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        List<SessionEvent> snapshot;
        lock (Events)
            snapshot = Events.TryGetValue(sessionId, out var existing) ? existing.Where(e => e.Seq >= fromSeq).ToList() : [];
        foreach (var ev in snapshot)
            yield return new RemoteSessionEvent(sessionId, ev);
    }

    public virtual Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public virtual Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, string? messageId, CancellationToken cancellationToken = default)
        => SendMessageAsync(sessionId, text, images, cancellationToken);

    public virtual Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
    public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => Task.FromResult(false);
    public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => Task.FromResult(false);
    public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(new RemotePendingList([], []));
    public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => ListSessionsAsync(cancellationToken);
    public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

internal sealed class TestA2aServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestA2aServer(WebApplication app) => _app = app;

    public string BaseUrl { get; private set; } = "";

    public static async Task<TestA2aServer> StartAsync(
        Func<HttpContext, string, Task>? onCard = null,
        Func<HttpContext, JsonNode, string, JsonObject, Task>? onRpc = null,
        string cardName = "test-a2a",
        CancellationToken cancellationToken = default)
    {
        var effectiveCt = cancellationToken == default ? TestContext.Current.CancellationToken : cancellationToken;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var server = new TestA2aServer(app);
        app.Run(async http =>
        {
            if (http.Request.Path.Value?.EndsWith("/.well-known/agent-card.json", StringComparison.Ordinal) == true)
            {
                if (onCard is not null)
                {
                    await onCard(http, server.BaseUrl);
                    return;
                }
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "{{cardName}}",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{server.BaseUrl}}","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, effectiveCt);
                return;
            }
            if (onRpc is null)
                return;
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(effectiveCt);
            var doc = JsonNode.Parse(body)!.AsObject();
            var id = doc["id"]!.DeepClone();
            var method = doc["method"]?.GetValue<string>() ?? "";
            await onRpc(http, id, method, doc);
        });
        await app.StartAsync(effectiveCt);
        server.BaseUrl = app.Urls.Single();
        return server;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}

internal sealed class AcpPeerFixture : IAsyncDisposable
{
    public string DirectoryPath { get; }
    public string ScriptPath { get; }
    public string PromptLogPath { get; }

    private AcpPeerFixture(string directoryPath, string scriptPath, string promptLogPath)
    {
        DirectoryPath = directoryPath;
        ScriptPath = scriptPath;
        PromptLogPath = promptLogPath;
    }

    public Dictionary<string, string> Metadata() => new()
    {
        ["executable"] = "/bin/sh",
        ["arguments"] = ScriptPath,
    };

    public static async Task<AcpPeerFixture> CreateAsync(
        string prefix,
        string sessionId,
        string promptHandlerBody,
        CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken == default ? TestContext.Current.CancellationToken : cancellationToken;
        var dir = Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-tmp", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var scriptPath = Path.Combine(dir, "acp-peer.sh");
        var promptLog = Path.Combine(dir, "prompts.log");
        var script = """
            #!/bin/sh
            dir=$(dirname "$0")
            while IFS= read -r line; do
              id=${line#*\"id\":}
              id=${id%%,*}
              id=${id%%\}*}
              case "$line" in
                *'"method":"initialize"'*)
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":1,"agentCapabilities":{}}}\n' "$id"
                  ;;
                *'"method":"session/new"'*)
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"sessionId":"__SESSION_ID__"}}\n' "$id"
                  ;;
                *'"method":"session/prompt"'*)
            __PROMPT_HANDLER__
                  ;;
              esac
            done
            """
            .Replace("__SESSION_ID__", sessionId, StringComparison.Ordinal)
            .Replace("__PROMPT_HANDLER__", promptHandlerBody, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script.ReplaceLineEndings("\n"), ct);
        return new AcpPeerFixture(dir, scriptPath, promptLog);
    }

    public ValueTask DisposeAsync()
    {
        if (Directory.Exists(DirectoryPath))
            Directory.Delete(DirectoryPath, recursive: true);
        return ValueTask.CompletedTask;
    }
}
