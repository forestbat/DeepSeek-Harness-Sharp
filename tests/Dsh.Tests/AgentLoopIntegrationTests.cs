using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Tools;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Dsh.Agent;

namespace Dsh.Tests;

public class AgentLoopIntegrationTests
{
    private const string TextOnlyModel = "text-only-model";

    private static readonly string[] SseTextOnly =
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
        "",
        "event: content_block_delta",
        """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}""",
        "",
        "event: content_block_delta",
        """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":" world"}}""",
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

    private static readonly string[] SseDone =
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"done"}}""",
        "",
        "event: content_block_stop",
        """data: {"type":"content_block_stop","index":0}""",
        "",
        "event: message_delta",
        """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}""",
        "",
        "event: message_stop",
        """data: {"type":"message_stop"}""",
        "",
    ];

    private static readonly string[] SseThinkingOnly =
    [
        "event: message_start",
        """data: {"type":"message_start","message":{"usage":{"input_tokens":10,"output_tokens":0}}}""",
        "",
        "event: content_block_start",
        """data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":""}}""",
        "",
        "event: content_block_delta",
        """data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Let's try registering with the shell. There may be"}}""",
        "",
        "event: content_block_stop",
        """data: {"type":"content_block_stop","index":0}""",
        "",
        "event: message_delta",
        """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":12}}""",
        "",
        "event: message_stop",
        """data: {"type":"message_stop"}""",
        "",
    ];

    private static string[] ToolUseSse(params (string Id, string Name, string InputJson)[] calls)
    {
        var lines = new List<string>
        {
            "event: message_start",
            """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
            "",
        };
        for (var index = 0; index < calls.Length; index++)
        {
            var (id, name, inputJson) = calls[index];
            lines.Add("event: content_block_start");
            lines.Add($$$"""data: {"type":"content_block_start","index":{{{index}}},"content_block":{"type":"tool_use","id":{{{System.Text.Json.JsonSerializer.Serialize(id)}}},"name":{{{System.Text.Json.JsonSerializer.Serialize(name)}}},"input":{{{inputJson}}} }}""");
            lines.Add("");
            lines.Add("event: content_block_stop");
            lines.Add($$"""data: {"type":"content_block_stop","index":{{index}}}""");
            lines.Add("");
        }
        lines.Add("event: message_delta");
        lines.Add("""data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":2}}""");
        lines.Add("");
        lines.Add("event: message_stop");
        lines.Add("""data: {"type":"message_stop"}""");
        lines.Add("");
        return [.. lines];
    }

    private sealed class MockDeepSeekServer : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly Func<string, IReadOnlyList<string>> _script;

        private MockDeepSeekServer(Func<string, IReadOnlyList<string>> script)
        {
            _script = script;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _application = builder.Build();
            _application.Run(Serve);
        }

        public static async Task<MockDeepSeekServer> StartAsync(Func<string, IReadOnlyList<string>> script)
        {
            var server = new MockDeepSeekServer(script);
            try
            {
                await server._application.StartAsync(TestContext.Current.CancellationToken);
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

        public string? LastRequestBody { get; private set; }

        private async Task Serve(HttpContext context)
        {
            if (context.Request.Path.Value?.EndsWith("/messages", StringComparison.Ordinal) != true)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            using var reader = new StreamReader(context.Request.Body);
            LastRequestBody = await reader.ReadToEndAsync(context.RequestAborted);
            context.Response.ContentType = "text/event-stream";
            foreach (var line in _script(LastRequestBody))
            {
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }

        public ValueTask DisposeAsync() => _application.DisposeAsync();
    }

    private sealed class HarnessFixture : IDisposable
    {
        public Context Ctx { get; }
        public SessionStore Sessions { get; }
        public ToolRuntime Tools { get; }
        public AgentRegistry Agents { get; }
        public AgentLoop Loop { get; }

        public HarnessFixture(string baseUrl, ResolvedRetryPolicy? retryPolicy = null, AgentLoopConfig? loopConfig = null, IReadOnlyList<string>? inputModalities = null)
        {
            Ctx = new Context();
            Sessions = new SessionStore(Ctx);
            _ = new SystemPrompt(Ctx, new SystemPromptConfig());
            Tools = new ToolRuntime(Ctx);
            var llm = new LlmRuntime(Ctx);
            Agents = new AgentRegistry(Ctx);
            Loop = new AgentLoop(Ctx, loopConfig);
            var connection = new Dsh.Llm.DeepSeek.DeepSeekConnectionOptions(
                baseUrl,
                "TEST_KEY",
                new Dsh.Llm.DeepSeek.RequestDefaults(),
                Dsh.Llm.DeepSeek.DeepSeekConnectionOptions.DefaultMaxTokens,
                Dsh.Llm.DeepSeek.DeepSeekConnectionOptions.DefaultContextWindowValue,
                [new ProviderModelSpec("test-model", SystemPromptUpdate: SystemPromptUpdateModes.InHistory),
                    new ProviderModelSpec(TextOnlyModel)],
                new Dsh.Llm.DeepSeek.DeepSeekModelListing(
                [
                    new Dsh.Llm.DeepSeek.DeepSeekListedModel("test-model", InputModalities: inputModalities),
                    new Dsh.Llm.DeepSeek.DeepSeekListedModel(TextOnlyModel),
                ]),
                Dsh.Llm.DeepSeek.DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
                retryPolicy ?? ResolvedRetryPolicy.Resolve(null, "test"));
            var adapter = new Dsh.Llm.DeepSeek.DeepSeekAdapter("test-provider", new Dsh.Llm.DeepSeek.DeepSeekAdapterOptions
            {
                Options = () => connection,
                ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
                ResolveUserId = () => "test-user",
            });
            llm.RegisterAdapter(["test-provider"], adapter);
        }

        public void Dispose() { }
    }


    [Fact]
    public async Task TextTurn_LogsFullEventSequence()
    {
        await using var server = await MockDeepSeekServer.StartAsync(_ => SseTextOnly);
        using var fixture = new HarnessFixture(server.BaseUrl);
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-test-1"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();

        var types = agent.Session.SnapshotEvents().Select(e => e.Type).Where(t => t != SessionEventTypes.AgentInboxSpliced).ToList();
        Assert.Equal(
            [
                SessionEventTypes.TurnStart,
                SessionEventTypes.StepStart,
                SessionEventTypes.SystemMessage,
                SessionEventTypes.UserMessage,
                SessionEventTypes.RequestHeader,
                SessionEventTypes.RequestContext,
                .. Enumerable.Repeat(SessionEventTypes.AssistantChunk, 6),
                SessionEventTypes.AssistantMessage,
                SessionEventTypes.StepEnd,
                SessionEventTypes.TurnEnd,
            ],
            types);

        var turnEnd = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<TurnEndPayload>().Single();
        Assert.IsType<TurnEndReason.Completed>(turnEnd.Reason);

        var assistant = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<AssistantMessagePayload>().Single();
        Assert.Equal("Hello world", string.Concat(assistant.Message.Content.OfType<TextBlock>().Select(b => b.Text)));
        Assert.Equal(new TokenUsage(10, 2, 12), assistant.Usage);

        var messages = agent.Session.DeriveMessages();
        Assert.Equal(3, messages.Count);
        Assert.Equal(MessageRole.System, messages[0].Role);
        Assert.Contains("test-model", server.LastRequestBody);
        Assert.Contains("environment_details", server.LastRequestBody);
        Assert.Contains("\"stream\":true", server.LastRequestBody);
    }

    [Fact]
    public async Task ToolCallTurn_ExecutesAndLoops()
    {
        var calls = 0;
        var scriptCalls = 0;
        await using var server = await MockDeepSeekServer.StartAsync(_ =>
        {
            scriptCalls++;
            return scriptCalls == 1
                ? ToolUseSse(("call_1", "echo", """{"text":"abc"}"""))
                : SseDone;
        });
        using var fixture = new HarnessFixture(server.BaseUrl);
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "echo",
            Description = "echo tool",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(
                new System.Text.Json.Nodes.JsonObject(),
                (_, value) => [new TextBlock(value.GetProperty("echo").GetString()!)]),
            Execute = (args, _) =>
            {
                calls++;
                var echoed = args.GetProperty("text").GetString()!;
                return Task.FromResult<object?>(new { echo = echoed });
            },
            IsConcurrencySafe = _ => true,
        });
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-test-2"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("echo please"));
        await agent.WhenIdle();

        Assert.Equal(1, calls);
        Assert.Equal(2, scriptCalls);
        var types = agent.Session.SnapshotEvents().Select(e => e.Type).ToList();
        Assert.Contains(SessionEventTypes.ToolCall, types);
        Assert.Contains(SessionEventTypes.ToolResult, types);
        var toolResult = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ToolResultPayload>().Single();
        Assert.False(toolResult.Message.Block.IsError);
        Assert.Equal("abc", Assert.IsType<TextBlock>(toolResult.Message.Block.Content[0]).Text);
        var turnEnd = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<TurnEndPayload>().Single();
        Assert.IsType<TurnEndReason.Completed>(turnEnd.Reason);
    }

    [Fact]
    public async Task ParallelToolCalls_RespectConfiguredLimit()
    {
        var scriptCalls = 0;
        await using var server = await MockDeepSeekServer.StartAsync(_ =>
        {
            scriptCalls++;
            if (scriptCalls > 1)
                return SseDone;
            return ToolUseSse(
                ("call_0", "probe", "{}"),
                ("call_1", "probe", "{}"),
                ("call_2", "probe", "{}"));
        });
        using var fixture = new HarnessFixture(server.BaseUrl, loopConfig: new AgentLoopConfig { MaxParallelToolCalls = 1 });
        var running = 0;
        var peak = 0;
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "probe",
            Description = "records how many probe calls overlap",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject(), (_, _) => [new TextBlock("ok")]),
            Execute = async (_, _) =>
            {
                var now = Interlocked.Increment(ref running);
                InterlockedMax(ref peak, now);
                await Task.Delay(100);
                Interlocked.Decrement(ref running);
                return new { };
            },
            IsConcurrencySafe = _ => true,
        });
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-parallel-limit"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("probe three times"));
        await agent.WhenIdle();

        Assert.Equal(3, agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ToolResultPayload>().Count());
        Assert.Equal(1, peak);
    }

    /**
     * 并发调用里有一个抛异常时，其余调用必须照常结算，成果不能一起丢掉。
     *
     * 现状: ToolRuntime 在 Prepare/Dispatch/Finalize 三层各自把异常转成单次调用的 Failure，
     * 所以异常本身是隔离的；真正会把整批拖垮的是调度器 catch 到的异常(RunGroup 的 schedulerFailure)。
     * 这条用例钉的是"异常隔离"这个对外可见契约，实现细节不在测试里复制。
     */
    [Fact]
    public async Task ParallelToolCalls_OneThrowingCallDoesNotDiscardTheOthers()
    {
        var scriptCalls = 0;
        await using var server = await MockDeepSeekServer.StartAsync(_ =>
        {
            scriptCalls++;
            if (scriptCalls > 1)
                return SseDone;
            return ToolUseSse(
                ("call_0", "probe", """{"index":0}"""),
                ("call_1", "probe", """{"index":1}"""),
                ("call_2", "probe", """{"index":2}"""));
        });
        using var fixture = new HarnessFixture(server.BaseUrl);
        var completed = new System.Collections.Concurrent.ConcurrentBag<int>();
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "probe",
            Description = "throws for index 0, succeeds otherwise",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject(), (_, _) => [new TextBlock("ok")]),
            Execute = async (args, _) =>
            {
                var index = args.GetProperty("index").GetInt32();
                if (index == 0)
                    throw new InvalidOperationException("probe blew up on purpose");
                await Task.Delay(50);
                completed.Add(index);
                return new { };
            },
            IsConcurrencySafe = _ => true,
        });
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-parallel-isolation"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("probe three times"));
        await agent.WhenIdle();

        var results = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ToolResultPayload>().ToList();
        Assert.Equal(3, results.Count);
        Assert.Single(results, result => result.Message.Block.IsError == true);
        Assert.Equal(2, results.Count(result => result.Message.Block.IsError != true));
        // 幸存的两次调用真的跑到了 Execute，而不是被"跳过"占位。
        Assert.Equal([1, 2], completed.Order());
        Assert.IsType<TurnEndReason.Completed>(
            agent.Session.SnapshotEvents().Select(e => e.Data).OfType<TurnEndPayload>().Single().Reason);
    }

    /**
     * 用户按停/父会话连坐/进程销毁 必须能区分开: 回合结算写的是真实取消原因, 不是一律 User。
     *
     * 旧实现把 Cancel 的 cause 丢掉, 结算时硬编码 User, 于是界面上永远显示"中止 · user",
     * 连"子代理是被父会话掐掉的"都看不出来。这里用一个卡住的工具把取消点固定在回合中间。
     */
    [Fact]
    public async Task CancelledTurn_RecordsWhoCancelledIt()
    {
        await using var server = await MockDeepSeekServer.StartAsync(_ => ToolUseSse(("call_block", "block", "{}")));
        using var fixture = new HarnessFixture(server.BaseUrl);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "block",
            Description = "blocks until the test releases it",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject(), (_, _) => [new TextBlock("ok")]),
            Execute = async (_, runContext) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(runContext.Signal);
                return new { };
            },
            IsConcurrencySafe = _ => true,
        });
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-cancel-cause"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("run the blocking tool"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        agent.Cancel(new AgentCancelCause.Hook("cancel-reason-probe"));
        release.TrySetResult();
        await agent.WhenIdle();

        var reason = agent.Session.SnapshotEvents()
            .Select(sessionEvent => sessionEvent.Data)
            .OfType<TurnEndPayload>()
            .Single()
            .Reason;
        var aborted = Assert.IsType<TurnEndReason.Aborted>(reason);
        var cause = Assert.IsType<AgentCancelCause.Hook>(aborted.Reason);
        Assert.Equal("cancel-reason-probe", cause.Reason);
    }

    /**
     * 不理会取消信号的慢工具不能把"按停"钉死在工具上。
     *
     * 同步跑完才算返回的工具(session_search 那种全量检索)收不到取消: 回合若还等它返回,
     * 用户按停后整个会话一直挂着, 紧接着发的"换个做法"只能停在队列里显示"已排队"。
     */
    [Fact]
    public async Task CancelDuringAToolThatIgnoresTheSignal_EndsTheTurnAndDeliversTheQueuedMessage()
    {
        var requests = new List<string>();
        var firstRequest = 0;
        await using var server = await MockDeepSeekServer.StartAsync(body =>
        {
            lock (requests)
                requests.Add(body);
            return Interlocked.Increment(ref firstRequest) == 1 ? ToolUseSse(("call_stuck", "stuck", "{}")) : SseTextOnly;
        });
        using var fixture = new HarnessFixture(server.BaseUrl);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "stuck",
            Description = "blocks until the test releases it without observing the cancellation signal",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject(), (_, _) => [new TextBlock("ok")]),
            Execute = async (_, _) =>
            {
                started.TrySetResult();
                await release.Task;
                finished.TrySetResult();
                return new { };
            },
        });
        try
        {
            var handle = await fixture.Agents.Create(new CreateAgentOptions(
                SessionId.Create("session-cancel-stuck-tool"),
                null,
                new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
            var agent = (AgentLoopAgent)handle.Agent;

            agent.Followup(MessageFactory.CreateUserText("run the stuck tool"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            agent.Cancel(new AgentCancelCause.User());
            agent.Followup(MessageFactory.CreateUserText("try another approach"));
            // 工具一直不返回(直到 finally 才放行): 回合收尾与那条排队消息的投递都不得等它。
            await agent.WhenIdle().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Equal(2, requests.Count);
            Assert.Contains("try another approach", requests[^1], StringComparison.Ordinal);
            var events = agent.Session.SnapshotEvents().Select(sessionEvent => sessionEvent.Data).ToList();
            var aborted = Assert.IsType<ToolResultPayload>(events.OfType<ToolResultPayload>().Single());
            Assert.Equal(ToolErrorCodes.Aborted, aborted.Error?.Code);
            Assert.Collection(events.OfType<TurnEndPayload>(),
                first => Assert.IsType<AgentCancelCause.User>(Assert.IsType<TurnEndReason.Aborted>(first.Reason).Reason),
                second => Assert.IsType<TurnEndReason.Completed>(second.Reason));

            // 放弃的那条工具后来自己返回了: 它迟到的结果不得再往这个会话里写事件(工具调用早已按放弃记账)。
            var recorded = agent.Session.Seq;
            release.TrySetResult();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await Task.Delay(200, TestContext.Current.CancellationToken);
            Assert.Equal(recorded, agent.Session.Seq);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    /**
     * 理会取消信号的工具按老路收尾: 它自己返回之后仍要走 post-execute(设置写守卫、结构化输出等挂在这里),
     * 不能被"放弃等待"抢先记一条 aborted 了事 —— 只有对 signal 没反应的慢工具才该被放弃。
     */
    [Fact]
    public async Task CancelDuringACooperativeTool_StillRunsPostExecute()
    {
        await using var server = await MockDeepSeekServer.StartAsync(_ => ToolUseSse(("call_block", "cooperative", "{}")));
        using var fixture = new HarnessFixture(server.BaseUrl);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var postExecuted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "cooperative",
            Description = "stops as soon as the cancellation signal fires",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject(), (_, _) => [new TextBlock("ok")]),
            Execute = async (_, runContext) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, runContext.Signal);
                return new { };
            },
        });
        var removeHook = fixture.Ctx.OnWaterfall<ToolPostExecuteNotification>(async (notification, next) =>
        {
            var decision = await next();
            if (notification.Run.Name == "cooperative")
                postExecuted.TrySetResult();
            return decision;
        }, new EventOptions { Global = true });
        try
        {
            var handle = await fixture.Agents.Create(new CreateAgentOptions(
                SessionId.Create("session-cancel-cooperative-tool"),
                null,
                new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
            var agent = (AgentLoopAgent)handle.Agent;

            agent.Followup(MessageFactory.CreateUserText("run the cooperative tool"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            agent.Cancel(new AgentCancelCause.User());
            await agent.WhenIdle().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            await postExecuted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var turnEnd = agent.Session.SnapshotEvents().Select(sessionEvent => sessionEvent.Data).OfType<TurnEndPayload>().Single();
            Assert.IsType<AgentCancelCause.User>(Assert.IsType<TurnEndReason.Aborted>(turnEnd.Reason).Reason);
        }
        finally
        {
            removeHook();
        }
    }

    /**
     * 回合里入队的消息必须真的进下一次请求。
     *
     * 用户与后台通知都可能落在"模型正在思考/工具正在跑"的窗口里: 入队只是第一步,
     * 回合要继续下去(而不是收尾)才谈得上把它发给供应商。
     */
    [Fact]
    public async Task MessageQueuedWhileAToolRuns_IsSentInTheNextRequest()
    {
        var requests = new List<string>();
        var firstRequest = 0;
        await using var server = await MockDeepSeekServer.StartAsync(body =>
        {
            lock (requests)
                requests.Add(body);
            if (Interlocked.Increment(ref firstRequest) == 1)
                return ToolUseSse(("call_block", "block", "{}"));
            return SseTextOnly;
        });
        using var fixture = new HarnessFixture(server.BaseUrl);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Tools.Register(new ToolDefinition
        {
            Name = "block",
            Description = "blocks until the test releases it",
            Parameters = new System.Text.Json.Nodes.JsonObject(),
            Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject(), (_, _) => [new TextBlock("ok")]),
            Execute = async (_, runContext) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(runContext.Signal);
                return new { };
            },
            IsConcurrencySafe = _ => true,
        });
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-queued-during-tool"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("run the blocking tool"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        // 工具还在跑的时候落进 inbox: 目标 next-step, 与后台任务完成通知同一条路径。
        agent.Inject(MessageFactory.CreateUserText("queued during the tool call"));
        release.TrySetResult();
        await agent.WhenIdle();

        Assert.Equal(2, requests.Count);
        Assert.Contains("queued during the tool call", requests[^1], StringComparison.Ordinal);
        Assert.Contains(
            agent.Session.SnapshotEvents().Select(sessionEvent => sessionEvent.Data).OfType<UserMessagePayload>(),
            payload => string.Concat(payload.Message.Content.OfType<TextBlock>().Select(block => block.Text))
                == "queued during the tool call");
    }

    /** 用户在模型思考(请求进行中)时发的消息: 本回合收尾后必须开新回合把它发出去, 而不是留在队列里。 */
    [Fact]
    public async Task MessageQueuedWhileTheModelStreams_StartsTheNextTurn()
    {
        var requests = new List<string>();
        var firstRequest = 0;
        AgentLoopAgent? agent = null;
        await using var server = await MockDeepSeekServer.StartAsync(body =>
        {
            lock (requests)
                requests.Add(body);
            if (Interlocked.Increment(ref firstRequest) == 1)
                agent!.Followup(MessageFactory.CreateUserText("typed while the model was thinking"));
            return SseTextOnly;
        });
        using var fixture = new HarnessFixture(server.BaseUrl);
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-queued-during-stream"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();

        Assert.Equal(2, requests.Count);
        Assert.Contains("typed while the model was thinking", requests[^1], StringComparison.Ordinal);
        Assert.Equal(0, agent.Inbox.NextTurnCount);
        Assert.Equal(0, agent.Inbox.NextStepCount);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    [Fact]
    public async Task TruncatedStream_RetriesThenErrorsInsteadOfCompleting()
    {
        var calls = 0;
        await using var server = await MockDeepSeekServer.StartAsync(_ =>
        {
            calls++;
            return
            [
                "event: message_start",
                """data: {"type":"message_start","message":{"usage":{"input_tokens":5,"output_tokens":0}}}""",
                "",
                "event: content_block_start",
                """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
                "",
                "event: content_block_delta",
                """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial"}}""",
                "",
            ];
        });
        using var fixture = new HarnessFixture(server.BaseUrl, retryPolicy: ResolvedRetryPolicy.Resolve(
            new RetryPolicyConfig.Normal(
                MaxRetries: 1,
                Backoff: new BackoffConfig(InitialDelayMs: 1, MaxDelayMs: 1, JitterRatio: 0)),
            "test"));
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-truncated"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();

        Assert.Equal(2, calls);
        var turnEnd = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<TurnEndPayload>().Single();
        Assert.IsType<TurnEndReason.Error>(turnEnd.Reason);
        var assistant = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<AssistantMessagePayload>().Single();
        Assert.True(assistant.Interrupted);
        Assert.Equal("partial", string.Concat(assistant.Message.Content.OfType<TextBlock>().Select(b => b.Text)));
    }

    [Fact]
    public async Task ReasoningOnlyStop_RetriesInsteadOfCompleting()
    {
        var calls = 0;
        await using var server = await MockDeepSeekServer.StartAsync(_ => ++calls == 1 ? SseThinkingOnly : SseTextOnly);
        using var fixture = new HarnessFixture(server.BaseUrl, retryPolicy: ResolvedRetryPolicy.Resolve(
            new RetryPolicyConfig.Normal(
                MaxRetries: 1,
                Backoff: new BackoffConfig(InitialDelayMs: 1, MaxDelayMs: 1, JitterRatio: 0)),
            "test"));
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-reasoning-only"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();

        Assert.Equal(2, calls);
        var turnEnd = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<TurnEndPayload>().Single();
        Assert.IsType<TurnEndReason.Completed>(turnEnd.Reason);
        var assistant = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<AssistantMessagePayload>().Single();
        Assert.False(assistant.Interrupted);
        Assert.Equal("Hello world", string.Concat(assistant.Message.Content.OfType<TextBlock>().Select(b => b.Text)));
    }

    [Fact]
    public async Task InHistoryModel_AppendsSystemPromptOnChange()
    {
        await using var server = await MockDeepSeekServer.StartAsync(_ => SseTextOnly);
        using var fixture = new HarnessFixture(server.BaseUrl);
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-in-history"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();
        fixture.Ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!.ReplacePersona("persona v2");
        agent.Followup(MessageFactory.CreateUserText("again"));
        await agent.WhenIdle();

        var systemEvents = agent.Session.SnapshotEvents()
            .Where(e => e.Type == SessionEventTypes.SystemMessage)
            .ToList();
        Assert.Equal(2, systemEvents.Count);
        Assert.All(systemEvents, sessionEvent => Assert.IsType<SurfaceOp.Append>(sessionEvent.SurfaceOp));
        var messages = agent.Session.DeriveMessages();
        var systems = messages.Where(message => message.Role == MessageRole.System).ToList();
        Assert.Equal(2, systems.Count);
        Assert.DoesNotContain("persona v2", Assert.IsType<TextBlock>(systems[0].Content[0]).Text);
        Assert.Contains("persona v2", Assert.IsType<TextBlock>(systems[^1].Content[0]).Text);
        using var bodyDoc = System.Text.Json.JsonDocument.Parse(server.LastRequestBody!);
        Assert.DoesNotContain("persona v2", bodyDoc.RootElement.GetProperty("system").GetString());
        var wireSystemUpdates = bodyDoc.RootElement.GetProperty("messages").EnumerateArray()
            .Where(message => message.GetProperty("role").GetString() == "system")
            .ToList();
        Assert.Single(wireSystemUpdates);
        Assert.Contains("persona v2", wireSystemUpdates[0].GetProperty("content")[0].GetProperty("text").GetString());
    }

    /**
     * 运行期上下文每回合重算(记忆/审批/工作目录), 它变了也不能碰 system prompt:
     * 只追加一条尾部快照, 前缀逐字节不变, 缓存才能跨回合延续。
     */
    [Fact]
    public async Task RuntimeContextChange_DoesNotTouchTheSystemPrompt()
    {
        await using var server = await MockDeepSeekServer.StartAsync(_ => SseTextOnly);
        using var fixture = new HarnessFixture(server.BaseUrl);
        var prompt = fixture.Ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!;
        var marker = "alpha";
        using var registration = prompt.Context(new PromptContext("test:runtime", _ => $"Runtime marker: {marker}."));
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-runtime-context"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();
        marker = "bravo";
        agent.Followup(MessageFactory.CreateUserText("again"));
        await agent.WhenIdle();

        var systemEvents = agent.Session.SnapshotEvents()
            .Where(sessionEvent => sessionEvent.Type == SessionEventTypes.SystemMessage)
            .ToList();
        Assert.IsType<SurfaceOp.Append>(Assert.Single(systemEvents).SurfaceOp);
        Assert.Contains("Runtime marker: bravo", server.LastRequestBody);
    }

    /** 动态提示附在注入消息上后, 下一步快照没变就不该把整份快照重新注入。 */
    [Fact]
    public async Task RuntimeContext_UnchangedAfterReminder_IsNotInjectedAgain()
    {
        await using var server = await MockDeepSeekServer.StartAsync(_ => SseTextOnly);
        using var fixture = new HarnessFixture(server.BaseUrl);
        var prompt = fixture.Ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!;
        using var dynamicSection = prompt.Section(new PromptSection("test:dynamic", _ => "dynamic v1", Dynamic: true));
        using var context = prompt.Context(new PromptContext("test:runtime", _ => "Runtime marker: alpha."));
        var handle = await fixture.Agents.Create(new CreateAgentOptions(
            SessionId.Create("session-runtime-context-reminder"),
            null,
            new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;

        agent.Followup(MessageFactory.CreateUserText("hi"));
        await agent.WhenIdle();
        agent.Followup(MessageFactory.CreateUserText("again"));
        await agent.WhenIdle();

        var injections = agent.Session.SnapshotEvents()
            .Select(sessionEvent => sessionEvent.Data)
            .OfType<UserMessagePayload>()
            .Where(payload => payload.Message.Source is PluginMessageSource { Plugin: RuntimeContextProjection.Source, Form: ContextForms.Snapshot })
            .ToList();
        Assert.Single(injections);
    }

    [Fact]
    public async Task ReadImage_ToolResultImage_ReachesTheNextRequest()
    {
        var (agent, requests, png) = await RunReadImageTurn(["text", "image"]);

        var toolResult = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ToolResultPayload>().Single();
        Assert.False(toolResult.Message.Block.IsError);
        using var body = System.Text.Json.JsonDocument.Parse(requests[1]);
        var messages = body.RootElement.GetProperty("messages").EnumerateArray().ToList();
        Assert.Equal("user", messages[^1].GetProperty("role").GetString());
        var resultBlock = messages[^1].GetProperty("content").EnumerateArray()
            .Single(part => part.GetProperty("type").GetString() == "tool_result");
        Assert.Equal("call_1", resultBlock.GetProperty("tool_use_id").GetString());
        var image = resultBlock.GetProperty("content").EnumerateArray()
            .Single(part => part.GetProperty("type").GetString() == "image");
        Assert.Equal("base64", image.GetProperty("source").GetProperty("type").GetString());
        Assert.Equal("image/png", image.GetProperty("source").GetProperty("media_type").GetString());
        Assert.Equal(Convert.ToBase64String(png), image.GetProperty("source").GetProperty("data").GetString());
    }

    [Fact]
    public async Task ReadImage_TextOnlyModel_ReturnsAnErrorInsteadOfAnImage()
    {
        var (agent, requests, _) = await RunReadImageTurn(null);

        var toolResult = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ToolResultPayload>().Single();
        Assert.True(toolResult.Message.Block.IsError);
        Assert.Contains("does not accept image input", MessageText.Flatten(toolResult.Message.Block.Content));
        Assert.DoesNotContain("\"base64\"", requests[1]);
    }

    [Fact]
    public async Task McpResource_LargeText_IsSpilledWithTheFileThatHoldsItAll()
    {
        var requests = new List<string>();
        await using var server = await MockDeepSeekServer.StartAsync(body =>
        {
            requests.Add(body);
            return requests.Count == 1
                ? ToolUseSse(("call_1", "read_mcp_resource", """{"server":"res","uri":"docs://large"}"""))
                : SseTextOnly;
        });
        using var fixture = new HarnessFixture(server.BaseUrl);
        var home = TempTree.CreateDirectory("mcp-spill");
        try
        {
            fixture.Ctx.SetOwn("dshHomePath", home);
            _ = new ToolResultSpill(fixture.Ctx);
            await using var mcp = new Dsh.Mcp.McpService(fixture.Ctx);
            await Mcp.McpResourceServerFixture.ConnectAsync(mcp, Mcp.McpResourceServerFixture.ServerConfig("res"));
            var handle = await fixture.Agents.Create(new CreateAgentOptions(
                SessionId.Create($"session-mcp-spill-{Guid.NewGuid():N}"),
                home,
                new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
            var agent = (AgentLoopAgent)handle.Agent;
            agent.Followup(MessageFactory.CreateUserText("read the large resource"));
            await agent.WhenIdle();

            var toolResult = agent.Session.SnapshotEvents().Select(e => e.Data).OfType<ToolResultPayload>().Single();
            Assert.False(toolResult.Message.Block.IsError, MessageText.Flatten(toolResult.Message.Block.Content));
            var text = MessageText.Flatten(toolResult.Message.Block.Content);
            Assert.StartsWith("MCP resource docs://large from server \"res\" (text/plain):\nLARGE-HEAD", text);
            Assert.EndsWith("LARGE-TAIL", text);
            var spilled = System.Text.RegularExpressions.Regex.Match(text, @"chars spilled to (.+?) \.\.\.\]").Groups[1].Value;
            var full = await File.ReadAllTextAsync(spilled, TestContext.Current.CancellationToken);
            Assert.True(text.Length < full.Length / 10, $"kept {text.Length} of {full.Length} chars");
            Assert.EndsWith("LARGE-TAIL", full);
            Assert.Contains(new string('x', 200_000), full);
            Assert.Contains("chars spilled to", requests[1]);
        }
        finally
        {
            TempTree.Delete(home);
        }
    }

    [Fact]
    public async Task ReadImage_HistoryImage_IsOmittedAfterSwitchingToTextOnlyModel()
    {
        var (agent, requests, _) = await RunReadImageTurn(["text", "image"], async (fixture, readAgent, directory) =>
        {
            var commands = CommandsService.Register(fixture.Ctx);
            _ = ModelCommand.Register(fixture.Ctx, HarnessHome.Resolve(Path.Combine(directory, "home")));
            var execution = await commands.Execute(readAgent, $"/model test-provider/{TextOnlyModel}", TestContext.Current.CancellationToken);
            Assert.IsType<CommandResult.Success>(execution!.Result);
            readAgent.Followup(MessageFactory.CreateUserText("describe it again"));
            await readAgent.WhenIdle();
        });

        Assert.Equal(3, requests.Count);
        Assert.IsNotType<TurnEndReason.Error>(agent.Session.SnapshotEvents().Select(e => e.Data).OfType<TurnEndPayload>().Last().Reason);
        var persisted = agent.Session.DeriveMessages()
            .SelectMany(message => message.Content)
            .OfType<ToolResultBlock>()
            .SelectMany(result => result.Content)
            .OfType<ImageBlock>()
            .Single();
        Assert.DoesNotContain("\"base64\"", requests[2]);
        Assert.Contains(TextOnlyImages.OmittedText(persisted.Attachment), requests[2]);
    }

    private static async Task<(AgentLoopAgent Agent, List<string> Requests, byte[] Png)> RunReadImageTurn(
        IReadOnlyList<string>? inputModalities,
        Func<HarnessFixture, AgentLoopAgent, string, Task>? afterReadImage = null)
    {
        var requests = new List<string>();
        await using var server = await MockDeepSeekServer.StartAsync(body =>
        {
            requests.Add(body);
            return requests.Count == 1
                ? ToolUseSse(("call_1", "read_image", """{"file_path":"shot.png"}"""))
                : SseDone;
        });
        using var fixture = new HarnessFixture(server.BaseUrl, inputModalities: inputModalities);
        var directory = Path.Combine(Path.GetTempPath(), $"dsh-read-image-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using (var image = new Image<Rgba32>(24, 16, new Rgba32(200, 40, 40)))
                await image.SaveAsPngAsync(Path.Combine(directory, "shot.png"), TestContext.Current.CancellationToken);
            _ = new FileAttachmentStore(fixture.Ctx, Path.Combine(directory, "attachments"));
            ReadImageTool.Register(fixture.Ctx);
            var handle = await fixture.Agents.Create(new CreateAgentOptions(
                SessionId.Create($"session-read-image-{Guid.NewGuid():N}"),
                directory,
                new AgentOptions("test-provider", "test-model")), TestContext.Current.CancellationToken);
            var agent = (AgentLoopAgent)handle.Agent;
            agent.Followup(MessageFactory.CreateUserText("look at shot.png"));
            await agent.WhenIdle();
            if (afterReadImage is not null)
                await afterReadImage(fixture, agent, directory);
            return (agent, requests, await File.ReadAllBytesAsync(Path.Combine(directory, "shot.png"), TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
