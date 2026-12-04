using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dsh.Boot;
using Dsh.Checkpoints;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Sdk;
using Dsh.Agent;

namespace Dsh.Tests;

public sealed class SdkTests
{
    /** 组合整个插件目录(含各语言 adapter 的探测)要按加载时间给预算, 与传输层的 5 秒不是一回事。 */
    private const int CompositionTimeoutMilliseconds = 60_000;

    /** 零配置不兜底后,SDK 测试需要显式 provider 配置;baseUrl 指向回环端口避免真实网络请求。 */
    private static void WriteProviderSettings(string home)
    {
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, "settings.yaml"), """
            global_default_model: deepseek-official/deepseek-v4-flash
            providers:
              deepseek-official:
                type: openai-compatible
                options:
                  baseUrl: http://127.0.0.1:9
                  apiKey: sk-test
                models:
                  deepseek-v4-flash: {}
            """);
    }

    private static async Task<string> CreateProjectAsync(string home)
    {
        var project = Path.Combine(home, "project");
        Directory.CreateDirectory(project);
        await File.WriteAllTextAsync(Path.Combine(project, "checkpoint-input.txt"), "checkpoint input", TestContext.Current.CancellationToken);
        await new ShadowGit(Path.Combine(project, ".git"), project).InitAsync(TestContext.Current.CancellationToken);
        return project;
    }

    [Fact(Timeout = 5000)]
    public async Task Transport_HandlesIncomingRequestAndWritesResponse()
    {
        var input = new StringReader("""
            {"jsonrpc":"2.0","id":"1","method":"echo","params":{"value":"ok"}}
            """);
        var output = new JsonRpcLineCapture();
        await using var transport = new JsonRpcLineTransport(input, output);
        transport.RequestHandler = (method, parameters) =>
        {
            Assert.Equal("echo", method);
            var value = parameters!.Value.GetProperty("value").GetString();
            return Task.FromResult<object?>(new Dictionary<string, object?> { ["echo"] = value });
        };
        transport.Start();
        using var document = await output.NextMessageAsync(TestContext.Current.CancellationToken);
        Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal("1", document.RootElement.GetProperty("id").GetString());
        Assert.Equal("ok", document.RootElement.GetProperty("result").GetProperty("echo").GetString());
        await transport.StopAsync();
    }

    [Fact(Timeout = 5000)]
    public async Task Transport_OversizedLine_GetsErrorAndClosesWithoutReadingFurther()
    {
        const int oversizedLineChars = 2 * 1024 * 1024;
        var input = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(
            $"{EchoRequest("1")}\r\n{EchoRequest("2")}\n{new string('x', oversizedLineChars)}\n{EchoRequest("3")}\n")));
        var output = new StringWriter();
        var handled = new List<string>();
        await using var transport = new JsonRpcLineTransport(input, output);
        transport.RequestHandler = (_, parameters) =>
        {
            handled.Add(parameters!.Value.GetProperty("value").GetString()!);
            return Task.FromResult<object?>(null);
        };

        transport.Start();
        await transport.WhenClosedAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(["1", "2"], handled);
        using var error = JsonDocument.Parse(output.ToString().TrimEnd().Split('\n')[^1]);
        Assert.Equal(JsonValueKind.Null, error.RootElement.GetProperty("id").ValueKind);
        Assert.Contains("exceeds", error.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    private static string EchoRequest(string value)
        => $$$"""{"jsonrpc":"2.0","id":"{{{value}}}","method":"echo","params":{"value":"{{{value}}}"}}""";

    [Fact]
    public async Task Transport_PreCancelledRequest_WritesNoFrame()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var output = new StringWriter();
        await using var transport = new JsonRpcLineTransport(new StringReader(""), output);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.RequestAsync("cancelled", cancellationToken: cancellation.Token));

        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task Transport_StopBeforeStart_FailsPendingCallsAndCompletesClosed()
    {
        await using var transport = new JsonRpcLineTransport(new StringReader(""), new StringWriter());
        var pending = transport.RequestAsync("pending", cancellationToken: TestContext.Current.CancellationToken);

        await transport.StopAsync();

        await Assert.ThrowsAsync<JsonRpcTransportClosedException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Null(await transport.Closed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<JsonRpcTransportClosedException>(() => transport.RequestAsync("after-close", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Transport_OutputFailure_FailsAllPendingCallsAndPreventsFurtherFrames()
    {
        var output = new FailingFlushWriter();
        await using var transport = new JsonRpcLineTransport(new StringReader(""), output);
        var first = transport.RequestAsync("first", cancellationToken: TestContext.Current.CancellationToken);
        output.FailFlush = true;

        var second = transport.RequestAsync("second", cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<IOException>(() => second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.IsType<IOException>(await transport.Closed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        var written = output.ToString();
        Assert.Throws<IOException>(() => transport.Notify("after-failure"));
        Assert.Equal(written, output.ToString());
    }

    [Fact]
    public async Task Transport_ClientRequestAndNotificationFlow()
    {
        var pair = new DuplexTransportPair();
        await using var serverTransport = pair.Server;
        await using var clientTransport = pair.Client;
        serverTransport.RequestHandler = (method, _) =>
        {
            Assert.Equal("initialize", method);
            return Task.FromResult<object?>(new Dictionary<string, object?> { ["ok"] = true });
        };
        serverTransport.Start();
        clientTransport.Start();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        clientTransport.NotificationHandler = (method, parameters) =>
        {
            if (method == "session.event")
                received.TrySetResult(parameters!.Value.GetProperty("sessionId").GetString()!);
        };

        var result = await clientTransport.RequestAsync("initialize", new { cwd = "C:\\work", provider = "p", model = "m" }, TestContext.Current.CancellationToken);
        using var resultDocument = JsonDocument.Parse(((JsonElement)result!).GetRawText());
        Assert.True(resultDocument.RootElement.GetProperty("ok").GetBoolean());

        serverTransport.Notify("session.event", new { sessionId = "s1" });
        Assert.Equal("s1", await received.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken));

        var requestLines = pair.ClientWriter.WrittenLines;
        Assert.Contains(requestLines, line => line.Contains("initialize"));

        await clientTransport.StopAsync();
        await serverTransport.StopAsync();
    }

    [Fact]
    public async Task SdkServer_InitializeAndPromptThroughCSharpClient()
    {
        var home = Path.Combine(AppContext.BaseDirectory, "sdk-test-home", Guid.NewGuid().ToString("N"));
        WriteProviderSettings(home);
        var project = await CreateProjectAsync(home);
        using (var app = await HarnessComposer.Compose(new HarnessOptions(new HarnessHome(home), project), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            var pair = new DuplexTransportPair();
            await using var serverTransport = pair.Server;
            await using var clientTransport = pair.Client;
            var server = new HarnessSdkServer(app.Ctx, serverTransport);
            serverTransport.RequestHandler = server.HandleRequestAsync;
            serverTransport.Start();
            clientTransport.Start();
            await using var client = new HarnessClient(clientTransport);

            var initialize = await client.InitializeAsync(new InitializeParams(
                project,
                "deepseek-official",
                "deepseek-v4-flash"));
            Assert.Equal("deepseek-harness-sdk-runtime", initialize.ServerInfo.Name);

            var messageId = await client.PromptAsync("session-1", [new TextBlock("hello")]);
            Assert.False(string.IsNullOrWhiteSpace(messageId));

            var sessions = app.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
            var session = sessions.Get(SessionId.Create("session-1"));
            Assert.NotNull(session);

            await client.RequestAsync(SdkMethods.Shutdown);
            await clientTransport.StopAsync();
            await serverTransport.StopAsync();
        }
        TempTree.DeleteOnce(home);
    }

    [Fact]
    public async Task SdkServer_ServiceGateway_CallsServices()
    {
        var home = Path.Combine(AppContext.BaseDirectory, "sdk-test-home", Guid.NewGuid().ToString("N"));
        WriteProviderSettings(home);
        using (var app = await HarnessComposer.Compose(new HarnessOptions(new HarnessHome(home), Directory.GetCurrentDirectory()), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            var pair = new DuplexTransportPair();
            await using var serverTransport = pair.Server;
            var server = new HarnessSdkServer(app.Ctx, serverTransport);

            var providersResult = await server.HandleRequestAsync(SdkMethods.ServiceCall,
                JsonSerializer.SerializeToElement(new ServiceCallParams("llm", "ListProviders"), DshJson.Options));
            var providers = (JsonElement)providersResult!;
            Assert.Contains(providers.EnumerateArray(), entry => entry.GetProperty("id").GetString() == "deepseek-official");

        }
        TempTree.DeleteOnce(home);
    }

    [Fact]
    public async Task SdkServer_EmitsSessionEventNotificationToCSharpClient()
    {
        var home = Path.Combine(AppContext.BaseDirectory, "sdk-test-home", Guid.NewGuid().ToString("N"));
        WriteProviderSettings(home);
        var project = await CreateProjectAsync(home);
        using (var app = await HarnessComposer.Compose(new HarnessOptions(new HarnessHome(home), project), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            var pair = new DuplexTransportPair();
            await using var serverTransport = pair.Server;
            await using var clientTransport = pair.Client;
            var server = new HarnessSdkServer(app.Ctx, serverTransport);
            serverTransport.RequestHandler = server.HandleRequestAsync;
            serverTransport.Start();
            clientTransport.Start();
            await using var client = new HarnessClient(clientTransport);
            var subscription = client.Subscribe((method, _) => method == SdkMethods.SessionEvent);

            await client.InitializeAsync(new InitializeParams(
                project,
                "deepseek-official",
                "deepseek-v4-flash"));
            await client.PromptAsync("session-event-test", [new TextBlock("hello")]);

            var notification = await subscription.NextAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.Equal(SdkMethods.SessionEvent, notification.Method);
            var parameters = notification.Parameters!.Value;
            Assert.Equal("session-event-test", parameters.GetProperty("sessionId").GetString());
            Assert.True(parameters.GetProperty("event").ValueKind == JsonValueKind.Object);

            subscription.Dispose();
            await client.RequestAsync(SdkMethods.Shutdown);
            await clientTransport.StopAsync();
            await serverTransport.StopAsync();
        }
        TempTree.DeleteOnce(home);
    }

    [Fact(Timeout = CompositionTimeoutMilliseconds)]
    public async Task SdkServer_ShutdownWaitsForCancelledPromptBeforeReleasingSession()
    {
        var home = Path.Combine(AppContext.BaseDirectory, "sdk-test-home", Guid.NewGuid().ToString("N"));
        WriteProviderSettings(home);
        var project = await CreateProjectAsync(home);
        using (var app = await HarnessComposer.Compose(new HarnessOptions(new HarnessHome(home), project), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var detach = app.Ctx.OnWaterfall<AgentRequestNotification>(async (notification, next) =>
            {
                requestStarted.TrySetResult();
                try
                {
                    await release.Task.WaitAsync(notification.Payload.Signal);
                }
                finally
                {
                    cancellationObserved.TrySetResult();
                    await release.Task;
                }
                return await next();
            }, new EventOptions { Global = true });
            var pair = new DuplexTransportPair();
            await using var serverTransport = pair.Server;
            await using var clientTransport = pair.Client;
            var server = new HarnessSdkServer(app.Ctx, serverTransport);
            serverTransport.RequestHandler = server.HandleRequestAsync;
            serverTransport.Start();
            clientTransport.Start();
            await using var client = new HarnessClient(clientTransport);
            await client.InitializeAsync(new InitializeParams(
                project,
                "deepseek-official",
                "deepseek-v4-flash"));
            var agents = app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            var sessions = app.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
            var id = SessionId.Create("session-shutdown-test");
            IAgent? agent = null;
            Task<Dictionary<string, object?>>? shutdown = null;
            Task<Dictionary<string, object?>>? concurrentShutdown = null;
            try
            {
                await client.PromptAsync(id.Value, [new TextBlock("hello")]);
                await requestStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
                agent = Assert.IsType<AgentLoopAgent>(agents.Get(id));
                shutdown = server.ShutdownAsync();
                await cancellationObserved.Task.WaitAsync(TestContext.Current.CancellationToken);
                concurrentShutdown = server.ShutdownAsync();

                Assert.False(shutdown.IsCompleted);
                Assert.False(concurrentShutdown.IsCompleted);
                Assert.Same(agent, agents.Get(id));
                Assert.Same(agent.Session, sessions.Get(id));
            }
            finally
            {
                release.TrySetResult();
                if (shutdown is not null)
                    await shutdown.WaitAsync(TestContext.Current.CancellationToken);
                if (concurrentShutdown is not null)
                    await concurrentShutdown.WaitAsync(TestContext.Current.CancellationToken);
                if (agent is not null)
                    await agent.WhenIdle().WaitAsync(TestContext.Current.CancellationToken);
                detach();
            }

            Assert.Null(agents.Get(id));
            Assert.Null(sessions.Get(id));
            var persistence = app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!;
            using (var persisted = persistence.Open(id, SessionAccess.Read))
            {
                var turnEnd = Assert.Single(persisted.Read().Select(entry => entry.Data).OfType<TurnEndPayload>());
                var aborted = Assert.IsType<TurnEndReason.Aborted>(turnEnd.Reason);
                Assert.IsType<AgentCancelCause.Disposed>(aborted.Reason);
            }
            await clientTransport.StopAsync();
            await serverTransport.StopAsync();
        }
        TempTree.DeleteOnce(home);
    }

    [Fact(Timeout = CompositionTimeoutMilliseconds)]
    public async Task SdkServer_AcceptsTsWireInitializeRequest()
    {
        var home = Path.Combine(AppContext.BaseDirectory, "sdk-test-home", Guid.NewGuid().ToString("N"));
        WriteProviderSettings(home);
        using (var app = await HarnessComposer.Compose(new HarnessOptions(new HarnessHome(home), Directory.GetCurrentDirectory()), global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime))
        {
            var input = new StringReader("""
                {"jsonrpc":"2.0","id":"1","method":"initialize","params":{"cwd":"C:\\work","provider":"deepseek-official","model":"deepseek-v4-flash"}}
                """);
            var output = new JsonRpcLineCapture();
            await using var transport = new JsonRpcLineTransport(input, output);
            var server = new HarnessSdkServer(app.Ctx, transport);
            transport.RequestHandler = server.HandleRequestAsync;
            transport.Start();
            using var document = await output.NextMessageAsync(TestContext.Current.CancellationToken);
            Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal("1", document.RootElement.GetProperty("id").GetString());
            Assert.Equal("deepseek-harness-sdk-runtime",
                document.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
            await transport.StopAsync();
        }
        TempTree.DeleteOnce(home);
    }

    [Fact]
    public async Task SdkServer_ServiceCall_AwaitsGenericValueTask()
    {
        var (server, transport, _) = ProbeServer();
        await using var lifetime = transport;

        var result = await server.ServiceCallAsync(new ServiceCallParams(SdkProbeService.Name, nameof(SdkProbeService.CountAsync)));

        Assert.Equal(SdkProbeService.Count, ((JsonElement)result!).GetInt32());
    }

    [Fact]
    public async Task SdkServer_ServiceCall_RejectsMethodsNotDeclaredRemoteCallable()
    {
        var (server, transport, probe) = ProbeServer();
        await using var lifetime = transport;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.ServiceCallAsync(new ServiceCallParams(SdkProbeService.Name, nameof(SdkProbeService.Reset))));

        Assert.False(probe.ResetCalled);
    }

    [Fact]
    public async Task SdkServer_ServiceCall_AllowsMethodsOfRemoteCallableInterface()
    {
        var (server, transport, _) = ProbeServer();
        await using var lifetime = transport;

        var result = await server.ServiceCallAsync(new ServiceCallParams(SdkProbeService.Name, nameof(ISdkProbeQueries.Describe)));

        Assert.Equal(SdkProbeService.Description, ((JsonElement)result!).GetString());
    }

    [Fact]
    public async Task SdkServer_ServiceCall_RejectsServiceOfInactiveOwner()
    {
        var ctx = new Dsh.Runtime.Context();
        var probe = new SdkProbeService();
        var activation = ctx.Plugin(Dsh.Runtime.PluginDefinition.From((pluginCtx, _) =>
        {
            pluginCtx.Provide(SdkProbeService.Name, probe);
            throw new InvalidOperationException("activation failed");
        }, "failing-probe"));
        await activation.WaitAsync();
        var pair = new DuplexTransportPair();
        await using var transport = pair.Server;
        var server = new HarnessSdkServer(ctx, transport);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            server.ServiceCallAsync(new ServiceCallParams(SdkProbeService.Name, nameof(ISdkProbeQueries.Describe))));
    }

    private static (HarnessSdkServer Server, JsonRpcLineTransport Transport, SdkProbeService Probe) ProbeServer()
    {
        var ctx = new Dsh.Runtime.Context();
        var probe = new SdkProbeService();
        ctx.Provide(SdkProbeService.Name, probe);
        var pair = new DuplexTransportPair();
        return (new HarnessSdkServer(ctx, pair.Server), pair.Server, probe);
    }

    [Dsh.Runtime.RemoteCallable]
    public interface ISdkProbeQueries
    {
        string Describe();
    }

    /** Test fixture service: exposes one whitelisted ValueTask<T> method, one whitelisted interface and one method without the marker. */
    public sealed class SdkProbeService : ISdkProbeQueries
    {
        public const string Name = "sdk-probe";
        public const int Count = 42;
        public const string Description = "sdk probe";

        public bool ResetCalled { get; private set; }

        [Dsh.Runtime.RemoteCallable]
        public ValueTask<int> CountAsync() => ValueTask.FromResult(Count);

        public string Describe() => Description;

        public void Reset() => ResetCalled = true;
    }

    private sealed class FailingFlushWriter : StringWriter
    {
        public bool FailFlush { get; set; }

        public override void Flush()
        {
            if (FailFlush)
                throw new IOException("output closed while flushing a frame");
        }
    }


    private sealed class DuplexTransportPair
    {
        private readonly Channel<string> _serverToClient = Channel.CreateUnbounded<string>();
        private readonly Channel<string> _clientToServer = Channel.CreateUnbounded<string>();

        public JsonRpcLineTransport Server { get; }
        public JsonRpcLineTransport Client { get; }
        public ChannelTextWriter ClientWriter { get; }
        private ChannelTextWriter ServerWriter { get; }

        public DuplexTransportPair()
        {
            ServerWriter = new ChannelTextWriter(_serverToClient);
            ClientWriter = new ChannelTextWriter(_clientToServer);
            Server = new JsonRpcLineTransport(
                new ChannelTextReader(_clientToServer),
                ServerWriter);
            Client = new JsonRpcLineTransport(
                new ChannelTextReader(_serverToClient),
                ClientWriter);
        }
    }

    private sealed class ChannelTextWriter(Channel<string> channel) : TextWriter
    {
        private readonly List<string> _writtenLines = [];
        private readonly Lock _sync = new();

        public IReadOnlyList<string> WrittenLines
        {
            get
            {
                lock (_sync)
                    return [.. _writtenLines];
            }
        }

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            lock (_sync)
                _writtenLines.Add(value ?? "");
            channel.Writer.TryWrite(value ?? "");
        }

        public override void Flush()
        {
        }
    }
}
