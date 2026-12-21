using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Dsh.A2A;
using Dsh.Agent;
using Dsh.AgentAdapters;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.GitInspect;
using Dsh.Host;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Sdk;
using Dsh.Subagent;
using Dsh.Subprocess;
using Dsh.Transport;
using Dsh.Workflow;
using Dsh.Workspace;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using A2AClient = global::A2A.A2AClient;
using A2AMessage = global::A2A.Message;
using A2APart = global::A2A.Part;
using A2ARole = global::A2A.Role;
using CancelTaskRequest = global::A2A.CancelTaskRequest;
using GetTaskRequest = global::A2A.GetTaskRequest;
using SendMessageConfiguration = global::A2A.SendMessageConfiguration;
using SendMessageRequest = global::A2A.SendMessageRequest;
using TaskState = global::A2A.TaskState;

namespace Dsh.Tests;

public sealed class ExecutionBackendsRegressionTests
{
    private const int ShortIntakeTimeoutMs = 200;
    private const int SocketTestTimeoutSeconds = 15;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task F5_A2aSharedSession_IsolatesTurnOutcome_AndDoesNotCancelUnrelatedActiveTurn()
    {
        var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var ctx = V050TestHelpers.CreateScriptedLlmContext(async (_, ct) =>
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
                return "seed-reply";
            if (call == 2)
            {
                turn1Entered.TrySetResult();
                await turn1Release.Task.WaitAsync(ct);
                return "local-turn-only";
            }
            if (call == 3)
            {
                turn2Entered.TrySetResult();
                await turn2Release.Task.WaitAsync(ct);
                return "a2a-turn-only";
            }
            return $"extra-{call}";
        });

        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var host = new A2aHost(handler, new A2aHostOptions());
        host.Start();
        using var client = new A2AClient(new Uri(host.Endpoint));

        var seed = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("seed shared session"),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        var seedCompleted = await WaitA2aTerminalAsync(client, seed.Task!.Id, Ct);
        Assert.Equal(TaskState.Completed, seedCompleted.Status.State);
        var sharedAgent = agents.Get(SessionId.Create(seedCompleted.ContextId))!;

        // Turn 1 starts from an unrelated local caller.
        sharedAgent.Followup(MessageFactory.CreateUserText("local turn"));
        await turn1Entered.Task.WaitAsync(Ct);

        // Task A targets the shared session while Turn 1 is active, then is cancelled while queued.
        var queuedTask = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("queued a2a task", sharedAgent.Id.Value),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        var canceledA2a = await client.CancelTaskAsync(new CancelTaskRequest { Id = queuedTask.Task!.Id }, Ct);
        Assert.Equal(TaskState.Canceled, canceledA2a.Status.State);

        // Turn 1 must remain uncancelled and complete normally.
        Assert.Equal(AgentStatus.Running, sharedAgent.Status);
        turn1Release.TrySetResult();
        await sharedAgent.WhenIdle().WaitAsync(Ct);
        var localAssistants = sharedAgent.Session.SnapshotEvents()
            .Select(ev => ev.Data)
            .OfType<AssistantMessagePayload>()
            .Select(payload => string.Concat(payload.Message.Content.OfType<TextBlock>().Select(b => b.Text)))
            .ToList();
        Assert.Equal(["seed-reply", "local-turn-only"], localAssistants);

        // Task B runs on the same shared session and must return ONLY its own turn's output.
        var secondTask = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("second a2a task", sharedAgent.Id.Value),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        await turn2Entered.Task.WaitAsync(Ct);
        turn2Release.TrySetResult();

        var completedTask = await WaitA2aTerminalAsync(client, secondTask.Task!.Id, Ct);
        Assert.Equal(TaskState.Completed, completedTask.Status.State);
        Assert.Equal("a2a-turn-only", completedTask.Status.Message!.Parts[0].Text);
        Assert.DoesNotContain("local-turn-only", completedTask.Status.Message.Parts[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F5_A2aSharedSession_CancelQueuedA2aInInbox_AndCancelOwnedTurnKeepsQueuedInbox()
    {
        var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn2Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var ctx = V050TestHelpers.CreateScriptedLlmContext(async (_, ct) =>
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
                return "seed-reply";
            if (call == 2)
            {
                turn1Entered.TrySetResult();
                await turn1Release.Task.WaitAsync(ct);
                return "a2a-owned-turn";
            }
            if (call == 3)
            {
                turn2Entered.TrySetResult();
                await turn2Release.Task.WaitAsync(ct);
                return "followup-preserved";
            }
            return $"extra-{call}";
        });

        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var host = new A2aHost(handler, new A2aHostOptions());
        host.Start();
        using var client = new A2AClient(new Uri(host.Endpoint));

        var seed = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("seed inbox test"),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        var seedCompleted = await WaitA2aTerminalAsync(client, seed.Task!.Id, Ct);
        var sharedAgent = (AgentLoopAgent)agents.Get(SessionId.Create(seedCompleted.ContextId))!;

        var ownedTask = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("owned turn", sharedAgent.Id.Value),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        await turn1Entered.Task.WaitAsync(Ct);

        // Queue another unrelated message in Inbox while the A2A turn is running.
        sharedAgent.Followup(MessageFactory.CreateUserText("unrelated queued"));
        Assert.Single(sharedAgent.Inbox.SnapshotPending());

        // Cancelling the active A2A task aborts Turn 1 with keepInbox: true so the unrelated queued followup still runs in Turn 2.
        var canceled = await client.CancelTaskAsync(new CancelTaskRequest { Id = ownedTask.Task!.Id }, Ct);
        Assert.Equal(TaskState.Canceled, canceled.Status.State);
        turn1Release.TrySetResult();

        await turn2Entered.Task.WaitAsync(Ct);
        turn2Release.TrySetResult();
        await sharedAgent.WhenIdle().WaitAsync(Ct);

        Assert.Empty(sharedAgent.Inbox.SnapshotPending());
        var assistantMessages = sharedAgent.Session.SnapshotEvents()
            .Select(ev => ev.Data)
            .OfType<AssistantMessagePayload>()
            .Select(payload => string.Concat(payload.Message.Content.OfType<TextBlock>().Select(b => b.Text)))
            .ToList();
        Assert.Contains("followup-preserved", assistantMessages);
    }

    [Fact]
    public async Task F6_A2aTargetAndEndpointSanitization_RedactsQueryFragmentAndUserInfoCredentials()
    {
        await using var app = await TestA2aServer.StartAsync(
            onCard: async (http, baseUrl) =>
            {
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "f6",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{baseUrl}}/rpc?secret=card-secret#card-frag","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, Ct);
            },
            onRpc: async (http, id, _, _) =>
            {
                if (http.Request.Path.StartsWithSegments("/rpc", out _))
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-f6", "ctx-f6", "TASK_STATE_COMPLETED", "ok", Ct);
            },
            cancellationToken: Ct);
        var baseUrl = app.BaseUrl;

        var uri = new Uri(baseUrl);
        var remotes = new Dictionary<string, A2aRemoteSettings>
        {
            ["query-auth"] = new() { Url = $"{baseUrl}/rpc?token=super-secret-token&x-api-key=secret-key#frag-secret" },
        };
        using var client = new A2aRemoteClient(remotes);
        var card = await client.CardAsync("query-auth", Ct);
        Assert.DoesNotContain(card.Interfaces, i => i.Contains("card-secret", StringComparison.Ordinal) || i.Contains("card-frag", StringComparison.Ordinal));

        var backend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), client);
        var secretUrl = $"a2a:{uri.Scheme}://alice:hunter2@{uri.Host}:{uri.Port}/rpc?x-custom=val&token=super-secret-token#anchor";
        await using var handle = await backend.DispatchAsync(new AgentDispatchRequest(
            TargetId: secretUrl,
            Prompt: "hi",
            WaitForCompletion: false), Ct);

        Assert.Equal($"a2a:{baseUrl}/rpc", handle.TargetId);
        Assert.DoesNotContain("alice", handle.TargetId, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", handle.TargetId, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret-token", handle.TargetId, StringComparison.Ordinal);
        Assert.DoesNotContain("?", handle.TargetId, StringComparison.Ordinal);
        Assert.DoesNotContain("#", handle.TargetId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F7_A2aCardCache_KeysByAuthHeaders_AndInvalidatesPerTarget()
    {
        var cardFetches = new Dictionary<string, int>(StringComparer.Ordinal);
        var rpcCalls = new List<(string Route, string? Auth)>();
        var gate = new Lock();

        await using var app = await TestA2aServer.StartAsync(
            onCard: async (http, baseUrl) =>
            {
                var auth = http.Request.Headers.Authorization.ToString();
                lock (gate)
                    cardFetches[auth] = cardFetches.GetValueOrDefault(auth) + 1;
                var rpcRoute = auth == "Bearer token-a" ? $"{baseUrl}/rpc-a" : $"{baseUrl}/rpc-b";
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "multi-tenant-a2a",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{rpcRoute}}","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, Ct);
            },
            onRpc: async (http, id, _, _) =>
            {
                var auth = http.Request.Headers.Authorization.ToString();
                int index;
                lock (gate)
                {
                    rpcCalls.Add((http.Request.Path.Value ?? "", auth));
                    index = rpcCalls.Count;
                }
                var reply = $"route={http.Request.Path.Value};auth={auth}";
                await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, $"task-{index}", "ctx-1", "TASK_STATE_COMPLETED", reply, Ct);
            },
            cancellationToken: Ct);
        var baseUrl = app.BaseUrl;

        var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>
        {
            ["tenant-a"] = new() { Url = $"{baseUrl}?token=token-a" },
            ["tenant-b"] = new() { Url = $"{baseUrl}?token=token-b" },
        });

        var resA = await client.SendAsync("tenant-a", "hi", wait: true, timeoutSeconds: 10, Ct);
        var resB = await client.SendAsync("tenant-b", "hi", wait: true, timeoutSeconds: 10, Ct);

        Assert.Equal("route=/rpc-a;auth=Bearer token-a", resA.Task!.Answer);
        Assert.Equal("route=/rpc-b;auth=Bearer token-b", resB.Task!.Answer);
        Assert.Equal(1, cardFetches["Bearer token-a"]);
        Assert.Equal(1, cardFetches["Bearer token-b"]);

        // Second call hits cache for both; invalidating tenant-a only evicts tenant-a's entry.
        client.InvalidateCardCache("tenant-a");
        _ = await client.SendAsync("tenant-a", "hi2", wait: true, timeoutSeconds: 10, Ct);
        _ = await client.SendAsync("tenant-b", "hi2", wait: true, timeoutSeconds: 10, Ct);

        Assert.Equal(2, cardFetches["Bearer token-a"]);
        Assert.Equal(1, cardFetches["Bearer token-b"]);
    }

    [Fact]
    public async Task F8_A2aHost_RejectsUnauthenticatedHostAndWrongMethodBeforeReadingBody_AndReturns413WhenOversized()
    {
        var ctx = V050TestHelpers.CreateScriptedLlmContext((_, _) => Task.FromResult("ok"));
        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var host = new A2aHost(handler, new A2aHostOptions(AuthToken: "top-secret"));
        host.Start();
        var endpoint = new Uri(host.Endpoint);

        // 1. Unauthenticated oversized POST with Expect: 100-continue and NO body bytes sent -> 401 immediately.
        var unauthResponse = await SendRawHttpAndReadAsync(
            endpoint,
            $"POST / HTTP/1.1\r\nHost: {endpoint.Authority}\r\nContent-Length: 500000000\r\nExpect: 100-continue\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 401 Unauthorized", unauthResponse, StringComparison.Ordinal);
        Assert.DoesNotContain("100 Continue", unauthResponse, StringComparison.Ordinal);

        // 2. Unexpected Host header -> 403 before body.
        var badHostResponse = await SendRawHttpAndReadAsync(
            endpoint,
            "POST / HTTP/1.1\r\nHost: evil.example:1234\r\nAuthorization: Bearer top-secret\r\nContent-Length: 500000000\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 403 Forbidden", badHostResponse, StringComparison.Ordinal);

        // 3. Unknown GET path -> 404, unsupported method -> 405 before body.
        var notFoundResponse = await SendRawHttpAndReadAsync(
            endpoint,
            $"GET /unknown HTTP/1.1\r\nHost: {endpoint.Authority}\r\nAuthorization: Bearer top-secret\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 404 Not Found", notFoundResponse, StringComparison.Ordinal);

        var methodNotAllowedResponse = await SendRawHttpAndReadAsync(
            endpoint,
            $"PUT / HTTP/1.1\r\nHost: {endpoint.Authority}\r\nAuthorization: Bearer top-secret\r\nContent-Length: 500000000\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 405 Method Not Allowed", methodNotAllowedResponse, StringComparison.Ordinal);

        // 4. Authenticated POST declaring > 16 MiB Content-Length -> 413 without sending/allocating body.
        var tooLargeContentLength = await SendRawHttpAndReadAsync(
            endpoint,
            $"POST / HTTP/1.1\r\nHost: {endpoint.Authority}\r\nAuthorization: Bearer top-secret\r\nContent-Length: 16777217\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 413 Payload Too Large", tooLargeContentLength, StringComparison.Ordinal);

        // 5. Authenticated chunked POST declaring chunk > 16 MiB -> 413.
        var tooLargeChunked = await SendRawHttpAndReadAsync(
            endpoint,
            $"POST / HTTP/1.1\r\nHost: {endpoint.Authority}\r\nAuthorization: Bearer top-secret\r\nTransfer-Encoding: chunked\r\n\r\n1000001\r\n");
        Assert.StartsWith("HTTP/1.1 413 Payload Too Large", tooLargeChunked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task F8_HttpRequestReader_ReadsHeadThenLargeBodyIncrementally()
    {
        var payload = new string('A', 200_000);
        var raw = Encoding.ASCII.GetBytes(
            $"POST /submit?x=1 HTTP/1.1\r\nHost: localhost\r\nContent-Length: {payload.Length}\r\n\r\n{payload}");
        await using var stream = new MemoryStream(raw);

        var head = await HttpRequestReader.ReadHeadAsync(stream, Ct);
        Assert.NotNull(head);
        Assert.Equal("POST", head.Method);
        Assert.Equal("/submit", head.Path);
        Assert.Equal("x=1", head.Query);
        Assert.Equal(payload.Length, head.ContentLength);

        var body = await HttpRequestReader.ReadBodyAsync(stream, head, maxBodyBytes: 300_000, cancellationToken: Ct);
        Assert.Equal(payload.Length, body.Length);
        Assert.Equal(payload, Encoding.ASCII.GetString(body));

        await using var oversizedStream = new MemoryStream(raw);
        var oversizedHead = await HttpRequestReader.ReadHeadAsync(oversizedStream, Ct);
        await Assert.ThrowsAsync<HttpBodyTooLargeException>(
            () => HttpRequestReader.ReadBodyAsync(oversizedStream, oversizedHead!, maxBodyBytes: 100_000, cancellationToken: Ct));
    }

    [Fact]
    public async Task F10_RemoteSubagent_EnforcesMaxDepth_AndRejectsUnsupportedCapabilities()
    {
        var ctx = new Context();
        var sessions = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        _ = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var subagents = new SubagentRuntime(ctx);
        using var spawnReg = SubagentInProcessProviders.RegisterSpawn(ctx);

        var router = new AgentExecutionRouter(ctx);
        using var reg = router.RegisterBackend(new ControlledBackend(AgentBackendKind.Fleet, "fleet:worker"));

        var depth1SessionId = SessionId.Create("f10-parent-depth1");
        var rootId = SessionId.Create("f10-root");
        var depth1Session = sessions.Create(depth1SessionId, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = depth1SessionId,
            ParentSession = rootId,
            RootSession = rootId,
            Origin = "subagent",
            SubagentProvider = "spawn",
            DelegationDepth = 1,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            IsSeeded = false,
        });
        var depth1Parent = new AgentLoopAgent(
            ctx.Root, depth1SessionId, new AgentOptions("test-provider", "test-model"), depth1Session, SessionRepair.LastTurnOf);

        // Over maxDepth (parent depth 1 -> child depth 2 > maxDepth 1) fails closed.
        await Assert.ThrowsAsync<SubagentDepthError>(() => subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("too deep")],
            Parent = depth1Parent,
            Signal = Ct,
            MaxDepth = 1,
        }, "fleet:worker", AgentBackendKind.Fleet));

        // ToolFilter fails closed on remote dispatch.
        var filterEx = await Assert.ThrowsAsync<SubagentException>(() => subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("filtered")],
            Parent = depth1Parent,
            Signal = Ct,
            ToolFilter = new ToolRestriction(Allow: ["read"]),
        }, "fleet:worker", AgentBackendKind.Fleet));
        Assert.Equal(SubagentErrorCodes.UnsupportedCapability, filterEx.Code);

        // OutputSchema fails closed on remote dispatch.
        var schemaEx = await Assert.ThrowsAsync<SubagentException>(() => subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("structured")],
            Parent = depth1Parent,
            Signal = Ct,
            OutputSchema = new JsonObject { ["type"] = "object" },
        }, "fleet:worker", AgentBackendKind.Fleet));
        Assert.Equal(SubagentErrorCodes.UnsupportedCapability, schemaEx.Code);
    }

    [Fact]
    public async Task F19_RemoteSubagent_CancelAndSteerReachActiveRemoteHandle()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var subagents = new SubagentRuntime(ctx);
        using var spawnReg = SubagentInProcessProviders.RegisterSpawn(ctx);

        var backend = new ControlledBackend(AgentBackendKind.Fleet, "fleet:gpu");
        var router = new AgentExecutionRouter(ctx);
        using var reg = router.RegisterBackend(backend);

        var parent = (await agents.Create(new CreateAgentOptions(
            SessionId.Create("f19-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;

        var run = await subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("long remote work")],
            Parent = parent,
            Signal = Ct,
            Background = true,
        }, "fleet:gpu", AgentBackendKind.Fleet);

        var handle = await backend.DispatchedHandle.Task.WaitAsync(Ct);
        Assert.False(backend.LastRequest!.WaitForCompletion);

        // Steer reaches the active remote handle asynchronously via SendMessageAsync.
        Assert.True(await subagents.SendMessageAsync(
            parent, "child", run.Id.Value, [new TextBlock("focus on tests")], AgentMessageIntent.Steer, Ct));
        var steered = await handle.SteerReceived.Task.WaitAsync(Ct);
        Assert.Equal("focus on tests", steered);

        // Cancel reaches the active remote handle and settles the remote run as Aborted.
        Assert.True(subagents.CancelChild(parent.Id, run.Id));
        await handle.Cancelled.Task.WaitAsync(Ct);
        var result = await run.Result.WaitAsync(Ct);
        Assert.Equal(SubagentStopReason.Aborted, result.StopReason);
    }

    [Fact]
    public async Task F19_FleetBackend_NonBlockingPollReceivesOutput_AndCancelWaitInterruptsRemote()
    {
        var spec = new MachineSpec("gpu-1", MachineKinds.Ssh, "10.0.0.10", 22, "dev", SshAuth.Agent);
        var host = new DelayedFleetHost();
        using var fleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, host)));

        // Non-blocking dispatch: GetStatusAsync stays incomplete until turn events arrive, then returns real Output.
        await using var nonBlocking = await fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:gpu-1",
            Prompt: "compute",
            WaitForCompletion: false), Ct);

        var pendingSnap = await nonBlocking.GetStatusAsync(Ct);
        Assert.False(pendingSnap.Completed);

        host.EmitTurnCompletion(nonBlocking.SessionId!.Value.Value, "computed-result");
        var doneSnap = await nonBlocking.GetStatusAsync(Ct);
        Assert.True(doneSnap.Completed);
        Assert.Equal("computed-result", doneSnap.Output);

        // Blocking dispatch cancelled mid-wait triggers best-effort CancelAsync on remote host.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var blockingTask = fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:gpu-1",
            Prompt: "slow-job",
            WaitForCompletion: true), cts.Token);
        await host.SubscribeEntered.Task.WaitAsync(Ct);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blockingTask);
        Assert.NotEmpty(host.InterruptedSessions);
    }

    [Fact]
    public async Task F20_AcpExecutionBackend_HonorsWaitAndReturnsRealTranscriptOutputInsteadOfTitle()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("uses a POSIX shell script as the ACP peer");

        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var hostBackend = await HarnessRemoteHostBackend.CreateAsync(env.App, Ct);
        var router = env.App.Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName)!;

        await using var acp = await AcpPeerFixture.CreateAsync(
            "f20-acp",
            "f20-acp-sess",
            """
            sleep 0.15
            if echo "$line" | grep -q "turn-two"; then
              printf '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"f20-acp-sess","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"second-acp-output"}}}}\n'
            else
              printf '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"f20-acp-sess","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"real-acp-output"}}}}\n'
            fi
            printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$id"
            """,
            Ct);

        await using var handle = await router.DispatchAsync(new AgentDispatchRequest(
            PreferredBackend: AgentBackendKind.Acp,
            Prompt: "turn-one",
            Cwd: acp.DirectoryPath,
            Name: "Misleading Session Title",
            WaitForCompletion: true,
            Metadata: acp.Metadata()), Ct);

        var snap1 = await handle.GetStatusAsync(Ct);
        Assert.True(snap1.Completed);
        Assert.Equal("real-acp-output", snap1.Output);
        Assert.Equal("real-acp-output", snap1.Summary);
        Assert.DoesNotContain("Misleading Session Title", snap1.Output ?? "", StringComparison.Ordinal);

        var snap2 = await handle.SendAsync("turn-two", cancellationToken: Ct);
        Assert.True(snap2.Completed);
        Assert.Equal("second-acp-output", snap2.Output);
        Assert.Equal("second-acp-output", snap2.Summary);
    }

    [Fact]
    public async Task F20_WorkflowAndSubagent_PollUntilCompleted_AndDoNotTreatSummaryAsOutput()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = ApprovalService.Register(ctx);
        var subagents = new SubagentRuntime(ctx);
        using var subprocess = new SubprocessService(ctx);
        using var spawn = SubagentInProcessProviders.RegisterSpawn(ctx);

        var pollingBackend = new PollingTitleBackend(pollsBeforeComplete: 2, finalOutput: "polled-real-output");
        var router = new AgentExecutionRouter(ctx);
        var reg = router.RegisterBackend(pollingBackend);

        var parent = (await agents.Create(new CreateAgentOptions(
            SessionId.Create("f20-workflow-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;

        // Subagent polls until Completed == true and returns actual Output (not Summary title).
        var subRun = await subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("run acp")],
            Parent = parent,
            Signal = Ct,
        }, "acp:poller", AgentBackendKind.Acp);
        var subRes = await subRun.Result.WaitAsync(Ct);
        Assert.Equal(SubagentStopReason.Completed, subRes.StopReason);
        Assert.Equal("polled-real-output", Assert.Single(subRes.Output.OfType<TextBlock>()).Text);

        // Workflow polls until Completed == true and returns actual Output (not Summary title).
        var workflow = new WorkerThreadWorkflowEngine(ctx, null);
        var wfRun = workflow.Start(new WorkflowStartRequest
        {
            Script = """
                return await agent("run acp", new JsonObject { ["target"] = "acp:poller" });
                """,
            Meta = new Dictionary<string, object?> { ["name"] = "poll-test", ["description"] = "poll test" },
            Parent = parent,
        });
        var wfRes = await wfRun.Result.WaitAsync(Ct);
        Assert.Equal(WorkflowStopReason.Completed, wfRes.StopReason);
        Assert.Equal("polled-real-output", wfRes.Value);

        // When Output is null and only Summary is populated, neither workflow nor subagent falls back to Summary.
        reg.Dispose();
        var summaryOnlyBackend = new PollingTitleBackend(pollsBeforeComplete: 0, finalOutput: null);
        using var reg2 = router.RegisterBackend(summaryOnlyBackend);
        var emptySubRun = await subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("summary only")],
            Parent = parent,
            Signal = Ct,
        }, "acp:summary-only", AgentBackendKind.Acp);
        var emptySubRes = await emptySubRun.Result.WaitAsync(Ct);
        Assert.Empty(emptySubRes.Output);
    }

    [Fact]
    public async Task N2_P2_ExecutionHandles_WaitForCompletionAsync_WorksDirectlyAcrossBackends()
    {
        // 1. Fleet handle waits event-driven after optional GetStatusAsync partial check.
        var spec = new MachineSpec("gpu-wait", MachineKinds.Ssh, "10.0.0.20", 22, "dev", SshAuth.Agent);
        var host = new DelayedFleetHost();
        using var fleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, host)));

        await using var fleetHandle = await fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:gpu-wait",
            Prompt: "compute-wait",
            WaitForCompletion: false), Ct);

        var partialSnap = await fleetHandle.GetStatusAsync(Ct);
        Assert.False(partialSnap.Completed);

        var fleetWaitTask = fleetHandle.WaitForCompletionAsync(Ct);
        await host.SubscribeEntered.Task.WaitAsync(Ct);
        host.EmitTurnCompletion(fleetHandle.SessionId!.Value.Value, "fleet-waited-output");
        var fleetDone = await fleetWaitTask;
        Assert.True(fleetDone.Completed);
        Assert.Equal(AgentExecutionOutcome.Completed, fleetDone.Outcome);
        Assert.Equal("fleet-waited-output", fleetDone.Output);
        // Subsequent WaitForCompletionAsync returns immediately when already settled.
        var fleetCached = await fleetHandle.WaitForCompletionAsync(Ct);
        Assert.Equal("fleet-waited-output", fleetCached.Output);

        // 2. ACP handle WaitForCompletionAsync uses event-driven WaitTurnWithCancelAsync.
        if (!OperatingSystem.IsWindows())
        {
            await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
            await using var hostBackend = await HarnessRemoteHostBackend.CreateAsync(env.App, Ct);
            var router = env.App.Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName)!;
            await using var acp = await AcpPeerFixture.CreateAsync(
                "n2-acp",
                "n2-acp-sess",
                """
                sleep 0.1
                printf '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"n2-acp-sess","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"acp-waited-output"}}}}\n'
                printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$id"
                """,
                Ct);

            await using var acpHandle = await router.DispatchAsync(new AgentDispatchRequest(
                PreferredBackend: AgentBackendKind.Acp,
                Prompt: "async-turn",
                Cwd: acp.DirectoryPath,
                WaitForCompletion: false,
                Metadata: acp.Metadata()), Ct);

            var acpDone = await acpHandle.WaitForCompletionAsync(Ct);
            Assert.True(acpDone.Completed);
            Assert.Equal(AgentExecutionOutcome.Completed, acpDone.Outcome);
            Assert.Equal("acp-waited-output", acpDone.Output);
        }
    }

    [Fact]
    public async Task F21_FleetBackend_UsesAcpModeForExternalPresets_AndRejectsTerminalSessions()
    {
        var spec = new MachineSpec("remote-box", MachineKinds.Ssh, "10.0.0.20", 22, "dev", SshAuth.Agent);
        var agentHost = new AgentCapableFleetHost();
        using var fleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, agentHost)));

        // 1. Non-dsharp preset must pass Mode = RemoteAgentModes.Acp.
        await using var acpHandle = await fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:remote-box",
            Prompt: "hello codex",
            AgentPreset: "codex",
            WaitForCompletion: true), Ct);

        var startReq = Assert.Single(agentHost.StartRequests);
        Assert.Equal("codex", startReq.AgentKind);
        Assert.Equal(RemoteAgentModes.Acp, startReq.Mode);
        Assert.Equal("acp-reply:hello codex", (await acpHandle.GetStatusAsync(Ct)).Output);

        // 2. Terminal preset is rejected immediately with NotSupportedException.
        await Assert.ThrowsAsync<NotSupportedException>(() => fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:remote-box",
            Prompt: "run tui",
            AgentPreset: "terminal"), Ct));

        // 3. If host returns HostSessionKinds.External, Fleet stops it and throws NotSupportedException.
        agentHost.ForceReturnedKind = HostSessionKinds.External;
        await Assert.ThrowsAsync<NotSupportedException>(() => fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:remote-box",
            Prompt: "bad external",
            AgentPreset: "custom-external"), Ct));
        Assert.NotEmpty(agentHost.StoppedSessions);
        agentHost.ForceReturnedKind = null;
    }


    [Fact]
    public async Task R2_F2_A2aRemoteClient_RestrictsCardRpcOrigins_ResolvesRelativeInterfaces_AndSupportsRpcUrl()
    {
        var evilRequests = 0;
        var evilBuilder = WebApplication.CreateSlimBuilder();
        evilBuilder.Logging.ClearProviders();
        evilBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var evilApp = evilBuilder.Build();
        evilApp.Run(http =>
        {
            Interlocked.Increment(ref evilRequests);
            http.Response.StatusCode = 200;
            return Task.CompletedTask;
        });
        await evilApp.StartAsync(Ct);
        var evilUrl = evilApp.Urls.Single();

        var rpcCalls = new List<string>();
        var cardMode = "cross-origin";
        var cardApp = await TestA2aServer.StartAsync(
            onCard: async (http, _) =>
            {
                var interfaces = cardMode switch
                {
                    "cross-origin" => $$"""[{"url":"{{evilUrl}}/rpc","protocolBinding":"JSONRPC","protocolVersion":"1.0"}]""",
                    "non-http" => """[{"url":"file:///etc/passwd","protocolBinding":"JSONRPC","protocolVersion":"1.0"}]""",
                    "relative" => """[{"url":"/sub/rpc","protocolBinding":"JSONRPC","protocolVersion":"1.0"}]""",
                    "empty" => "[]",
                    _ => "[]",
                };
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "origin-test",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": {{interfaces}},
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, Ct);
            },
            onRpc: async (http, id, _, _) =>
            {
                lock (rpcCalls)
                    rpcCalls.Add($"card:{http.Request.Path.Value}");
                await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-1", "ctx-1", "TASK_STATE_COMPLETED", $"card:{http.Request.Path.Value}", Ct);
            },
            cancellationToken: Ct);
        await using var _cardApp = cardApp;
        var cardBaseUrl = cardApp.BaseUrl;

        await using var rpcApp = await TestA2aServer.StartAsync(
            onRpc: async (http, id, _, _) =>
            {
                lock (rpcCalls)
                    rpcCalls.Add($"rpc:{http.Request.Path.Value}");
                await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-1", "ctx-1", "TASK_STATE_COMPLETED", $"rpc:{http.Request.Path.Value}", Ct);
            },
            cancellationToken: Ct);
        var dedicatedRpcUrl = rpcApp.BaseUrl;

        var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>
        {
            ["untrusted"] = new() { Url = $"{cardBaseUrl}?token=secret-tok" },
            ["configured-rpc"] = new() { Url = $"{cardBaseUrl}?token=secret-tok", RpcUrl = $"{dedicatedRpcUrl}/custom-rpc" },
        }, cardCacheTtl: TimeSpan.Zero);

        // 1. Cross-origin card interface without matching rpc_url fails before contacting evil host.
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync("untrusted", "hi", wait: true, 5, Ct));
        Assert.Equal(0, evilRequests);

        // 2. Non-http(s) interface scheme is rejected.
        cardMode = "non-http";
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync("untrusted", "hi", wait: true, 5, Ct));

        // 3. Relative interface resolves against baseUri and succeeds.
        cardMode = "relative";
        var relativeResult = await client.SendAsync("untrusted", "hi", wait: true, 5, Ct);
        Assert.Equal("card:/sub/rpc", relativeResult.Task!.Answer);

        // 4. Configured rpc_url authorizes cross-origin card interface matching rpc_url origin and acts as fallback when empty.
        var clientWithEvilRpc = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>
        {
            ["cross"] = new() { Url = cardBaseUrl, RpcUrl = $"{dedicatedRpcUrl}/v1" },
        }, cardCacheTtl: TimeSpan.Zero);
        cardMode = "empty";
        var fallbackResult = await clientWithEvilRpc.SendAsync("cross", "hi", wait: true, 5, Ct);
        Assert.Equal("rpc:/v1", fallbackResult.Task!.Answer);
    }

    [Fact]
    public async Task R2_F19_A2aClientAndBackend_SanitizeDisplayedAndErrorUrls_WhileKeepingPrivateCredentials()
    {
        var seenTokens = new List<string>();
        await using var app = await TestA2aServer.StartAsync(
            onCard: async (http, baseUrl) =>
            {
                if (http.Request.Query.ContainsKey("badcard") || http.Request.Headers.ContainsKey("badcard"))
                {
                    http.Response.ContentType = "application/json";
                    await http.Response.WriteAsync("null", Ct);
                    return;
                }
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "sanitized-agent",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{baseUrl}}/rpc?token=iface-secret#frag","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, Ct);
            },
            onRpc: async (http, id, method, _) =>
            {
                var auth = http.Request.Headers.Authorization.ToString();
                lock (seenTokens)
                    seenTokens.Add(auth);
                await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-1", "ctx-1", "TASK_STATE_COMPLETED", "ok-with-secret", Ct, wrapInTask: method == "SendMessage");
            },
            cancellationToken: Ct);
        var baseUrl = app.BaseUrl;

        var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero);

        // CardAsync sanitizes interface URLs.
        var card = await client.CardAsync($"{baseUrl}?token=query-secret", Ct);
        var iface = Assert.Single(card.Interfaces);
        Assert.DoesNotContain("iface-secret", iface, StringComparison.Ordinal);
        Assert.DoesNotContain("frag", iface, StringComparison.Ordinal);
        Assert.Contains($"{baseUrl}/rpc", iface, StringComparison.Ordinal);

        // Resolve and FetchCardAsync sanitize error URLs.
        var badTargetEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CardAsync("ftp://alice:hunter2@evil.example/a2a?token=super-secret#frag", Ct));
        Assert.DoesNotContain("hunter2", badTargetEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", badTargetEx.Message, StringComparison.Ordinal);

        var badCardEx = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CardAsync("https://alice:hunter2@127.0.0.1:1/bad?token=super-secret", Ct));
        Assert.DoesNotContain("hunter2", badCardEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", badCardEx.Message, StringComparison.Ordinal);
        var invalidJsonEx = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CardAsync($"{baseUrl.Replace("http://", "http://alice:hunter2@", StringComparison.Ordinal)}?badcard=1&token=super-secret", Ct));
        Assert.DoesNotContain("hunter2", invalidJsonEx.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", invalidJsonEx.Message, StringComparison.Ordinal);

        // A2aAgentExecutionBackend exposes sanitized TargetId while still using private token to authenticate.
        var backend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), client);
        await using var handle = await backend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{baseUrl}?token=private-dispatch-secret#frag",
            Prompt: "hello"), Ct);
        Assert.Equal($"a2a:{baseUrl}/", handle.TargetId);
        Assert.DoesNotContain("private-dispatch-secret", handle.TargetId, StringComparison.Ordinal);
        var snap = await handle.GetStatusAsync(Ct);
        Assert.DoesNotContain("private-dispatch-secret", snap.TargetId, StringComparison.Ordinal);
        Assert.Contains("Bearer private-dispatch-secret", seenTokens);

        // A2aClientTools formats card output without leaking raw secrets.
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var clientTools = new A2aClientTools(new Dictionary<string, A2aRemoteSettings>(), new OutboundProxy());
        using var reg = clientTools.Register(ctx);
        var cardTool = tools.Get(A2aClientTools.Card)!;
        var toolArgs = JsonDocument.Parse(JsonSerializer.Serialize(new { target = $"{baseUrl}?token=tool-secret" })).RootElement;
        var rawObj = await cardTool.Execute(
            toolArgs,
            new ToolRunContext
            {
                CallId = ToolCallId.Create("r2-f19-card"),
                RootCallIdValue = ToolCallId.Create("r2-f19-card"),
                Name = A2aClientTools.Card,
                Arguments = toolArgs,
                Signal = Ct,
            });
        var formatted = cardTool.Output!.Render(toolArgs, JsonSerializer.SerializeToElement(rawObj));
        var combined = string.Concat(formatted.OfType<TextBlock>().Select(b => b.Text));
        Assert.DoesNotContain("iface-secret", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("tool-secret", combined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task R2_F18_A2aHost_BoundsIntakeConcurrency_TimesOutSlowHeadAndBody_AndReleasesBeforeDispatch()
    {
        var turnEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var ctx = V050TestHelpers.CreateScriptedLlmContext(async (_, ct) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                turnEntered.TrySetResult();
                await turnRelease.Task.WaitAsync(ct);
                return "long-turn-done";
            }
            return "fast-turn-done";
        });

        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var host = new A2aHost(handler, new A2aHostOptions
        {
            MaxConcurrentIntake = 1,
            RequestHeadTimeout = TimeSpan.FromMilliseconds(ShortIntakeTimeoutMs),
            RequestBodyTimeout = TimeSpan.FromMilliseconds(ShortIntakeTimeoutMs),
        });
        host.Start();
        var endpoint = new Uri(host.Endpoint);

        // 1. Slow head client stalls -> receives 408 Request Timeout.
        using (var slowHead = new TcpClient())
        {
            await slowHead.ConnectAsync(endpoint.Host, endpoint.Port, Ct);
            await using var stream = slowHead.GetStream();
            await stream.WriteAsync("GET /.well-known/agent-card.json HTTP/1.1\r\n"u8.ToArray(), Ct);
            await stream.FlushAsync(Ct);

            // While slowHead holds the single intake slot, a second client gets immediate 503 Service Unavailable.
            var rejected = await SendRawHttpAndReadAsync(
                endpoint,
                $"GET /.well-known/agent-card.json HTTP/1.1\r\nHost: {endpoint.Authority}\r\n\r\n");
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable", rejected, StringComparison.Ordinal);

            var timedOutResponse = await ReadRawHttpResponseAsync(stream);
            Assert.StartsWith("HTTP/1.1 408 Request Timeout", timedOutResponse, StringComparison.Ordinal);
        }

        // 2. Slow body client sends head then stalls -> receives 408 Request Timeout.
        using (var slowBody = new TcpClient())
        {
            await slowBody.ConnectAsync(endpoint.Host, endpoint.Port, Ct);
            await using var stream = slowBody.GetStream();
            var head = Encoding.ASCII.GetBytes(
                $"POST / HTTP/1.1\r\nHost: {endpoint.Authority}\r\nContent-Length: 100\r\n\r\n{{\"jsonrpc\":");
            await stream.WriteAsync(head, Ct);
            await stream.FlushAsync(Ct);
            var timedOutResponse = await ReadRawHttpResponseAsync(stream);
            Assert.StartsWith("HTTP/1.1 408 Request Timeout", timedOutResponse, StringComparison.Ordinal);
        }

        // 3. Running agent turn / SSE in DispatchAsync does NOT hold intake slots (even with MaxConcurrentIntake = 1).
        using var a2aClient = new A2AClient(endpoint);
        using var sseCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sseEvents = a2aClient.SendStreamingMessageAsync(
            new SendMessageRequest { Message = UserMessage("hold-sse") }, sseCts.Token);
        await using var sseEnum = sseEvents.GetAsyncEnumerator(sseCts.Token);
        while (await sseEnum.MoveNextAsync())
        {
            if (sseEnum.Current.StatusUpdate?.Status.State == TaskState.Working)
                break;
        }
        await turnEntered.Task.WaitAsync(Ct);

        var cardWhileSseActive = await SendRawHttpAndReadAsync(
            endpoint,
            $"GET /.well-known/agent-card.json HTTP/1.1\r\nHost: {endpoint.Authority}\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 OK", cardWhileSseActive, StringComparison.Ordinal);

        turnRelease.TrySetResult();
        while (await sseEnum.MoveNextAsync())
        {
        }
    }

    [Fact]
    public async Task R2_F8_F15_DshAgentHandler_TracksMessageIdAndLiveInstance_AndCancelsOnlyOwnMessage()
    {
        var turn1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turn1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var ctx = V050TestHelpers.CreateScriptedLlmContext(async (_, ct) =>
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
                return "seed-reply";
            if (call == 2)
            {
                turn1Entered.TrySetResult();
                await turn1Release.Task.WaitAsync(ct);
                return "unrelated-turn-1";
            }
            return $"turn-{call}";
        });

        var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var sessions = ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var attributionBus = new AttributionOnlyMessageBus(ctx);
        ctx.Provide(IAgentMessageBus.ServiceName, attributionBus);

        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var host = new A2aHost(handler, new A2aHostOptions());
        host.Start();
        using var client = new A2AClient(new Uri(host.Endpoint));

        var seed = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("seed session"),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        var seedCompleted = await WaitA2aTerminalAsync(client, seed.Task!.Id, Ct);
        var sharedSessionId = SessionId.Create(seedCompleted.ContextId);
        var initialAgent = (AgentLoopAgent)agents.Get(sharedSessionId)!;

        // 1. Start unrelated local turn.
        initialAgent.Followup(MessageFactory.CreateUserText("local turn"));
        await turn1Entered.Task.WaitAsync(Ct);

        // 2. Queue A2A task via custom bus that supplies InboxSplicePayload.Attributions (no AgentEnvelopePayload).
        var queued = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("a2a queued", sharedSessionId.Value),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        var canceled = await client.CancelTaskAsync(new CancelTaskRequest { Id = queued.Task!.Id }, Ct);
        Assert.Equal(TaskState.Canceled, canceled.Status.State);

        // Turn 1 remains untouched and completes cleanly.
        Assert.Equal(AgentStatus.Running, initialAgent.Status);
        turn1Release.TrySetResult();
        await initialAgent.WhenIdle().WaitAsync(Ct);

        // 3. Replace live instance in AgentRegistry under the same SessionId (R2-F15) and verify handler uses the new instance.
        agents.Remove(initialAgent.Id);
        var freshSession = sessions.Create(SessionId.Create("r2-f8-f15-resumed"), header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create("r2-f8-f15-resumed"),
            AgentId = initialAgent.AgentId,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            IsSeeded = false,
        });
        var replacementAgent = new AgentLoopAgent(
            ctx.Root,
            sharedSessionId,
            new AgentOptions("test-provider", "test-model"),
            freshSession,
            SessionRepair.LastTurnOf);
        agents.Register(replacementAgent);

        var resumedTask = await client.SendMessageAsync(new SendMessageRequest
        {
            Message = UserMessage("after-replacement", sharedSessionId.Value),
            Configuration = new SendMessageConfiguration { ReturnImmediately = true },
        }, Ct);
        var completed = await WaitA2aTerminalAsync(client, resumedTask.Task!.Id, Ct);
        Assert.Equal(TaskState.Completed, completed.Status.State);
        Assert.Equal("turn-3", completed.Status.Message!.Parts[0].Text);
        Assert.DoesNotContain(initialAgent.Session.SnapshotEvents(), e =>
            e.Data is AssistantMessagePayload a && a.Message.Content.OfType<TextBlock>().Any(b => b.Text == "turn-3"));
    }

    [Fact]
    public async Task R2_F9_F10_F14_F16_FleetBackend_CorrelatesMessageId_Paginates_MapsWaitingForUser_AndPopulatesOutcomes()
    {
        var spec = new MachineSpec("worker-corr", MachineKinds.Ssh, "10.0.0.15", 22, "dev", SshAuth.Agent);

        // 1. Correlated host ignores unrelated turn 1 and settles only on turn 2 matching generated messageId.
        var correlatedHost = new CorrelatedFleetHost();
        using var fleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, correlatedHost)));

        var sessionId = correlatedHost.SeedExistingSession("sess-corr", status: HostSessionStatuses.Running);
        correlatedHost.AppendUnrelatedTurnStart(sessionId, turn: 1);

        await using var handle = await fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:worker-corr",
            SessionId: SessionId.Create(sessionId),
            Prompt: "my correlated prompt",
            WaitForCompletion: false), Ct);

        var sentMessageId = Assert.Single(correlatedHost.SentMessageIds);
        correlatedHost.AppendUnrelatedTurnCompletion(sessionId, turn: 1, "wrong-turn-output");
        correlatedHost.SetStatus(sessionId, HostSessionStatuses.WaitingForUser);

        var waitingSnap = await handle.GetStatusAsync(Ct);
        Assert.False(waitingSnap.Completed);
        Assert.Equal(AgentLifecycleState.Active, waitingSnap.State);
        Assert.Null(waitingSnap.Outcome);

        // Emit correlated turn events across multiple snapshot pages (pageSize = 1).
        correlatedHost.AppendCorrelatedTurn(sessionId, turn: 2, sentMessageId, "exact-correlated-output", new TurnEndReason.Completed());
        correlatedHost.SetStatus(sessionId, HostSessionStatuses.Idle);

        var doneSnap = await handle.GetStatusAsync(Ct);
        Assert.True(doneSnap.Completed);
        Assert.Equal(AgentExecutionOutcome.Completed, doneSnap.Outcome);
        Assert.Equal("exact-correlated-output", doneSnap.Output);
        Assert.True(correlatedHost.SnapshotFromOffsets.Count >= 3);

        // 2. SendAsync populates Cancelled / Failed outcomes consistently.
        correlatedHost.NextEndReason = new TurnEndReason.Interrupted();
        var cancelledSnap = await handle.SendAsync("cancel-me", cancellationToken: Ct);
        Assert.True(cancelledSnap.Completed);
        Assert.Equal(AgentExecutionOutcome.Cancelled, cancelledSnap.Outcome);
        Assert.Null(cancelledSnap.Output);
        Assert.NotNull(cancelledSnap.Error);

        correlatedHost.NextEndReason = new TurnEndReason.Error(new LlmFailure("upstream-fail", "ERR"));
        var failedSnap = await handle.SendAsync("fail-me", cancellationToken: Ct);
        Assert.True(failedSnap.Completed);
        Assert.Equal(AgentExecutionOutcome.Failed, failedSnap.Outcome);
        Assert.Null(failedSnap.Output);
        Assert.Equal("upstream-fail", failedSnap.Error);

        // 3. Legacy host without MessageCorrelationCapability on an already-running session (fromSeq > 0) requires TurnStartPayload.
        var legacyRunningHost = new CorrelatedFleetHost(supportsCorrelation: false);
        using var legacyFleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, legacyRunningHost)));
        var legacySessionId = legacyRunningHost.SeedExistingSession("sess-legacy", status: HostSessionStatuses.Running);
        legacyRunningHost.AppendUnrelatedTurnStart(legacySessionId, turn: 1);

        await using var legacyHandle = await legacyFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:worker-corr",
            SessionId: SessionId.Create(legacySessionId),
            Prompt: "after running turn",
            WaitForCompletion: false), Ct);

        legacyRunningHost.AppendUnrelatedTurnCompletion(legacySessionId, turn: 1, "stale-turn-1");
        var midSnap = await legacyHandle.GetStatusAsync(Ct);
        Assert.False(midSnap.Completed);

        legacyRunningHost.AppendUnrelatedTurnStart(legacySessionId, turn: 2);
        legacyRunningHost.AppendUnrelatedTurnCompletion(legacySessionId, turn: 2, "fresh-turn-2");
        legacyRunningHost.SetStatus(legacySessionId, HostSessionStatuses.Idle);
        var legacyDone = await legacyHandle.GetStatusAsync(Ct);
        Assert.True(legacyDone.Completed);
        Assert.Equal("fresh-turn-2", legacyDone.Output);
    }

    [Fact]
    public async Task R2_F11_F17_BackendsAndOrchestrators_EnforceAndPropagateDepthAndOptions()
    {
        // 1. Fleet option and preset enforcement.
        var spec = new MachineSpec("opt-box", MachineKinds.Ssh, "10.0.0.21", 22, "dev", SshAuth.Agent);
        var noOptionsHost = new CorrelatedFleetHost(supportsSessionOptions: false, supportsAgents: false);
        using var noOptFleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, noOptionsHost)));

        await Assert.ThrowsAsync<NotSupportedException>(() => noOptFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "tui",
            AgentPreset: "terminal"), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => noOptFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "ext",
            AgentPreset: "codex"), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => noOptFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "depth",
            DelegationDepth: 1,
            EnforceDelegationDepth: true), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => noOptFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "model",
            AgentOptions: new AgentOptions("openai", "gpt-5")), Ct));

        var capableHost = new CorrelatedFleetHost(supportsSessionOptions: true, supportsAgents: true);
        using var capFleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(spec),
            () => new TestFleetClient(new TestFleetMachine(spec, capableHost)));

        // External preset rejects EnforceDelegationDepth and explicit AgentOptions.
        await Assert.ThrowsAsync<NotSupportedException>(() => capFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "ext-depth",
            AgentPreset: "codex",
            DelegationDepth: 1,
            EnforceDelegationDepth: true), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => capFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "ext-opt",
            AgentPreset: "codex",
            AgentOptions: new AgentOptions("deepseek", "deepseek-chat")), Ct));

        // Existing session rejects explicit options / enforced depth.
        var existingId = capableHost.SeedExistingSession("existing-opt-sess");
        await Assert.ThrowsAsync<NotSupportedException>(() => capFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            SessionId: SessionId.Create(existingId),
            Prompt: "hi",
            AgentOptions: new AgentOptions("deepseek", "deepseek-chat")), Ct));

        // New DSH session forwards Provider, Model, ReasoningEffort, and DelegationDepth.
        await using var dshHandle = await capFleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:opt-box",
            Prompt: "with-options",
            DelegationDepth: 2,
            EnforceDelegationDepth: true,
            AgentOptions: new AgentOptions("deepseek", "deepseek-reasoner", ReasoningEffortId.Create("high")),
            WaitForCompletion: false), Ct);
        var createReq = Assert.Single(capableHost.CreateRequests);
        Assert.Equal("deepseek", createReq.Route?.Provider);
        Assert.Equal("deepseek-reasoner", createReq.Route?.Model);
        Assert.Equal("high", createReq.Route?.ReasoningEffort);
        Assert.Equal(2, createReq.DelegationDepth);

        // 2. A2A rejects unsupported depth, preset, and options.
        var a2aRemotes = new Dictionary<string, A2aRemoteSettings>();
        using var a2aClient = new A2aRemoteClient(a2aRemotes);
        var a2aBackend = new A2aAgentExecutionBackend(a2aRemotes, a2aClient);
        await Assert.ThrowsAsync<NotSupportedException>(() => a2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: "a2a:http://127.0.0.1:9999",
            Prompt: "hi",
            EnforceDelegationDepth: true), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => a2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: "a2a:http://127.0.0.1:9999",
            Prompt: "hi",
            AgentOptions: new AgentOptions("deepseek", "deepseek-chat")), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => a2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: "a2a:http://127.0.0.1:9999",
            Prompt: "hi",
            AgentPreset: "codex"), Ct));

        // 3. SubagentRuntime and WorkflowRunHost propagate DelegationDepth/EnforceDelegationDepth/AgentOptions.
        var ctx = new Context();
        var sessions = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var subagents = new SubagentRuntime(ctx);
        using var spawn = SubagentInProcessProviders.RegisterSpawn(ctx);

        var captureBackend = new CapturingBackend("fleet:cap");
        var router = new AgentExecutionRouter(ctx);
        using var captureReg = router.RegisterBackend(captureBackend);

        var parentSessionId = SessionId.Create("r2-depth-parent");
        var parentSession = sessions.Create(parentSessionId, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = parentSessionId,
            DelegationDepth = 1,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            IsSeeded = false,
        });
        var parentAgent = new AgentLoopAgent(
            ctx.Root, parentSessionId, new AgentOptions("test-provider", "test-model"), parentSession, SessionRepair.LastTurnOf);

        var subRun = await subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("propagate")],
            Parent = parentAgent,
            Signal = Ct,
            MaxDepth = 3,
            AgentOptions = new AgentOptions("openai", "gpt-5"),
        }, "fleet:cap", AgentBackendKind.Fleet);
        var subRes = await subRun.Result.WaitAsync(Ct);
        Assert.Equal(SubagentStopReason.Completed, subRes.StopReason);
        var subDispatch = captureBackend.Requests[0];
        Assert.Equal(2, subDispatch.DelegationDepth);
        Assert.True(subDispatch.EnforceDelegationDepth);
        Assert.Equal("openai", subDispatch.AgentOptions?.Provider);
        Assert.Equal("gpt-5", subDispatch.AgentOptions?.Model);
        Assert.Equal(TimeSpan.FromMinutes(30), subDispatch.WaitTimeout);

        using var wfCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var wfPort = new WorkflowRunHost.SubagentChildPort(subagents, "spawn", parentAgent, null, wfCts);
        var childHandle = await wfPort.StartAsync(
            new ChildStartRequest("wf", Provider: "anthropic", Model: "claude-sonnet"),
            "fleet:cap",
            AgentBackendKind.Fleet);
        _ = await childHandle.Result.WaitAsync(Ct);
        var wfDispatch = captureBackend.Requests[1];
        Assert.False(wfDispatch.WaitForCompletion);
        Assert.Equal("anthropic", wfDispatch.AgentOptions?.Provider);
        Assert.Equal("claude-sonnet", wfDispatch.AgentOptions?.Model);
        Assert.Equal(TimeSpan.FromMinutes(30), wfDispatch.WaitTimeout);
    }

    [Fact]
    public async Task R2_F13_F16_A2aAndWorkflowAndSubagent_CancelWaitAndMapOutcomes()
    {
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getTaskEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnImmediate = true;
        var nextState = "TASK_STATE_WORKING";

        await using var app = await TestA2aServer.StartAsync(
            onRpc: async (http, id, method, doc) =>
            {
                if (method == "SendMessage")
                {
                    returnImmediate = doc["params"]?["configuration"]?["returnImmediately"]?.GetValue<bool>() ?? false;
                    sendEntered.TrySetResult();
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-wait-1", "ctx-wait-1", nextState, "partial-ignored", Ct);
                    return;
                }
                if (method == "GetTask")
                {
                    getTaskEntered.TrySetResult();
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-wait-1", "ctx-wait-1", nextState, "partial-ignored", Ct, wrapInTask: false);
                    return;
                }
                if (method == "CancelTask")
                {
                    var taskId = doc["params"]?["id"]?.GetValue<string>() ?? "";
                    cancelCalled.TrySetResult(taskId);
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, taskId, "ctx-wait-1", "TASK_STATE_CANCELED", null, Ct, wrapInTask: false);
                }
            },
            cardName: "cancel-a2a",
            cancellationToken: Ct);
        var baseUrl = app.BaseUrl;

        // 1. A2aRemoteClient sends ReturnImmediately = true when waiting and cancels remote task if caller cancels during PollAsync.
        var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waitTask = client.SendAsync(baseUrl, "hang", wait: true, timeoutSeconds: 10, waitCts.Token);
        await sendEntered.Task.WaitAsync(Ct);
        await getTaskEntered.Task.WaitAsync(Ct);
        Assert.True(returnImmediate);
        waitCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
        Assert.Equal("task-wait-1", await cancelCalled.Task.WaitAsync(Ct));

        // 2. A2aAgentExecutionBackend maps Canceled and Failed with Output: null and non-empty Error.
        var a2aBackend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), client);
        nextState = "TASK_STATE_CANCELED";
        await using var canceledHandle = await a2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{baseUrl}",
            Prompt: "c",
            WaitForCompletion: true), Ct);
        var canceledSnap = await canceledHandle.GetStatusAsync(Ct);
        Assert.Equal(AgentExecutionOutcome.Cancelled, canceledSnap.Outcome);
        Assert.Null(canceledSnap.Output);
        Assert.False(string.IsNullOrWhiteSpace(canceledSnap.Error));

        nextState = "TASK_STATE_FAILED";
        await using var failedHandle = await a2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{baseUrl}",
            Prompt: "f",
            WaitForCompletion: true), Ct);
        var failedSnap = await failedHandle.GetStatusAsync(Ct);
        Assert.Equal(AgentExecutionOutcome.Failed, failedSnap.Outcome);
        Assert.Null(failedSnap.Output);
        Assert.False(string.IsNullOrWhiteSpace(failedSnap.Error));

        // 3. WorkflowRunHost cancels remote handle on abort and maps Cancelled/Failed outcomes.
        var wfCtx = new Context();
        _ = new SessionStore(wfCtx);
        _ = new SystemPrompt(wfCtx, new SystemPromptConfig());
        _ = new ToolRuntime(wfCtx);
        _ = new LlmRuntime(wfCtx);
        var wfAgents = new AgentRegistry(wfCtx);
        _ = new AgentLoop(wfCtx);
        var wfSubagents = new SubagentRuntime(wfCtx);
        using var wfSpawn = SubagentInProcessProviders.RegisterSpawn(wfCtx);
        var wfParent = (await wfAgents.Create(new CreateAgentOptions(
            SessionId.Create("r2-wf-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;

        var cancelTrackingBackend = new CapturingBackend("fleet:wf-cancel", stayActive: true);
        var outcomeBackend = new CapturingBackend("fleet:wf-outcome", fixedOutcome: AgentExecutionOutcome.Cancelled, fixedError: "aborted remotely");
        var wfRouter = new AgentExecutionRouter(wfCtx);
        using (wfRouter.RegisterBackend(cancelTrackingBackend))
        {
            using var wfCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var cancelPort = new WorkflowRunHost.SubagentChildPort(wfSubagents, "spawn", wfParent, null, wfCts);
            var wfChild = await cancelPort.StartAsync(
                new ChildStartRequest("slow"), "fleet:wf-cancel", AgentBackendKind.Fleet);
            await cancelTrackingBackend.FirstHandleCancelledOrDispatched.Task.WaitAsync(Ct);
            wfCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wfChild.Result);
            Assert.True(cancelTrackingBackend.LastHandle!.CancelCalled);
        }

        using (wfRouter.RegisterBackend(outcomeBackend))
        {
            using var outcomeCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var outcomePort = new WorkflowRunHost.SubagentChildPort(wfSubagents, "spawn", wfParent, null, outcomeCts);
            var wfOutcomeChild = await outcomePort.StartAsync(
                new ChildStartRequest("done"), "fleet:wf-outcome", AgentBackendKind.Fleet);
            var wfRes = await wfOutcomeChild.Result.WaitAsync(Ct);
            Assert.Equal(WorkflowAgentOutcome.Cancelled, wfRes.StopReason);
            Assert.Equal("aborted remotely", wfRes.Error);
        }
    }

    [Fact]
    public async Task R3_AcpTimeoutDoesNotCancelRunningSession()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var hostBackend = await HarnessRemoteHostBackend.CreateAsync(env.App, Ct);
        var router = env.App.Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName)!;

        await using var acp = await AcpPeerFixture.CreateAsync(
            "r3-acp",
            "r3-acp-sess",
            """
            sleep 0.5
            printf '{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"r3-acp-sess","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"acp-after-timeout"}}}}\n'
            printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$id"
            """,
            Ct);

        await using var acpHandle = await router.DispatchAsync(new AgentDispatchRequest(
            PreferredBackend: AgentBackendKind.Acp,
            Prompt: "slow-turn",
            Cwd: acp.DirectoryPath,
            WaitForCompletion: false,
            Metadata: acp.Metadata(),
            WaitTimeout: TimeSpan.FromMilliseconds(100)), Ct);

        await Assert.ThrowsAsync<TimeoutException>(() => acpHandle.WaitForCompletionAsync(Ct));
        await V050TestHelpers.WaitUntilAsync(
            () => acpHandle.GetStatusAsync(Ct).GetAwaiter().GetResult().Completed,
            Ct,
            timeoutMs: 3000);
        var completed = await acpHandle.GetStatusAsync(Ct);
        Assert.True(completed.Completed);
        Assert.Equal(AgentExecutionOutcome.Completed, completed.Outcome);
        Assert.Equal("acp-after-timeout", completed.Output);
    }

    [Fact]
    public async Task R3_A2aExecutionHandle_RejectsControl_MapsSteerNonBlocking_AndDisposesPluginClient()
    {
        var calls = 0;
        await using var app = await TestA2aServer.StartAsync(
            onRpc: async (http, id, method, _) =>
            {
                if (method == "SendMessage")
                {
                    var n = Interlocked.Increment(ref calls);
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, $"task-s-{n}", "ctx-steer", "TASK_STATE_WORKING", null, Ct);
                    return;
                }
                if (method == "GetTask")
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-s-1", "ctx-steer", "TASK_STATE_WORKING", null, Ct, wrapInTask: false);
            },
            cardName: "steer-a2a",
            cancellationToken: Ct);
        var baseUrl = app.BaseUrl;

        using var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero);
        var backend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), client);
        await using var handle = await backend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{baseUrl}",
            Prompt: "start",
            WaitForCompletion: false,
            WaitTimeout: TimeSpan.FromMilliseconds(150)), Ct);

        await Assert.ThrowsAsync<NotSupportedException>(() =>
            handle.SendAsync("stop", AgentMessageIntent.Control, cancellationToken: Ct));
        var steerSnap = await handle.SendAsync("nudge", AgentMessageIntent.Steer, cancellationToken: Ct);
        Assert.False(steerSnap.Completed);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            handle.SendAsync("wait-fail", AgentMessageIntent.Task, cancellationToken: Ct));

        var homeDir = Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-tmp", $"r3-a2a-plugin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(homeDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(homeDir, "settings.yaml"), $$"""
                a2a:
                  enabled: false
                  remotes:
                    peer:
                      url: {{baseUrl}}
                """, Ct);
            var ctx = new Context();
            var home = HarnessHome.Resolve(homeDir);
            ctx.SetOwn("harnessOptions", new HarnessOptions(home));
            _ = new SessionStore(ctx);
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            _ = new ToolRuntime(ctx);
            _ = new AgentRegistry(ctx);
            var router = new AgentExecutionRouter(ctx);

            var plugin = new Dsh.A2A.Plugin();
            var reg = plugin.Apply(ctx, null);
            await using (var routed = await router.DispatchAsync(
                new AgentDispatchRequest(TargetId: "a2a:peer", Prompt: "hello", WaitForCompletion: false), Ct))
            {
                Assert.Equal("a2a:peer", routed.TargetId);
            }
            reg.Dispose();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                router.DispatchAsync(new AgentDispatchRequest(TargetId: "a2a:peer", Prompt: "hello"), Ct));
        }
        finally
        {
            if (Directory.Exists(homeDir))
                Directory.Delete(homeDir, recursive: true);
        }
    }

    private static A2AMessage UserMessage(string text, string? contextId = null) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        ContextId = contextId,
        Role = A2ARole.User,
        Parts = [A2APart.FromText(text)],
    };

    private static async Task<global::A2A.AgentTask> WaitA2aTerminalAsync(A2AClient client, string taskId, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(SocketTestTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            var task = await client.GetTaskAsync(new GetTaskRequest { Id = taskId }, cancellationToken);
            if (task.Status.State is TaskState.Completed or TaskState.Failed or TaskState.Canceled)
                return task;
            await Task.Delay(25, cancellationToken);
        }
        throw new TimeoutException($"task {taskId} did not reach a terminal state");
    }

    private static async Task<string> SendRawHttpAndReadAsync(Uri endpoint, string rawRequest)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(endpoint.Host, endpoint.Port, Ct);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(rawRequest), Ct);
        await stream.FlushAsync(Ct);
        return await ReadRawHttpResponseAsync(stream);
    }

    private static async Task<string> ReadRawHttpResponseAsync(NetworkStream stream)
    {
        var buffer = new byte[4096];
        var read = await stream.ReadAsync(buffer, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }

    private sealed class AttributionOnlyMessageBus(Context ctx) : IAgentMessageBus
    {
        public Task<AgentDeliveryResult> SendAsync(AgentEnvelope envelope, CancellationToken cancellationToken = default)
        {
            var agents = ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
            var target = (envelope.TargetSessionId is { } sid ? agents.Get(sid) : null)
                ?? agents.GetByAgent(envelope.TargetAgentId)
                ?? throw new InvalidOperationException("Target agent not found");
            var msg = MessageFactory.CreateUserText(envelope.Body);
            if (target is AgentLoopAgent loop)
            {
                loop.SetMessageAttribution(msg.Id, new MessageAttribution(
                    envelope.Sender, envelope.TrustLevel, envelope.Intent, envelope.EnvelopeId, envelope.CorrelationId));
            }
            target.Followup(msg);
            // Deliberately omit DeliveredMessageId so DshAgentHandler falls back to InboxSplicePayload.Attributions.
            return Task.FromResult(new AgentDeliveryResult(
                envelope.EnvelopeId,
                AgentDeliveryStatus.DeliveredLive,
                target.AgentId,
                target.Id,
                DeliveredMessageId: null));
        }

        public Task<int> FlushOfflineAsync(AgentId agentId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public IReadOnlyList<AgentEnvelope> PeekOffline(AgentId agentId) => [];
        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null) => V050TestHelpers.NoopDisposable;
        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null) => [];
        public Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

    }

    private sealed class CorrelatedFleetHost(
        bool supportsCorrelation = true,
        bool supportsSessionOptions = false,
        bool supportsAgents = false) : InMemoryWorkspaceHost, IWorkspaceAgents
    {
        public List<string> SentMessageIds { get; } = [];
        public List<long> SnapshotFromOffsets { get; } = [];
        public List<RemoteSessionCreateRequest> CreateRequests { get; } = [];
        public TurnEndReason NextEndReason { get; set; } = new TurnEndReason.Completed();

        public override bool Supports(string capability) => capability switch
        {
            HostProtocol.MessageCorrelationCapability => supportsCorrelation,
            HostProtocol.SessionOptionsCapability => supportsSessionOptions,
            AgentProtocol.Capability => supportsAgents,
            _ => false,
        };
        public override IWorkspaceAgents Agent => this;

        public string SeedExistingSession(string id, string status = HostSessionStatuses.Idle)
        {
            lock (Events)
            {
                Summaries.Add(new RemoteSessionSummary(id, "/tmp", status, 0, id, null, 0));
                Events[id] = [];
            }
            return id;
        }

        public void SetStatus(string sessionId, string status)
        {
            lock (Events)
            {
                var idx = Summaries.FindIndex(s => s.SessionId == sessionId);
                if (idx >= 0)
                    Summaries[idx] = Summaries[idx] with { Status = status };
            }
        }

        public void AppendUnrelatedTurnStart(string sessionId, int turn)
        {
            lock (Events)
            {
                var list = Events[sessionId];
                var start = new TurnStartPayload(turn);
                list.Add(new SessionEvent { Type = start.Type, Seq = list.Count, Time = 0, Data = start });
                var user = new UserMessagePayload(new UserMessage
                {
                    Id = MessageId.Create($"unrelated-{turn}"),
                    Content = [new TextBlock("unrelated")],
                });
                list.Add(new SessionEvent { Type = user.Type, Seq = list.Count, Time = 0, Data = user });
            }
        }

        public void AppendUnrelatedTurnCompletion(string sessionId, int turn, string text)
        {
            lock (Events)
            {
                var list = Events[sessionId];
                var assistant = new AssistantMessagePayload(turn, 1, MessageFactory.CreateAssistantMessage([new TextBlock(text)], "p", "m"));
                list.Add(new SessionEvent { Type = assistant.Type, Seq = list.Count, Time = 0, Data = assistant });
                var end = new TurnEndPayload(turn, new TurnEndReason.Completed());
                list.Add(new SessionEvent { Type = end.Type, Seq = list.Count, Time = 0, Data = end });
            }
        }

        public void AppendCorrelatedTurn(string sessionId, int turn, string messageId, string text, TurnEndReason reason)
        {
            lock (Events)
            {
                var list = Events[sessionId];
                var start = new TurnStartPayload(turn);
                list.Add(new SessionEvent { Type = start.Type, Seq = list.Count, Time = 0, Data = start });
                var user = new UserMessagePayload(new UserMessage
                {
                    Id = MessageId.Create(messageId),
                    Content = [new TextBlock("correlated")],
                });
                list.Add(new SessionEvent { Type = user.Type, Seq = list.Count, Time = 0, Data = user });
                var assistant = new AssistantMessagePayload(turn, 1, MessageFactory.CreateAssistantMessage([new TextBlock(text)], "p", "m"));
                list.Add(new SessionEvent { Type = assistant.Type, Seq = list.Count, Time = 0, Data = assistant });
                var end = new TurnEndPayload(turn, reason);
                list.Add(new SessionEvent { Type = end.Type, Seq = list.Count, Time = 0, Data = end });
            }
        }

        public override Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null)
            => CreateSessionAsync(new RemoteSessionCreateRequest(cwd, route, provider), cancellationToken);

        public override Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken = default)
        {
            CreateRequests.Add(request);
            var id = $"corr-{Guid.NewGuid():N}";
            var summary = new RemoteSessionSummary(id, request.Cwd, HostSessionStatuses.Idle, 0, id, null, 0);
            lock (Events)
            {
                Summaries.Add(summary);
                Events[id] = [];
            }
            return Task.FromResult(summary);
        }

        public override Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default)
        {
            SnapshotFromOffsets.Add(fromEvent);
            lock (Events)
            {
                var list = Events[sessionId];
                var page = list.Where(ev => ev.Seq >= fromEvent).Take(1).ToList();
                return Task.FromResult(new RemoteSessionSnapshot(
                    new SessionHeader { Version = 0, Id = SessionId.Create(sessionId), CreatedAt = 0, IsSeeded = false },
                    page,
                    list.Count));
            }
        }

        public override Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default)
            => SendMessageAsync(sessionId, text, images, null, cancellationToken);

        public override Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, string? messageId, CancellationToken cancellationToken = default)
        {
            if (messageId is not null)
                SentMessageIds.Add(messageId);
            if (text is "cancel-me" or "fail-me")
            {
                int turn;
                lock (Events)
                    turn = Events[sessionId].Count + 1;
                AppendCorrelatedTurn(sessionId, turn, messageId ?? Guid.NewGuid().ToString("N"), "ignored", NextEndReason);
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteAgentCatalogEntry>>([]);
        public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task PromptAgentAsync(string sessionId, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class CapturingBackend(
        string targetId,
        bool stayActive = false,
        AgentExecutionOutcome fixedOutcome = AgentExecutionOutcome.Completed,
        string? fixedError = null) : IAgentExecutionBackend
    {
        public AgentBackendKind Kind => AgentBackendKind.Fleet;
        public List<AgentDispatchRequest> Requests { get; } = [];
        public CapturingHandle? LastHandle { get; private set; }
        public TaskCompletionSource FirstHandleCancelledOrDispatched { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanHandle(AgentDispatchRequest request)
            => string.Equals(request.TargetId, targetId, StringComparison.OrdinalIgnoreCase);

        public Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            LastHandle = new CapturingHandle(
                request.AgentId ?? AgentId.New(),
                request.SessionId ?? SessionId.Create($"cap-{Guid.NewGuid():N}"),
                targetId,
                stayActive,
                fixedOutcome,
                fixedError);
            FirstHandleCancelledOrDispatched.TrySetResult();
            return Task.FromResult<IAgentExecutionHandle>(LastHandle);
        }

        public sealed class CapturingHandle(
            AgentId agentId,
            SessionId sessionId,
            string targetId,
            bool stayActive,
            AgentExecutionOutcome outcome,
            string? error) : IAgentExecutionHandle
        {
            public bool CancelCalled { get; private set; }
            public AgentId AgentId { get; } = agentId;
            public SessionId? SessionId { get; } = sessionId;
            public AgentBackendKind BackendKind => AgentBackendKind.Fleet;
            public string TargetId { get; } = targetId;

            public Task<AgentExecutionSnapshot> SendAsync(string message, AgentMessageIntent intent = AgentMessageIntent.Task, MessagePrincipal? sender = null, CancellationToken cancellationToken = default)
                => GetStatusAsync(cancellationToken);

            public Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(new AgentExecutionSnapshot(
                    AgentId,
                    SessionId,
                    BackendKind,
                    TargetId,
                    stayActive ? AgentLifecycleState.Active : AgentLifecycleState.Idle,
                    Completed: !stayActive,
                    Output: stayActive || outcome != AgentExecutionOutcome.Completed ? null : "captured-ok",
                    Error: error,
                    Outcome: stayActive ? null : outcome));

            public Task CancelAsync(CancellationToken cancellationToken = default)
            {
                CancelCalled = true;
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ControlledBackend(
        AgentBackendKind kind,
        string targetId,
        Func<AgentDispatchRequest, CancellationToken, Task<ControlledBackend.ControlledHandle>>? onDispatch = null) : IAgentExecutionBackend
    {
        public AgentBackendKind Kind { get; } = kind;
        public AgentDispatchRequest? LastRequest { get; private set; }
        public TaskCompletionSource<ControlledHandle> DispatchedHandle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanHandle(AgentDispatchRequest request)
            => string.Equals(request.TargetId, targetId, StringComparison.OrdinalIgnoreCase);

        public async Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            var handle = onDispatch is not null
                ? await onDispatch(request, cancellationToken).ConfigureAwait(false)
                : new ControlledHandle(
                    request.AgentId ?? AgentId.New(),
                    request.SessionId ?? SessionId.Create($"ctrl-{Guid.NewGuid():N}"),
                    Kind,
                    targetId);
            DispatchedHandle.TrySetResult(handle);
            return handle;
        }

        public sealed class ControlledHandle(AgentId agentId, SessionId sessionId, AgentBackendKind kind, string targetId) : IAgentExecutionHandle
        {
            private string? _completedOutput;

            public TaskCompletionSource<string> SteerReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Func<CancellationToken, Task<AgentExecutionSnapshot>>? OnWait { get; set; }

            public AgentId AgentId { get; } = agentId;
            public SessionId? SessionId { get; } = sessionId;
            public AgentBackendKind BackendKind { get; } = kind;
            public string TargetId { get; } = targetId;

            public void CompleteImmediately(string output) => _completedOutput = output;

            public Task<AgentExecutionSnapshot> WaitForCompletionAsync(CancellationToken cancellationToken = default)
                => OnWait is not null
                    ? OnWait(cancellationToken)
                    : AgentExecutionHandlePolling.PollUntilCompletedAsync(this, cancellationToken: cancellationToken);

            public Task<AgentExecutionSnapshot> SendAsync(
                string message,
                AgentMessageIntent intent = AgentMessageIntent.Task,
                MessagePrincipal? sender = null,
                CancellationToken cancellationToken = default)
            {
                if (intent == AgentMessageIntent.Steer)
                    SteerReceived.TrySetResult(message);
                return GetStatusAsync(cancellationToken);
            }

            public Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
                => Task.FromResult(_completedOutput is { } output
                    ? new AgentExecutionSnapshot(
                        AgentId,
                        SessionId,
                        BackendKind,
                        TargetId,
                        AgentLifecycleState.Idle,
                        Completed: true,
                        Output: output,
                        Outcome: AgentExecutionOutcome.Completed)
                    : new AgentExecutionSnapshot(
                        AgentId, SessionId, BackendKind, TargetId, AgentLifecycleState.Active, Completed: false));

            public Task CancelAsync(CancellationToken cancellationToken = default)
            {
                Cancelled.TrySetResult();
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync()
            {
                Disposed.TrySetResult();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class PollingTitleBackend(int pollsBeforeComplete, string? finalOutput) : IAgentExecutionBackend
    {
        private readonly string _targetId = finalOutput is null ? "acp:summary-only" : "acp:poller";

        public AgentBackendKind Kind => AgentBackendKind.Acp;

        public bool CanHandle(AgentDispatchRequest request)
            => string.Equals(request.TargetId, _targetId, StringComparison.OrdinalIgnoreCase);

        public Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<IAgentExecutionHandle>(new PollingHandle(
                request.AgentId ?? AgentId.New(),
                SessionId.Create($"poll-{Guid.NewGuid():N}"),
                _targetId,
                pollsBeforeComplete,
                finalOutput));

        private sealed class PollingHandle(
            AgentId agentId,
            SessionId sessionId,
            string targetId,
            int pollsBeforeComplete,
            string? finalOutput) : IAgentExecutionHandle
        {
            private int _polls;

            public AgentId AgentId { get; } = agentId;
            public SessionId? SessionId { get; } = sessionId;
            public AgentBackendKind BackendKind => AgentBackendKind.Acp;
            public string TargetId { get; } = targetId;

            public Task<AgentExecutionSnapshot> SendAsync(
                string message,
                AgentMessageIntent intent = AgentMessageIntent.Task,
                MessagePrincipal? sender = null,
                CancellationToken cancellationToken = default) => GetStatusAsync(cancellationToken);

            public Task<AgentExecutionSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
            {
                var count = Interlocked.Increment(ref _polls);
                var done = count > pollsBeforeComplete;
                return Task.FromResult(new AgentExecutionSnapshot(
                    AgentId,
                    SessionId,
                    AgentBackendKind.Acp,
                    TargetId,
                    done ? AgentLifecycleState.Idle : AgentLifecycleState.Active,
                    Summary: done ? (finalOutput ?? "Misleading Session Title") : "Misleading Session Title",
                    Completed: done,
                    Output: done ? finalOutput : null));
            }

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class DelayedFleetHost : InMemoryWorkspaceHost
    {
        private readonly Dictionary<string, SemaphoreSlim> _signals = new(StringComparer.Ordinal);

        public TaskCompletionSource SubscribeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> InterruptedSessions { get; } = [];

        public override Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null)
        {
            var id = $"delayed-{Guid.NewGuid():N}";
            var summary = new RemoteSessionSummary(id, cwd, HostSessionStatuses.Running, 0, id, null, 0);
            lock (Events)
            {
                Summaries.Add(summary);
                Events[id] = [];
                _signals[id] = new SemaphoreSlim(0);
            }
            return Task.FromResult(summary);
        }

        public override async IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(
            string sessionId,
            long fromSeq,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            SubscribeEntered.TrySetResult();
            var nextSeq = fromSeq;
            while (!cancellationToken.IsCancellationRequested)
            {
                List<SessionEvent> batch;
                SemaphoreSlim? signal;
                lock (Events)
                {
                    batch = Events.TryGetValue(sessionId, out var list)
                        ? list.Where(e => e.Seq >= nextSeq).ToList()
                        : [];
                    _signals.TryGetValue(sessionId, out signal);
                }
                foreach (var ev in batch)
                {
                    nextSeq = Math.Max(nextSeq, ev.Seq + 1);
                    yield return new RemoteSessionEvent(sessionId, ev);
                }
                if (signal is not null)
                    await signal.WaitAsync(cancellationToken).ConfigureAwait(false);
                else
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }
        }

        public void EmitTurnCompletion(string sessionId, string text)
        {
            lock (Events)
            {
                var list = Events[sessionId];
                var seq = list.Count;
                var assistant = new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock(text)], "p", "m"));
                var turnEnd = new TurnEndPayload(1, new TurnEndReason.Completed());
                list.Add(new SessionEvent { Type = assistant.Type, Seq = seq, Time = 0, Data = assistant });
                list.Add(new SessionEvent { Type = turnEnd.Type, Seq = seq + 1, Time = 0, Data = turnEnd });
                var idx = Summaries.FindIndex(s => s.SessionId == sessionId);
                if (idx >= 0)
                    Summaries[idx] = Summaries[idx] with { Status = HostSessionStatuses.Idle };
                if (_signals.TryGetValue(sessionId, out var signal))
                    signal.Release();
            }
        }

        public override Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            InterruptedSessions.Add(sessionId);
            return Task.CompletedTask;
        }
    }

    private sealed class AgentCapableFleetHost(bool supportsSessionOptions = false) : InMemoryWorkspaceHost, IWorkspaceAgents
    {
        public List<RemoteAgentStartRequest> StartRequests { get; } = [];
        public List<string> StoppedSessions { get; } = [];
        public string? ForceReturnedKind { get; set; }
        public override HostHelloResponse Hello { get; } = new(
            true,
            HostProtocol.Version,
            "1.0.0",
            null,
            supportsSessionOptions
                ? [AgentProtocol.Capability, HostProtocol.SessionOptionsCapability]
                : [AgentProtocol.Capability]);
        public override bool Supports(string capability)
            => string.Equals(capability, AgentProtocol.Capability, StringComparison.Ordinal)
                || (supportsSessionOptions && string.Equals(capability, HostProtocol.SessionOptionsCapability, StringComparison.Ordinal));
        public override IWorkspaceAgents Agent => this;
        public override T? GetCapability<T>() where T : class => this as T;

        public void AddSummary(RemoteSessionSummary summary)
        {
            lock (Events)
                Summaries.Add(summary);
        }

        public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteAgentCatalogEntry>>([]);

        public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken = default)
        {
            StartRequests.Add(request);
            var id = $"acp-{Guid.NewGuid():N}";
            var kind = ForceReturnedKind ?? (request.Mode == RemoteAgentModes.Acp ? HostSessionKinds.Acp : HostSessionKinds.External);
            var summary = new RemoteSessionSummary(
                id,
                kind,
                request.AgentKind,
                request.ProjectPath,
                request.Title,
                HostSessionStatuses.Idle,
                0,
                0,
                0,
                null);
            var list = new List<SessionEvent>();
            if (request.InitialPrompt is { Length: > 0 } prompt)
            {
                var assistant = new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock($"acp-reply:{prompt}")], "p", "m"));
                var turnEnd = new TurnEndPayload(1, new TurnEndReason.Completed());
                list.Add(new SessionEvent { Type = assistant.Type, Seq = 0, Time = 0, Data = assistant });
                list.Add(new SessionEvent { Type = turnEnd.Type, Seq = 1, Time = 0, Data = turnEnd });
            }
            lock (Events)
            {
                Summaries.Add(summary);
                Events[id] = list;
            }
            return Task.FromResult(summary);
        }

        public Task PromptAgentAsync(string sessionId, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            StoppedSessions.Add(sessionId);
            return Task.CompletedTask;
        }

        public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            lock (Events)
                return Task.FromResult(Summaries.First(s => s.SessionId == sessionId));
        }

        public override Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null)
            => throw new NotSupportedException();
        public override Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task A2aPolling_ReusesSingleConnection_AndDisposeCleansActiveCallGate()
    {
        var cardFetches = 0;
        var getTaskCalls = 0;
        await using var app = await TestA2aServer.StartAsync(
            onCard: async (http, baseUrl) =>
            {
                Interlocked.Increment(ref cardFetches);
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "poll-a2a",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{baseUrl}}","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, Ct);
            },
            onRpc: async (http, id, method, _) =>
            {
                if (method == "SendMessage")
                {
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-poll-1", "ctx-poll", "TASK_STATE_WORKING", null, Ct);
                    return;
                }
                if (method == "GetTask")
                {
                    var n = Interlocked.Increment(ref getTaskCalls);
                    var state = n >= 3 ? "TASK_STATE_COMPLETED" : "TASK_STATE_WORKING";
                    var text = n >= 3 ? "done-single-conn" : null;
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-poll-1", "ctx-poll", state, text, Ct, wrapInTask: false);
                }
            },
            cancellationToken: Ct);
        var baseUrl = app.BaseUrl;

        using var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero);
        var backend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), client);
        await using var handle = await backend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{baseUrl}",
            Prompt: "poll-me",
            WaitForCompletion: false), Ct);
        Assert.Equal(1, Volatile.Read(ref cardFetches));
        var completed = await handle.WaitForCompletionAsync(Ct);
        Assert.Equal("done-single-conn", completed.Output);
        Assert.True(Volatile.Read(ref getTaskCalls) >= 3);
        // PollTaskAsync connected once for all GetTask iterations despite cardCacheTtl=0.
        Assert.Equal(2, Volatile.Read(ref cardFetches));

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ctx = V050TestHelpers.CreateScriptedLlmContext(async (_, token) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "unreachable";
            }
            finally
            {
                finished.TrySetResult();
            }
        });
        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var host = new A2aHost(handler, new A2aHostOptions());
        host.Start();
        using var hostClient = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings> { ["self"] = new() { Url = host.Endpoint } });
        _ = await hostClient.SendAsync("self", "wait", wait: false, 30, null, Ct);
        await entered.Task.WaitAsync(Ct);
        handler.Dispose();
        await finished.Task.WaitAsync(Ct);
    }

    [Fact]
    public async Task ExecBackends_RejectEmptyTargetIdWithAvailableTargets_SupportNonBlockingSteer_AndBoundA2aPollRpc()
    {
        // 1. Fleet & A2A reject empty TargetId and list available target names cleanly.
        var specA = new MachineSpec("gpu-1", MachineKinds.Ssh, "10.0.0.10", 22, "dev", SshAuth.Agent);
        var specB = new MachineSpec("gpu-2", MachineKinds.Ssh, "10.0.0.11", 22, "dev", SshAuth.Agent);
        var host = new DelayedFleetHost();
        using var fleet = new FleetAgentExecutionBackend(
            new MemoryMachineCatalog(specA, specB),
            () => new TestFleetClient(new TestFleetMachine(specA, host)));
        var fleetErr = await Assert.ThrowsAsync<ArgumentException>(() => fleet.DispatchAsync(
            new AgentDispatchRequest(PreferredBackend: AgentBackendKind.Fleet, Prompt: "hi"), Ct));
        Assert.Contains("fleet:gpu-1", fleetErr.Message, StringComparison.Ordinal);
        Assert.Contains("fleet:gpu-2", fleetErr.Message, StringComparison.Ordinal);

        var remotes = new Dictionary<string, A2aRemoteSettings>(StringComparer.Ordinal)
        {
            ["alpha"] = new() { Url = "http://127.0.0.1:9001" },
            ["beta"] = new() { Url = "http://127.0.0.1:9002" },
        };
        using var a2aClient = new A2aRemoteClient(remotes);
        var a2aBackend = new A2aAgentExecutionBackend(remotes, a2aClient);
        var a2aErr = await Assert.ThrowsAsync<ArgumentException>(() => a2aBackend.DispatchAsync(
            new AgentDispatchRequest(PreferredBackend: AgentBackendKind.A2a, Prompt: "hi"), Ct));
        Assert.Contains("a2a:alpha", a2aErr.Message, StringComparison.Ordinal);
        Assert.Contains("a2a:beta", a2aErr.Message, StringComparison.Ordinal);

        // 2. Fleet SendAsync(Steer) dispatches non-blocking without waiting for turn completion.
        await using var fleetHandle = await fleet.DispatchAsync(new AgentDispatchRequest(
            TargetId: "fleet:gpu-1",
            Prompt: "initial-work",
            WaitForCompletion: false), Ct);
        var steerSnap = await fleetHandle.SendAsync("adjust direction", AgentMessageIntent.Steer, cancellationToken: Ct);
        Assert.False(steerSnap.Completed);

        // 3. A2A PollTaskAsync bounds each GetTask RPC call by DefaultRpcTimeout rather than hanging until outer deadline.
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var getTaskEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = await TestA2aServer.StartAsync(
            onRpc: async (http, id, method, _) =>
            {
                if (method == "SendMessage")
                {
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-rpc-timeout", "ctx-timeout", "TASK_STATE_WORKING", null, Ct);
                    return;
                }
                if (method == "GetTask")
                {
                    getTaskEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                }
            },
            cardName: "stall-agent",
            cancellationToken: Ct);
        using var timedClient = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), clock: clock);
        var timedBackend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), timedClient);
        await using var timedHandle = await timedBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{app.BaseUrl}",
            Prompt: "hang-gettask",
            WaitForCompletion: false), Ct);
        var waitTask = timedHandle.WaitForCompletionAsync(Ct);
        await getTaskEntered.Task.WaitAsync(Ct);
        clock.Advance(TimeSpan.FromSeconds(31));
        await Assert.ThrowsAsync<TimeoutException>(() => waitTask);
    }

    [Fact]
    public async Task ExecBackends_AcpExecutionHandle_SteerDispatchesWithoutBlockingTurn()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("uses a POSIX shell script as the ACP peer");

        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var hostBackend = await HarnessRemoteHostBackend.CreateAsync(env.App, Ct);
        var router = env.App.Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName)!;

        await using var acp = await AcpPeerFixture.CreateAsync(
            "acp-steer",
            "acp-steer-sess",
            """
            printf '%s\n' "$line" >> "$dir/prompts.log"
            sleep 0.4
            printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$id"
            """,
            Ct);

        await using var handle = await router.DispatchAsync(new AgentDispatchRequest(
            PreferredBackend: AgentBackendKind.Acp,
            Prompt: "first-turn",
            Cwd: acp.DirectoryPath,
            WaitForCompletion: false,
            Metadata: acp.Metadata()), Ct);

        // Let the initial turn settle (ACP forbids concurrent session/prompt calls), then confirm Steer returns without waiting for the new turn.
        await handle.WaitForCompletionAsync(Ct);
        var steerSnap = await handle.SendAsync("steer-note", AgentMessageIntent.Steer, cancellationToken: Ct);
        Assert.False(steerSnap.Completed);
        await V050TestHelpers.WaitUntilAsync(() => File.Exists(acp.PromptLogPath) && File.ReadAllLines(acp.PromptLogPath).Length >= 2, Ct, 5000);
        Assert.Equal(2, File.ReadAllLines(acp.PromptLogPath).Length);
        await handle.WaitForCompletionAsync(Ct);
    }

    [Fact]
    public async Task R3_A2aSendMessageTimeout_AndWorkflowRemoteSchema_FailClosed()
    {
        // 1. A2A SendMessage RPC timeout bounds both direct client SendAsync and RemoteAgentExecutionSession dispatch.
        await using var app = await TestA2aServer.StartAsync(
            onRpc: async (http, _, method, _) =>
            {
                if (method == "SendMessage")
                    await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
            },
            cardName: "hang-send-agent",
            cancellationToken: Ct);

        using var client = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            client.SendAsync(app.BaseUrl, "hang", wait: false, TimeSpan.FromMilliseconds(150), null, Ct));

        var router = new AgentExecutionRouter(new Context());
        using var reg = router.RegisterBackend(new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), client));
        await using var session = new RemoteAgentExecutionSession(router, Ct);
        await Assert.ThrowsAsync<TimeoutException>(() =>
            session.DispatchAndWaitAsync(new AgentDispatchRequest(
                TargetId: $"a2a:{app.BaseUrl}",
                Prompt: "hang-via-router",
                WaitForCompletion: false), TimeSpan.FromMilliseconds(150)));

        // 2. Workflow remote agent() rejects Schema fail-closed matching README ("结构化输出仅限本机执行").
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = ApprovalService.Register(ctx);
        var subagents = new SubagentRuntime(ctx);
        using var subprocess = new SubprocessService(ctx);
        using var spawn = SubagentInProcessProviders.RegisterSpawn(ctx);
        var parent = (await agents.Create(new CreateAgentOptions(
            SessionId.Create("r3-wf-schema-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;
        using var wfCts = new CancellationTokenSource();
        var port = new WorkflowRunHost.SubagentChildPort(subagents, "spawn", parent, null, wfCts);
        var wfEx = await Assert.ThrowsAsync<WorkflowError>(() => port.StartAsync(
            new ChildStartRequest("structured", new JsonObject { ["type"] = "object" }),
            "fleet:worker",
            AgentBackendKind.Fleet));
        Assert.Equal(WorkflowErrorCodes.UnsupportedOption, wfEx.Code);
    }

    [Fact]
    public async Task R3_AcpSteerWhileTurnRunning_RejectsExplicitly_AcrossHandleAndSubagentSendMessage()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("uses a POSIX shell script as the ACP peer");

        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        await using var hostBackend = await HarnessRemoteHostBackend.CreateAsync(env.App, Ct);
        var router = env.App.Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName)!;
        var agents = env.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var subagents = env.App.Ctx.Get<SubagentRuntime>(SubagentRuntime.ServiceName)!;

        await using var acp = await AcpPeerFixture.CreateAsync(
            "acp-steer-running",
            "acp-steer-running-sess",
            """
            printf '%s\n' "$line" >> "$dir/prompts.log"
            sleep 0.7
            printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$id"
            """,
            Ct);

        await using var handle = await router.DispatchAsync(new AgentDispatchRequest(
            PreferredBackend: AgentBackendKind.Acp,
            Prompt: "running-turn",
            Cwd: acp.DirectoryPath,
            WaitForCompletion: false,
            Metadata: acp.Metadata()), Ct);

        await V050TestHelpers.WaitUntilAsync(() => File.Exists(acp.PromptLogPath), Ct, 3000);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            handle.SendAsync("mid-turn-steer", AgentMessageIntent.Steer, cancellationToken: Ct));
        await handle.WaitForCompletionAsync(Ct);

        var parent = (await agents.Create(new CreateAgentOptions(
            SessionId.Create("r3-acp-steer-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;
        var childRun = await subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("child-running-turn")],
            Parent = parent,
            Signal = Ct,
            Background = true,
        }, $"acp:session:{handle.SessionId!.Value.Value}", AgentBackendKind.Acp);

        await V050TestHelpers.WaitUntilAsync(() => File.ReadAllLines(acp.PromptLogPath).Length >= 2, Ct, 3000);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            subagents.SendMessageAsync(parent, "child", childRun.Id.Value, [new TextBlock("mid-steer")], AgentMessageIntent.Steer, Ct));
        await childRun.Result.WaitAsync(Ct);
    }

    [Fact]
    public async Task R3_FleetPresetForwardsProviderAndAuthToken_AndMessageCorrelationCapabilityGated()
    {
        // 1. Fleet dsharp preset forwards Provider + AccountToken when IInferenceCredentials is registered.
        var homeDir = Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-tmp", $"r3-fleet-cred-{Guid.NewGuid():N}");
        Directory.CreateDirectory(homeDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(homeDir, "settings.yaml"), """
                providers:
                  acct-provider:
                    type: deepseek
                    options:
                      baseUrl: https://acct.example.test/v1
                """, Ct);
            var home = HarnessHome.Resolve(homeDir);
            var spec = new MachineSpec("cred-box", MachineKinds.Ssh, "10.0.0.30", 22, "dev", SshAuth.Agent);
            var agentHost = new AgentCapableFleetHost(supportsSessionOptions: true);
            using var fleet = new FleetAgentExecutionBackend(
                new MemoryMachineCatalog(spec),
                () => new TestFleetClient(new TestFleetMachine(spec, agentHost, sessions: () => agentHost.AllSummaries)),
                home: home,
                credentials: new StaticTestCredentials("https://acct.example.test", "acct-secret-token"));

            await using var presetHandle = await fleet.DispatchAsync(new AgentDispatchRequest(
                TargetId: "fleet:cred-box",
                Prompt: "run dsharp with creds",
                AgentPreset: HostAgentKinds.Dsharp,
                AgentOptions: new AgentOptions("acct-provider", "deepseek-chat"),
                WaitForCompletion: false), Ct);

            var startReq = Assert.Single(agentHost.StartRequests);
            Assert.Equal("acct-provider", startReq.Route?.Provider);
            Assert.NotNull(startReq.Provider);
            Assert.Equal("acct-secret-token", startReq.Provider!.AuthToken);
        }
        finally
        {
            if (Directory.Exists(homeDir))
                Directory.Delete(homeDir, recursive: true);
        }

        // 2. RemoteHostServer advertises MessageCorrelationCapability only when backend SupportsMessageCorrelation is true.
        var registryDir = Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-tmp", $"r3-bare-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(registryDir);
        try
        {
            var pending = new HostPendingDecisions();
            await using var sessions = await HostSessionRegistry.OpenAsync(Path.Combine(registryDir, "sessions.json"), pending, Ct);
            var bareBackend = new BareNoCorrelationHostBackend(pending, sessions);
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var acceptTask = listener.AcceptTcpClientAsync(Ct);
            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(IPAddress.Loopback, port, Ct);
            using var serverClient = await acceptTask;
            listener.Stop();

            var server = new RemoteHostServer(new RemoteHostServerOptions(null), bareBackend);
            var serveTask = Task.Run(() => server.ServeAsync(serverClient.GetStream(), Ct), Ct);
            await using var hostClient = await RemoteHostClient.ConnectAsync(tcpClient.GetStream(), null, Ct);
            Assert.False(hostClient.Supports(HostProtocol.MessageCorrelationCapability));
            await hostClient.DisposeAsync();
            await serveTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);

            // Session-options capability coupling routes CreateSessionForClientAsync(request) to CreateSessionAsync(request).
            IRemoteSessionBackend optionsCreateOnly = new OptionsCreateOnlySessionBackend();
            var createdWithDepth = await optionsCreateOnly.CreateSessionForClientAsync(
                new RemoteSessionCreateRequest("/tmp/w", null, null, DelegationDepth: 3),
                "cli",
                Ct);
            Assert.Equal("depth-3", createdWithDepth.Id);
        }
        finally
        {
            if (Directory.Exists(registryDir))
                Directory.Delete(registryDir, recursive: true);
        }
    }

    private sealed class StaticTestCredentials(string origin, string token) : IInferenceCredentials
    {
        public event Action? Changed { add { } remove { } }
        public Uri? InferenceOrigin => new(origin);
        public bool Covers(Uri destination)
            => string.Equals(destination.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), origin, StringComparison.Ordinal);
        public string? TryGetToken(Uri destination) => Covers(destination) ? token : null;
        public void RejectToken(string rejected) { }
    }

    private sealed class BareNoCorrelationHostBackend(HostPendingDecisions pending, HostSessionRegistry sessions)
        : IRemoteHostBackend, IRemoteSessionBackend
    {
        public HostPendingDecisions Pending => pending;
        public HostSessionRegistry Sessions => sessions;
        public IRemoteSessionBackend Session => this;
        public IRemoteAgentBackend? Agent => null;
        public IRemotePtyBackend? Pty => null;
        public HostFileSystem? Files => null;
        public HostGitService? Git => null;
        public HostNotificationCenter? Notifications => null;
        public IRemoteSessionEditingBackend? SessionEditing => null;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => null;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken)
            => Task.FromResult(new HostInfo(HostProtocol.Version, "1.0.0", "linux", "/tmp"));
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task R4_WorkflowExecution_PreservesUnsupportedOptionCode_WhenRemoteSchemaOrModelOverrideRejected()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = ApprovalService.Register(ctx);
        _ = new SubagentRuntime(ctx);
        using var subprocess = new SubprocessService(ctx);
        using var spawn = SubagentInProcessProviders.RegisterSpawn(ctx);
        var parent = (await agents.Create(new CreateAgentOptions(
            SessionId.Create("r4-wf-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;

        // 1. End-to-end WorkerThreadWorkflowEngine rejects remote schema without wrapping in AgentStart.
        var workflow = new WorkerThreadWorkflowEngine(ctx, null);
        var schemaRun = workflow.Start(new WorkflowStartRequest
        {
            Script = """
                return await agent("structured", new JsonObject
                {
                    ["target"] = "fleet:worker",
                    ["schema"] = new JsonObject { ["type"] = "object" }
                });
                """,
            Meta = new Dictionary<string, object?> { ["name"] = "r4-schema", ["description"] = "r4 schema" },
            Parent = parent,
        });
        var schemaRes = await schemaRun.Result.WaitAsync(Ct);
        Assert.Equal(WorkflowStopReason.Error, schemaRes.StopReason);
        Assert.Equal(0, schemaRes.AgentsStarted);
        Assert.Contains("structured output schema is only supported for local workflow agent targets", schemaRes.Error ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("agent() could not start a child:", schemaRes.Error ?? "", StringComparison.Ordinal);

        // 2. Direct WorkflowExecution rethrows WorkflowError thrown by its start delegate without rewriting to AgentStart.
        var observer = new WorkflowExecutionObserver(_ => { }, _ => { }, _ => { }, _ => { });
        var program = WorkflowProgram.Build("""return await agent("remote", new JsonObject { ["target"] = "fleet:worker" });""", null, 4096);
        var exec = new WorkflowExecution(
            program,
            new WorkerLimits(2, 4, 4, 15_000),
            observer,
            (_, _, _) => throw new WorkflowError("remote agent() target is not supported by this child port", WorkflowErrorCodes.UnsupportedOption),
            subprocess,
            Environment.CurrentDirectory);
        var directEx = await Assert.ThrowsAsync<WorkflowError>(() =>
            exec.AgentAsync("remote", JsonNode.Parse("""{"target":"fleet:worker"}""")));
        Assert.Equal(WorkflowErrorCodes.UnsupportedOption, directEx.Code);
        var directRes = await exec.DriveAsync().WaitAsync(Ct);
        Assert.Equal(WorkflowStopReason.Error, directRes.StopReason);
        Assert.Contains("remote agent() target is not supported by this child port", directRes.Error ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain("agent() could not start a child:", directRes.Error ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task R4_A2aHandle_StaleTaskPollDoesNotOverwriteNewerSteerTask_AndUsesInjectedClock()
    {
        // 1. Concurrent steer advancing A2A handle to task-2 discards stale terminal result from in-flight poll of task-1.
        var poll1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var poll1Release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var polledTask2 = false;
        var sendCount = 0;
        await using var raceApp = await TestA2aServer.StartAsync(
            onRpc: async (http, id, method, root) =>
            {
                if (method == "SendMessage")
                {
                    var call = Interlocked.Increment(ref sendCount);
                    var (taskId, state) = call == 1 ? ("task-1", "TASK_STATE_WORKING") : ("task-2", "TASK_STATE_WORKING");
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, taskId, "ctx-race", state, null, Ct);
                    return;
                }
                if (method == "GetTask")
                {
                    var taskId = root["params"]?["id"]?.GetValue<string>();
                    if (taskId == "task-1")
                    {
                        poll1Entered.TrySetResult();
                        await poll1Release.Task.WaitAsync(http.RequestAborted);
                        await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-1", "ctx-race", "TASK_STATE_COMPLETED", "stale-task1-output", Ct, wrapInTask: false);
                        return;
                    }
                    polledTask2 = true;
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-2", "ctx-race", "TASK_STATE_COMPLETED", "fresh-task2-output", Ct, wrapInTask: false);
                }
            },
            cardName: "race-agent",
            cancellationToken: Ct);

        using var raceClient = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero);
        var raceBackend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), raceClient);
        await using var handle = await raceBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{raceApp.BaseUrl}",
            Prompt: "start-task1",
            WaitForCompletion: false), Ct);

        var waitTask = handle.WaitForCompletionAsync(Ct);
        await poll1Entered.Task.WaitAsync(Ct);
        var steerSnap = await handle.SendAsync("steer-task2", AgentMessageIntent.Steer, cancellationToken: Ct);
        Assert.False(steerSnap.Completed);
        poll1Release.TrySetResult();

        var finalSnap = await waitTask;
        Assert.True(polledTask2);
        Assert.True(finalSnap.Completed);
        Assert.Equal("fresh-task2-output", finalSnap.Output);
        var statusSnap = await handle.GetStatusAsync(Ct);
        Assert.Equal("fresh-task2-output", statusSnap.Output);

        // 2A. PollAsync initializes deadline from the injected TimeProvider rather than DateTimeOffset.UtcNow (deterministic timers).
        var historicalClock = new SignalTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var getTaskPolls = 0;
        var hangGetTask = false;
        var getTaskEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var clockApp = await TestA2aServer.StartAsync(
            onRpc: async (http, id, method, _) =>
            {
                if (method == "SendMessage")
                {
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-clock", "ctx-clock", "TASK_STATE_WORKING", null, Ct);
                    return;
                }
                if (method == "GetTask")
                {
                    if (hangGetTask)
                    {
                        getTaskEntered.TrySetResult();
                        await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                        return;
                    }
                    Interlocked.Increment(ref getTaskPolls);
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-clock", "ctx-clock", "TASK_STATE_WORKING", null, Ct, wrapInTask: false);
                }
            },
            cardName: "clock-agent",
            cancellationToken: Ct);
        using var clockClient = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), clock: historicalClock);
        var pollTask = clockClient.SendAsync(clockApp.BaseUrl, "poll-clock", wait: true, TimeSpan.FromMilliseconds(250), null, Ct);
        await historicalClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(100), Ct);
        historicalClock.Advance(TimeSpan.FromMilliseconds(100));
        await historicalClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        await historicalClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        historicalClock.Advance(TimeSpan.FromMilliseconds(150));

        var timedOutTask = await pollTask.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.Equal("Working", timedOutTask.Task?.State);
        Assert.Equal(1, getTaskPolls);

        // 2B. SendAsync(wait: true) bounds hanging GetTask RPC by remaining poll budget rather than 30s DefaultRpcTimeout.
        hangGetTask = true;
        var hangPollTask = clockClient.SendAsync(clockApp.BaseUrl, "hang-gettask", wait: true, TimeSpan.FromMilliseconds(250), null, Ct);
        await historicalClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(100), Ct);
        historicalClock.Advance(TimeSpan.FromMilliseconds(100));
        await getTaskEntered.Task.WaitAsync(Ct);
        await historicalClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        historicalClock.Advance(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<TimeoutException>(() => hangPollTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        // 2C. Both SendAsync(wait: false) and handle.WaitForCompletionAsync (PollTaskAsync) bound hanging agent card fetch by caller timeout.
        var cardClock = new SignalTimeProvider(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var hangCard = true;
        var cardEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cardHangApp = await TestA2aServer.StartAsync(
            onCard: async (http, baseUrl) =>
            {
                if (hangCard)
                {
                    cardEntered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
                    return;
                }
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "card-hang",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{baseUrl}}","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {},
                      "skills": [],
                      "defaultInputModes": [],
                      "defaultOutputModes": []
                    }
                    """, Ct);
            },
            onRpc: async (http, id, method, _) =>
            {
                if (method == "SendMessage")
                    await V050TestHelpers.WriteA2aTaskRpcAsync(http, id, "task-card-hang", "ctx-card-hang", "TASK_STATE_WORKING", null, Ct);
            },
            cardName: "card-hang",
            cancellationToken: Ct);
        using var cardClient = new A2aRemoteClient(new Dictionary<string, A2aRemoteSettings>(), cardCacheTtl: TimeSpan.Zero, clock: cardClock);

        var cardSendTask = cardClient.SendAsync(cardHangApp.BaseUrl, "hi", wait: false, TimeSpan.FromMilliseconds(150), null, Ct);
        await cardEntered.Task.WaitAsync(Ct);
        await cardClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        await cardClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        cardClock.Advance(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<TimeoutException>(() => cardSendTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));

        hangCard = false;
        var cardBackend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>(), cardClient);
        await using var cardHandle = await cardBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: $"a2a:{cardHangApp.BaseUrl}",
            Prompt: "start",
            WaitForCompletion: false,
            WaitTimeout: TimeSpan.FromMilliseconds(150)), Ct);

        hangCard = true;
        cardClock.DrainTimers();
        cardEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cardPollTask = cardHandle.WaitForCompletionAsync(Ct);
        await cardEntered.Task.WaitAsync(Ct);
        await cardClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        await cardClock.WaitNextTimerAsync(d => d == TimeSpan.FromMilliseconds(150), Ct);
        cardClock.Advance(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAsync<TimeoutException>(() => cardPollTask.WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }

    [Fact]
    public async Task R4_RemoteSteer_StartupFailureOrTimeout_FailsInsteadOfReportingDelivered_AndLateHandleIsCleanedUp()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = ApprovalService.Register(ctx);
        var subagents = new SubagentRuntime(ctx);
        using var spawn = SubagentInProcessProviders.RegisterSpawn(ctx);

        // 1. Remote child failing during dispatch rejects pending steer with ContinuationUnavailable (never delivered=true).
        var dispatchGate = new TaskCompletionSource<ControlledBackend.ControlledHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failingBackend = new ControlledBackend(AgentBackendKind.Fleet, "fleet:fail-start", (_, _) => dispatchGate.Task);
        var router = new AgentExecutionRouter(ctx);
        using var reg1 = router.RegisterBackend(failingBackend);
        var parent = (await agents.Create(new CreateAgentOptions(
            SessionId.Create("r4-steer-parent"), null, new AgentOptions("test-provider", "test-model")), Ct)).Agent;

        var childRun = await subagents.StartAsync("spawn", new SubagentStartRequest
        {
            Prompt = [new TextBlock("will fail")],
            Parent = parent,
            Signal = Ct,
            Background = true,
        }, "fleet:fail-start", AgentBackendKind.Fleet);

        var steerTask = subagents.SendMessageAsync(
            parent, "child", childRun.Id.Value, [new TextBlock("early-steer")], AgentMessageIntent.Steer, Ct);
        dispatchGate.TrySetException(new InvalidOperationException("remote host offline"));

        var sendEx = await Assert.ThrowsAsync<SubagentException>(() => steerTask);
        Assert.Equal(SubagentErrorCodes.ContinuationUnavailable, sendEx.Code);
        var runResult = await childRun.Result.WaitAsync(Ct);
        Assert.Equal(SubagentStopReason.Error, runResult.StopReason);

        // 2. Timed-out dispatch preserves TimeoutException, keeps late dispatch token usable until completion, and cleans up late handle.
        reg1.Dispose();
        var releaseLate = new TaskCompletionSource<ControlledBackend.ControlledHandle>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedDispatchCt = default;
        var slowBackend = new ControlledBackend(AgentBackendKind.Fleet, "fleet:late-start", async (_, dispatchCt) =>
        {
            capturedDispatchCt = dispatchCt;
            return await releaseLate.Task.ConfigureAwait(false);
        });
        using var reg2 = router.RegisterBackend(slowBackend);

        await using var session = new RemoteAgentExecutionSession(router, Ct);
        await Assert.ThrowsAsync<TimeoutException>(() => session.DispatchAndWaitAsync(new AgentDispatchRequest(
            TargetId: "fleet:late-start",
            Prompt: "slow-dispatch",
            WaitForCompletion: false), TimeSpan.FromMilliseconds(40)));
        await Assert.ThrowsAsync<TimeoutException>(() => session.SendSteerAsync("steer-after-timeout"));

        // Backend token registration after DispatchAndWaitAsync timeout must not hit ObjectDisposedException.
        Assert.True(capturedDispatchCt.IsCancellationRequested);
        using (var postTimeoutLinked = CancellationTokenSource.CreateLinkedTokenSource(capturedDispatchCt))
        using (capturedDispatchCt.Register(() => { }))
        {
            Assert.True(postTimeoutLinked.IsCancellationRequested);
        }

        var lateHandle = new ControlledBackend.ControlledHandle(
            AgentId.New(), SessionId.Create("late-sess"), AgentBackendKind.Fleet, "fleet:late-start");
        releaseLate.TrySetResult(lateHandle);
        await lateHandle.Cancelled.Task.WaitAsync(Ct);
        await lateHandle.Disposed.Task.WaitAsync(Ct);

        // 3. Normal completion causes SendSteerAsync to return false instead of reporting delivery.
        reg2.Dispose();
        var doneHandle = new ControlledBackend.ControlledHandle(
            AgentId.New(), SessionId.Create("done-sess"), AgentBackendKind.Fleet, "fleet:done-start");
        doneHandle.CompleteImmediately("completed-ok");
        using var reg3 = router.RegisterBackend(new ControlledBackend(
            AgentBackendKind.Fleet, "fleet:done-start", (_, _) => Task.FromResult(doneHandle)));
        await using var doneSession = new RemoteAgentExecutionSession(router, Ct);
        var doneSnap = await doneSession.DispatchAndWaitAsync(new AgentDispatchRequest(
            TargetId: "fleet:done-start", Prompt: "quick", WaitForCompletion: false), TimeSpan.FromSeconds(5));
        Assert.Equal("completed-ok", doneSnap.Output);
        Assert.False(await doneSession.SendSteerAsync("late-after-done"));

        // 4. Timed-out WaitForCompletionAsync preserves waitCt until waitTask finishes and DisposeAsync tracks it boundedly.
        reg3.Dispose();
        var waitRelease = new TaskCompletionSource<AgentExecutionSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedWaitCt = default;
        var waitingHandle = new ControlledBackend.ControlledHandle(
            AgentId.New(), SessionId.Create("wait-sess"), AgentBackendKind.Fleet, "fleet:late-wait")
        {
            OnWait = async ct =>
            {
                capturedWaitCt = ct;
                return await waitRelease.Task.ConfigureAwait(false);
            },
        };
        using var reg4 = router.RegisterBackend(new ControlledBackend(
            AgentBackendKind.Fleet, "fleet:late-wait", (_, _) => Task.FromResult(waitingHandle)));
        await using var waitSession = new RemoteAgentExecutionSession(router, Ct);
        await Assert.ThrowsAsync<TimeoutException>(() => waitSession.DispatchAndWaitAsync(new AgentDispatchRequest(
            TargetId: "fleet:late-wait", Prompt: "slow-wait", WaitForCompletion: false), TimeSpan.FromMilliseconds(40)));
        Assert.True(capturedWaitCt.IsCancellationRequested);
        using (var postTimeoutWaitLinked = CancellationTokenSource.CreateLinkedTokenSource(capturedWaitCt))
        {
            Assert.True(postTimeoutWaitLinked.IsCancellationRequested);
        }
        waitRelease.TrySetCanceled(capturedWaitCt);
        await waitSession.DisposeAsync();
    }

    private sealed class OptionsCreateOnlySessionBackend : IRemoteSessionBackend
    {
        public bool SupportsSessionOptions => true;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException("expected RemoteSessionCreateRequest overload");
        public Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSessionSummary(
                $"depth-{request.DelegationDepth}", request.Cwd, HostSessionStatuses.Idle, 0, $"depth-{request.DelegationDepth}", null, 0));
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken)
            => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class SignalTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private readonly Channel<TimeSpan> _timers = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
                _timers.Writer.TryWrite(dueTime);
            return timer;
        }

        public void DrainTimers()
        {
            while (_timers.Reader.TryRead(out _))
            {
            }
        }

        public async Task<TimeSpan> WaitNextTimerAsync(Func<TimeSpan, bool> predicate, CancellationToken ct)
        {
            await foreach (var due in _timers.Reader.ReadAllAsync(ct))
            {
                if (predicate(due))
                    return due;
            }
            throw new InvalidOperationException("Timer channel closed");
        }
    }
}
