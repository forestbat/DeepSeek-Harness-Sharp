using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Dsh.Subprocess;
using Dsh.Tools;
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
