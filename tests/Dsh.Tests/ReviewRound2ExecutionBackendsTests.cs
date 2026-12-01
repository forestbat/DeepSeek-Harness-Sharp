using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.A2A;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Llm;
using Dsh.Ma2a;
using Dsh.Ma2a.Tools;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Sdk;
using Dsh.Subagent;
using Dsh.Workflow;
using Dsh.Workspace;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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

public sealed class ReviewRound2ExecutionBackendsTests
{
    private const int ShortIntakeTimeoutMs = 200;
    private const int SocketTestTimeoutSeconds = 10;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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
        var cardBuilder = WebApplication.CreateSlimBuilder();
        cardBuilder.Logging.ClearProviders();
        cardBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var cardApp = cardBuilder.Build();
        string? cardBaseUrl = null;
        cardApp.Run(async http =>
        {
            if (http.Request.Path == "/.well-known/agent-card.json")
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
                return;
            }

            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(Ct);
            var doc = JsonNode.Parse(body)!.AsObject();
            var id = doc["id"]!.DeepClone();
            lock (rpcCalls)
                rpcCalls.Add($"card:{http.Request.Path.Value}");
            await WriteCompletedRpcAsync(http, id, $"card:{http.Request.Path.Value}", Ct);
        });
        await cardApp.StartAsync(Ct);
        cardBaseUrl = cardApp.Urls.Single();

        var rpcBuilder = WebApplication.CreateSlimBuilder();
        rpcBuilder.Logging.ClearProviders();
        rpcBuilder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var rpcApp = rpcBuilder.Build();
        rpcApp.Run(async http =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(Ct);
            var doc = JsonNode.Parse(body)!.AsObject();
            var id = doc["id"]!.DeepClone();
            lock (rpcCalls)
                rpcCalls.Add($"rpc:{http.Request.Path.Value}");
            await WriteCompletedRpcAsync(http, id, $"rpc:{http.Request.Path.Value}", Ct);
        });
        await rpcApp.StartAsync(Ct);
        var dedicatedRpcUrl = rpcApp.Urls.Single();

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
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        string? baseUrl = null;
        app.Run(async http =>
        {
            var auth = http.Request.Headers.Authorization.ToString();
            if (http.Request.Path == "/.well-known/agent-card.json")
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
                return;
            }

            lock (seenTokens)
                seenTokens.Add(auth);
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(Ct);
            var doc = JsonNode.Parse(body)!.AsObject();
            var id = doc["id"]!.DeepClone();
            var method = doc["method"]?.GetValue<string>();
            await WriteTaskRpcAsync(http, id, "task-1", "ctx-1", "TASK_STATE_COMPLETED", "ok-with-secret", Ct, wrapInTask: method == "SendMessage");
        });
        await app.StartAsync(Ct);
        baseUrl = app.Urls.Single();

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

        var ctx = CreateScriptedLlmContext(async (_, ct) =>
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

        var ctx = CreateScriptedLlmContext(async (_, ct) =>
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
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

        var sharedSessionId = SessionId.Create("r2-f8-f15-shared");
        var initialHandle = await agents.Create(new CreateAgentOptions(
            sharedSessionId, null, new AgentOptions("test-provider", "test-model")), Ct);
        var initialAgent = (AgentLoopAgent)initialHandle.Agent;

        using var handler = new DshAgentHandler(ctx, "test-provider", "test-model");
        using var exposed = handler.ExposeSession(sharedSessionId);
        using var host = new A2aHost(handler, new A2aHostOptions());
        host.Start();
        using var client = new A2AClient(new Uri(host.Endpoint));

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
        initialHandle.Dispose.Dispose();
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
        Assert.Equal("turn-2", completed.Status.Message!.Parts[0].Text);
        Assert.DoesNotContain(initialAgent.Session.SnapshotEvents(), e =>
            e.Data is AssistantMessagePayload a && a.Message.Content.OfType<TextBlock>().Any(b => b.Text == "turn-2"));
    }

    [Fact]
    public async Task R2_F9_F10_F14_F16_FleetBackend_CorrelatesMessageId_Paginates_MapsWaitingForUser_AndPopulatesOutcomes()
    {
        var spec = new MachineSpec("worker-corr", MachineKinds.Ssh, "10.0.0.15", 22, "dev", SshAuth.Agent);

        // 1. Correlated host ignores unrelated turn 1 and settles only on turn 2 matching generated messageId.
        var correlatedHost = new CorrelatedFleetHost();
        using var fleet = new FleetAgentExecutionBackend(
            new MemoryCatalog(spec),
            () => new MemoryFleetClient(new MemoryFleetMachine(spec, correlatedHost)));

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
            new MemoryCatalog(spec),
            () => new MemoryFleetClient(new MemoryFleetMachine(spec, legacyRunningHost)));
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
            new MemoryCatalog(spec),
            () => new MemoryFleetClient(new MemoryFleetMachine(spec, noOptionsHost)));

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
            new MemoryCatalog(spec),
            () => new MemoryFleetClient(new MemoryFleetMachine(spec, capableHost)));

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
        Assert.Equal("deepseek", createReq.Provider);
        Assert.Equal("deepseek-reasoner", createReq.Model);
        Assert.Equal("high", createReq.ReasoningEffort);
        Assert.Equal(2, createReq.DelegationDepth);

        // 2. A2A & MA2A reject unsupported depth, preset, and options.
        var a2aBackend = new A2aAgentExecutionBackend(new Dictionary<string, A2aRemoteSettings>());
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

        var ma2aBackend = new Ma2aAgentExecutionBackend();
        await Assert.ThrowsAsync<NotSupportedException>(() => ma2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: "ma2a:agent",
            Prompt: "hi",
            EnforceDelegationDepth: true), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => ma2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: "ma2a:agent",
            Prompt: "hi",
            AgentOptions: new AgentOptions("deepseek", "deepseek-chat")), Ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => ma2aBackend.DispatchAsync(new AgentDispatchRequest(
            TargetId: "ma2a:agent",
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
        var router = new SimpleRouter(captureBackend);
        ctx.Provide(IAgentExecutionRouter.ServiceName, router);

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
    }

    [Fact]
    public async Task R2_F13_F16_A2aAndWorkflowAndSubagent_CancelWaitAndMapOutcomes()
    {
        var sendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getTaskEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelCalled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var returnImmediate = true;
        var nextState = "TASK_STATE_WORKING";

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        string? baseUrl = null;
        app.Run(async http =>
        {
            if (http.Request.Path == "/.well-known/agent-card.json")
            {
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync($$"""
                    {
                      "name": "cancel-a2a",
                      "description": "test",
                      "version": "1.0",
                      "supportedInterfaces": [{"url":"{{baseUrl}}","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
                      "capabilities": {"streaming": false},
                      "defaultInputModes": ["text/plain"],
                      "defaultOutputModes": ["text/plain"],
                      "skills": []
                    }
                    """, Ct);
                return;
            }
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync(Ct);
            var doc = JsonNode.Parse(body)!.AsObject();
            var id = doc["id"]!.DeepClone();
            var method = doc["method"]!.GetValue<string>();
            if (method == "SendMessage")
            {
                returnImmediate = doc["params"]?["configuration"]?["returnImmediately"]?.GetValue<bool>() ?? false;
                sendEntered.TrySetResult();
                await WriteTaskRpcAsync(http, id, "task-wait-1", "ctx-wait-1", nextState, "partial-ignored", Ct);
                return;
            }
            if (method == "GetTask")
            {
                getTaskEntered.TrySetResult();
                await WriteTaskRpcAsync(http, id, "task-wait-1", "ctx-wait-1", nextState, "partial-ignored", Ct, wrapInTask: false);
                return;
            }
            if (method == "CancelTask")
            {
                var taskId = doc["params"]?["id"]?.GetValue<string>() ?? "";
                cancelCalled.TrySetResult(taskId);
                await WriteTaskRpcAsync(http, id, taskId, "ctx-wait-1", "TASK_STATE_CANCELED", null, Ct, wrapInTask: false);
                return;
            }
        });
        await app.StartAsync(Ct);
        baseUrl = app.Urls.Single();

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
        wfCtx.Provide(IAgentExecutionRouter.ServiceName, new SimpleRouter(cancelTrackingBackend, outcomeBackend));
        using var wfCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var cancelPort = new WorkflowRunHost.SubagentChildPort(wfSubagents, "spawn", wfParent, null, wfCts);
        var wfChild = await cancelPort.StartAsync(
            new ChildStartRequest("slow"), "fleet:wf-cancel", AgentBackendKind.Fleet);
        await cancelTrackingBackend.FirstHandleCancelledOrDispatched.Task.WaitAsync(Ct);
        wfCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wfChild.Result);
        Assert.True(cancelTrackingBackend.LastHandle!.CancelCalled);

        using var outcomeCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var outcomePort = new WorkflowRunHost.SubagentChildPort(wfSubagents, "spawn", wfParent, null, outcomeCts);
        var wfOutcomeChild = await outcomePort.StartAsync(
            new ChildStartRequest("done"), "fleet:wf-outcome", AgentBackendKind.Fleet);
        var wfRes = await wfOutcomeChild.Result.WaitAsync(Ct);
        Assert.Equal(WorkflowAgentOutcome.Cancelled, wfRes.StopReason);
    }

    [Fact]
    public async Task R2_F13_F16_Ma2aBackend_CancelsOnWaitAbort_AndMapsOutcomes()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("uses a Unix domain socket test double for the MA2A daemon");

        var stateDir = Path.Combine(TempTree.RepositoryRoot, ".m2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(stateDir, "run-v1"));
        var socketPath = Path.Combine(stateDir, "run-v1", "control.sock");
        await using var server = new FakeMa2aControlServer(socketPath);
        server.Start();

        try
        {
            var backend = new Ma2aAgentExecutionBackend(stateDir);

            // 1. WaitForCompletion cancellation triggers best-effort agent_task_cancel before rethrowing.
            server.InspectState = "working";
            using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var waitTask = backend.DispatchAsync(new AgentDispatchRequest(
                TargetId: "ma2a:local:worker",
                Prompt: "slow",
                WaitForCompletion: true), abortCts.Token);
            await server.InspectEntered.Task.WaitAsync(Ct);
            abortCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
            Assert.NotEmpty(server.CancelledTaskIds);

            // 2. Cancelled state -> Outcome.Cancelled, Output: null, non-empty Error.
            server.InspectState = "cancelled";
            await using var cancelledHandle = await backend.DispatchAsync(new AgentDispatchRequest(
                TargetId: "ma2a:local:worker",
                Prompt: "cancel",
                WaitForCompletion: true), Ct);
            var cancelledSnap = await cancelledHandle.GetStatusAsync(Ct);
            Assert.Equal(AgentExecutionOutcome.Cancelled, cancelledSnap.Outcome);
            Assert.Null(cancelledSnap.Output);
            Assert.False(string.IsNullOrWhiteSpace(cancelledSnap.Error));

            // 3. Failed state -> Outcome.Failed, Output: null, non-empty Error.
            server.InspectState = "failed";
            await using var failedHandle = await backend.DispatchAsync(new AgentDispatchRequest(
                TargetId: "ma2a:local:worker",
                Prompt: "fail",
                WaitForCompletion: true), Ct);
            var failedSnap = await failedHandle.GetStatusAsync(Ct);
            Assert.Equal(AgentExecutionOutcome.Failed, failedSnap.Outcome);
            Assert.Null(failedSnap.Output);
            Assert.False(string.IsNullOrWhiteSpace(failedSnap.Error));

            // 4. Completed state -> Outcome.Completed.
            server.InspectState = "completed";
            server.InspectOutput = "ma2a-ok";
            await using var okHandle = await backend.DispatchAsync(new AgentDispatchRequest(
                TargetId: "ma2a:local:worker",
                Prompt: "ok",
                WaitForCompletion: true), Ct);
            var okSnap = await okHandle.GetStatusAsync(Ct);
            Assert.Equal(AgentExecutionOutcome.Completed, okSnap.Outcome);
            Assert.Equal("ma2a-ok", okSnap.Output);
        }
        finally
        {
            if (Directory.Exists(stateDir))
                Directory.Delete(stateDir, recursive: true);
        }
    }

    private static Context CreateScriptedLlmContext(Func<GenerateOptions, CancellationToken, Task<string>> respond)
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

    private static Task WriteCompletedRpcAsync(HttpContext http, JsonNode id, string text, CancellationToken ct)
        => WriteTaskRpcAsync(http, id, "task-1", "ctx-1", "TASK_STATE_COMPLETED", text, ct);

    private static async Task WriteTaskRpcAsync(HttpContext http, JsonNode id, string taskId, string contextId, string state, string? text, CancellationToken ct, bool wrapInTask = true)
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
        public IDisposable Subscribe(AgentEventSubscription subscription, Func<AgentRuntimeEvent, ValueTask>? handler = null) => new Noop();
        public IReadOnlyList<AgentEventSubscription> ListSubscriptions(AgentId? publisher = null) => [];
        public Task PublishEventAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken = default) => Task.CompletedTask;

        private sealed class Noop : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class MemoryCatalog(params MachineSpec[] machines) : IMachineCatalog
    {
        private readonly FleetConfig _config = new([.. machines], new DeploySettings());
        public string FilePath => "memory://fleet";
        public FleetConfig Load() => _config;
        public void Save(FleetConfig config) { }
        public bool Remove(string name) => false;
        public void Validate(IReadOnlyList<MachineSpec> list) { }
    }

    private sealed class MemoryFleetClient(params IWorkspaceMachine[] machines) : IWorkspaceClient
    {
        public Task WhenDisposed => Task.CompletedTask;
        public event Action? Changed;
        public IReadOnlyList<IWorkspaceMachine> Machines => machines;
        public IWorkspaceMachine? Find(string name) => machines.FirstOrDefault(m => m.Machine.Name == name);
        public void Start() => Changed?.Invoke();
        public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public IReadOnlyList<FleetMachineStatus> Statuses() => [];
        public IReadOnlyList<FleetSession> Sessions() => [];
        public IReadOnlyList<FleetMachineGroup> Groups() => [];
        public IReadOnlyList<FleetPendingItem> Pending() => [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MemoryFleetMachine(MachineSpec spec, IWorkspaceHost host) : IWorkspaceMachine
    {
        public MachineSpec Machine { get; } = spec;
        public MachineConnectionState State => MachineConnectionState.Connected;
        public string? Detail => null;
        public HostInfo? Info => new(HostProtocol.Version, "1.0.0", "linux", "/tmp");
        public HostHelloResponse? Hello => host.Hello;
        public IReadOnlyList<RemoteSessionSummary> Sessions => [];
        public RemotePendingList Pending => new([], []);
        public RemoteNotifyPage? Notifications => null;
        public int UnreadNotifications => 0;
        public IWorkspaceMachineNetwork Network => throw new NotSupportedException();
        public event Action<IWorkspaceMachine>? StateChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? SessionsChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? PendingChanged { add { } remove { } }
        public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged { add { } remove { } }
        public void Start() { }
        public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
            => Task.FromResult(new WorkspaceHostLease(host, cancellationToken, Task.CompletedTask));
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => host.SubscribeAsync(sessionId, fromSeq, cancellationToken);
        public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
            Func<IWorkspaceHost, CancellationToken, Task>? prepare = null) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CorrelatedFleetHost(
        bool supportsCorrelation = true,
        bool supportsSessionOptions = false,
        bool supportsAgents = false) : IWorkspaceHost, IWorkspaceAgents
    {
        private readonly Dictionary<string, List<SessionEvent>> _events = new(StringComparer.Ordinal);
        private readonly List<RemoteSessionSummary> _summaries = [];

        public List<string> SentMessageIds { get; } = [];
        public List<long> SnapshotFromOffsets { get; } = [];
        public List<RemoteSessionCreateRequest> CreateRequests { get; } = [];
        public TurnEndReason NextEndReason { get; set; } = new TurnEndReason.Completed();

        public HostHelloResponse Hello { get; } = new(true, HostProtocol.Version, "1.0.0", null, []);
        public bool Supports(string capability) => capability switch
        {
            HostProtocol.MessageCorrelationCapability => supportsCorrelation,
            HostProtocol.SessionOptionsCapability => supportsSessionOptions,
            AgentProtocol.Capability => supportsAgents,
            _ => false,
        };
        public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new HostInfo(HostProtocol.Version, "1.0.0", "linux", "/tmp"));
        public IWorkspaceAgents Agent => this;
        public T? GetCapability<T>() where T : class => null;
        public IWorkspaceFiles Files => throw new NotSupportedException();
        public IWorkspaceGit Git => throw new NotSupportedException();
        public IWorkspaceNotifications Notifications => throw new NotSupportedException();
        public IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
        public IWorkspacePlugins Plugins => throw new NotSupportedException();
        public IWorkspaceNetwork Network => throw new NotSupportedException();
        public IWorkspaceTerminals Pty => throw new NotSupportedException();

        public string SeedExistingSession(string id, string status = HostSessionStatuses.Idle)
        {
            _summaries.Add(new RemoteSessionSummary(id, "/tmp", status, 0, id, null, 0));
            _events[id] = [];
            return id;
        }

        public void SetStatus(string sessionId, string status)
        {
            var idx = _summaries.FindIndex(s => s.SessionId == sessionId);
            if (idx >= 0)
                _summaries[idx] = _summaries[idx] with { Status = status };
        }

        public void AppendUnrelatedTurnStart(string sessionId, int turn)
        {
            var list = _events[sessionId];
            var start = new TurnStartPayload(turn);
            list.Add(new SessionEvent { Type = start.Type, Seq = list.Count, Time = 0, Data = start });
            var user = new UserMessagePayload(new UserMessage
            {
                Id = MessageId.Create($"unrelated-{turn}"),
                Content = [new TextBlock("unrelated")],
            });
            list.Add(new SessionEvent { Type = user.Type, Seq = list.Count, Time = 0, Data = user });
        }

        public void AppendUnrelatedTurnCompletion(string sessionId, int turn, string text)
        {
            var list = _events[sessionId];
            var assistant = new AssistantMessagePayload(turn, 1, MessageFactory.CreateAssistantMessage([new TextBlock(text)], "p", "m"));
            list.Add(new SessionEvent { Type = assistant.Type, Seq = list.Count, Time = 0, Data = assistant });
            var end = new TurnEndPayload(turn, new TurnEndReason.Completed());
            list.Add(new SessionEvent { Type = end.Type, Seq = list.Count, Time = 0, Data = end });
        }

        public void AppendCorrelatedTurn(string sessionId, int turn, string messageId, string text, TurnEndReason reason)
        {
            var list = _events[sessionId];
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

        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([.. _summaries]);

        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default)
            => CreateSessionAsync(new RemoteSessionCreateRequest(cwd), cancellationToken);

        public Task<RemoteSessionSummary> CreateSessionAsync(RemoteSessionCreateRequest request, CancellationToken cancellationToken = default)
        {
            CreateRequests.Add(request);
            var id = $"corr-{Guid.NewGuid():N}";
            var summary = new RemoteSessionSummary(id, request.Cwd, HostSessionStatuses.Idle, 0, id, null, 0);
            _summaries.Add(summary);
            _events[id] = [];
            return Task.FromResult(summary);
        }

        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(_summaries.First(s => s.SessionId == sessionId));

        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            var list = _events[sessionId];
            return Task.FromResult(new RemoteSessionSnapshot(
                new SessionHeader { Version = 0, Id = SessionId.Create(sessionId), CreatedAt = 0, IsSeeded = false },
                [.. list],
                list.Count));
        }

        public Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default)
        {
            SnapshotFromOffsets.Add(fromEvent);
            var list = _events[sessionId];
            var page = list.Where(ev => ev.Seq >= fromEvent).Take(1).ToList();
            return Task.FromResult(new RemoteSessionSnapshot(
                new SessionHeader { Version = 0, Id = SessionId.Create(sessionId), CreatedAt = 0, IsSeeded = false },
                page,
                list.Count));
        }

        public async IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(
            string sessionId,
            long fromSeq,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            foreach (var ev in _events[sessionId].Where(e => e.Seq >= fromSeq))
                yield return new RemoteSessionEvent(sessionId, ev);
        }

        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default)
            => SendMessageAsync(sessionId, text, images, null, cancellationToken);

        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, string? messageId, CancellationToken cancellationToken = default)
        {
            if (messageId is not null)
                SentMessageIds.Add(messageId);
            if (text is "cancel-me" or "fail-me")
            {
                var turn = _events[sessionId].Count + 1;
                AppendCorrelatedTurn(sessionId, turn, messageId ?? Guid.NewGuid().ToString("N"), "ignored", NextEndReason);
            }
            return Task.CompletedTask;
        }

        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => Task.FromResult(false);
        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => Task.FromResult(false);
        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(new RemotePendingList([], []));
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => ListSessionsAsync(cancellationToken);
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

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

    private sealed class SimpleRouter(params IAgentExecutionBackend[] backends) : IAgentExecutionRouter
    {
        public IDisposable RegisterBackend(IAgentExecutionBackend _) => throw new NotSupportedException();
        public async Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
        {
            var list = new List<RemoteExecutionTarget>();
            foreach (var b in backends)
                list.AddRange(await b.ListTargetsAsync(cancellationToken));
            return list;
        }
        public Task<IAgentExecutionHandle> DispatchAsync(AgentDispatchRequest request, CancellationToken cancellationToken = default)
        {
            var match = backends.FirstOrDefault(b => b.CanHandle(request))
                ?? throw new InvalidOperationException($"No backend matched {request.TargetId}");
            return match.DispatchAsync(request, cancellationToken);
        }
        public Task<IAgentExecutionHandle?> AttachAsync(AgentId agentId, AgentBackendKind? preferredBackend = null, string? targetId = null, CancellationToken cancellationToken = default)
            => backends[0].AttachAsync(agentId, targetId, cancellationToken);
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

        public Task<IReadOnlyList<RemoteExecutionTarget>> ListTargetsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteExecutionTarget>>([new RemoteExecutionTarget(targetId, Kind, targetId)]);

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

        public Task<IAgentExecutionHandle?> AttachAsync(AgentId agentId, string? tid = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IAgentExecutionHandle?>(null);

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

    private sealed class FakeMa2aControlServer : IAsyncDisposable
    {
        private readonly Socket _listener;
        private readonly CancellationTokenSource _stop = new();
        private Task? _loop;
        private int _disposed;

        public FakeMa2aControlServer(string socketPath)
        {
            if (File.Exists(socketPath))
                File.Delete(socketPath);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            _listener.Listen(16);
        }

        public string InspectState { get; set; } = "completed";
        public string? InspectOutput { get; set; }
        public TaskCompletionSource InspectEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> CancelledTaskIds { get; } = [];

        public void Start() => _loop = AcceptAsync();

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }
                _ = HandleConnectionAsync(client);
            }
        }

        private async Task HandleConnectionAsync(Socket client)
        {
            using (client)
            await using (var stream = new NetworkStream(client, ownsSocket: false))
            {
                var header = new byte[12];
                if (!await ReadExactAsync(stream, header, _stop.Token).ConfigureAwait(false))
                    return;
                var len = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
                var correlation = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(4));
                var body = new byte[len];
                if (!await ReadExactAsync(stream, body, _stop.Token).ConfigureAwait(false))
                    return;

                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var op = root.GetProperty("operation").GetString()!;
                var reqId = root.TryGetProperty("request_id", out var rid) && rid.ValueKind == JsonValueKind.String
                    ? rid.GetString()
                    : null;

                JsonNode payload;
                string resultType;
                switch (op)
                {
                    case "handshake":
                        resultType = "handshake";
                        payload = new JsonObject();
                        break;
                    case "endpoint_info":
                        resultType = "endpoint_info";
                        payload = new JsonObject { ["endpoint_id"] = "local" };
                        break;
                    case "agent_task_submit":
                        resultType = "agent_task_submit";
                        payload = new JsonObject { ["task_id"] = $"m2-task-{Guid.NewGuid():N}" };
                        break;
                    case "agent_task_inspect":
                        resultType = "agent_task_inspect";
                        InspectEntered.TrySetResult();
                        payload = new JsonObject
                        {
                            ["task"] = new JsonObject
                            {
                                ["state"] = InspectState,
                                ["output"] = InspectOutput,
                            },
                        };
                        break;
                    case "agent_task_cancel":
                        resultType = "agent_task_cancel";
                        if (root.TryGetProperty("task_id", out var tid) && tid.ValueKind == JsonValueKind.String)
                        {
                            lock (CancelledTaskIds)
                                CancelledTaskIds.Add(tid.GetString()!);
                        }
                        payload = new JsonObject { ["state"] = "cancelled" };
                        break;
                    default:
                        resultType = op;
                        payload = new JsonObject();
                        break;
                }

                var envelope = new JsonObject
                {
                    ["version"] = Ma2aClient.ApiVersion,
                    ["request_id"] = reqId,
                    ["revision"] = 1,
                    ["result"] = new JsonObject
                    {
                        ["type"] = resultType,
                        ["payload"] = payload,
                    },
                };
                var respBytes = Encoding.UTF8.GetBytes(envelope.ToJsonString());
                var respHeader = new byte[12];
                BinaryPrimitives.WriteUInt32BigEndian(respHeader, (uint)respBytes.Length);
                BinaryPrimitives.WriteUInt64BigEndian(respHeader.AsSpan(4), correlation);
                await stream.WriteAsync(respHeader, _stop.Token).ConfigureAwait(false);
                await stream.WriteAsync(respBytes, _stop.Token).ConfigureAwait(false);
                await stream.FlushAsync(_stop.Token).ConfigureAwait(false);
            }
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
                if (read == 0)
                    return false;
                offset += read;
            }
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            await _stop.CancelAsync().ConfigureAwait(false);
            _listener.Dispose();
            if (_loop is not null)
                await Task.WhenAny(_loop, Task.Delay(1000)).ConfigureAwait(false);
            _stop.Dispose();
        }
    }
}
