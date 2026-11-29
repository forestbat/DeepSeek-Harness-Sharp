using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Board;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Schedule;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class ReviewRound2CoreAgentTests : IDisposable
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(10);
    private const int ConcurrentWorkerCount = 16;
    private const int AppendsPerWorker = 4;

    private readonly string _root = TempTree.CreateDirectory("review-r2-core-agent");

    public void Dispose() => TempTree.Delete(_root);

    private sealed class MockDeepSeekServer : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly Func<string, (int StatusCode, IReadOnlyList<string> Lines)> _script;

        private MockDeepSeekServer(Func<string, (int StatusCode, IReadOnlyList<string> Lines)> script)
        {
            _script = script;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            _application = builder.Build();
            _application.Run(Serve);
        }

        public static async Task<MockDeepSeekServer> StartAsync(
            Func<string, (int StatusCode, IReadOnlyList<string> Lines)> script,
            CancellationToken cancellationToken)
        {
            var server = new MockDeepSeekServer(script);
            try
            {
                await server._application.StartAsync(cancellationToken);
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

        private async Task Serve(HttpContext context)
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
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

    private sealed class RuntimeHarness : IDisposable
    {
        private readonly List<IDisposable> _disposables = [];

        public Context Ctx { get; } = new();
        public DshPaths Paths { get; }
        public SessionStore Sessions { get; }
        public ToolRuntime Tools { get; }
        public AgentRegistry Agents { get; }
        public ISessionPersistence SessionPersistence { get; }
        public JsonAgentProfileStore ProfileStore { get; }
        public JsonOfflineMailboxStore MailboxStore { get; }
        public PersistentAgentManager Manager { get; }
        public AgentMessageBus Bus { get; }
        public LocalAgentExecutionBackend LocalBackend { get; }
        public string WorkspaceDir { get; }

        public RuntimeHarness(string root, bool useDatabase = false, string? llmBaseUrl = null)
        {
            var home = HarnessHome.Resolve(Path.Combine(root, "home"));
            WorkspaceDir = Path.Combine(root, "workspace");
            Directory.CreateDirectory(home.Root);
            Directory.CreateDirectory(WorkspaceDir);
            Paths = DshPaths.Default(home.Root);
            Ctx.SetOwn(DshPaths.PropName, Paths);
            Ctx.SetOwn("harnessOptions", new HarnessOptions(home));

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
            _disposables.Add(Dsh.Persistence.Plugin.WirePersistence(Ctx, SessionPersistence));

            var agentsRoot = Paths.Path("agents");
            ProfileStore = new JsonAgentProfileStore(Ctx, agentsRoot);
            MailboxStore = new JsonOfflineMailboxStore(Ctx, agentsRoot);

            _ = new AgentLoop(Ctx, persistenceFor: _ => SessionPersistence);
            Manager = new PersistentAgentManager(Ctx);
            _disposables.Add(Manager);
            Bus = new AgentMessageBus(Ctx);
            var router = new AgentExecutionRouter(Ctx);
            LocalBackend = new LocalAgentExecutionBackend(Ctx);
            _disposables.Add(router.RegisterBackend(LocalBackend));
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

        public void Dispose()
        {
            for (var index = _disposables.Count - 1; index >= 0; index--)
                _disposables[index].Dispose();
        }
    }

    private sealed class ScriptedWakeManager(
        Func<AgentId, SessionId, CancellationToken, Task<IAgent>> wakeSession,
        AgentProfile profile) : IPersistentAgentManager
    {
        public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
            => Task.FromResult(profile);

        public AgentProfile? Get(AgentId id) => id == profile.AgentId ? profile : null;

        public IReadOnlyList<AgentProfile> List() => [profile];

        public Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default)
            => wakeSession(id, profile.ActiveSessionId ?? SessionId.Create("missing"), cancellationToken);

        public Task<IAgent> WakeSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
            => wakeSession(id, sessionId, cancellationToken);

        public Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(profile);

        public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default) => Task.FromResult(false);
    }

    private static string[] TextSse(string text) =>
    [
        """data: {"choices":[{"delta":{"role":"assistant","content":null,"reasoning_content":""}}]}""",
        "",
        $$$"""data: {"choices":[{"delta":{"content":{{{JsonSerializer.Serialize(text)}}}}}]}""",
        "",
        """data: {"choices":[{"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":2,"total_tokens":12}}""",
        "",
        "data: [DONE]",
        "",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R2_F3_ConcurrentSessionAppends_DeliverInStrictCommitOrderAndPersistCleanly(bool useDatabase)
    {
        var dir = Path.Combine(_root, useDatabase ? "f3-db" : "f3-jsonl");
        using var harness = new RuntimeHarness(dir, useDatabase: useDatabase);
        var ct = TestContext.Current.CancellationToken;
        var sessionId = SessionId.Create($"s-f3-{Guid.NewGuid():N}");
        var session = harness.Sessions.Create(sessionId, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sessionId,
            CreatedAt = BaseTime.ToUnixTimeMilliseconds(),
            Cwd = harness.WorkspaceDir,
            IsSeeded = false,
        });

        var observedSeqs = new List<long>();
        var overlapCount = 0;
        var inCallback = 0;
        session.Appended += (_, evt) =>
        {
            if (Interlocked.Exchange(ref inCallback, 1) != 0)
                Interlocked.Increment(ref overlapCount);
            observedSeqs.Add(evt.Seq);
            Volatile.Write(ref inCallback, 0);
        };

        using var barrier = new Barrier(ConcurrentWorkerCount);
        var tasks = Enumerable.Range(0, ConcurrentWorkerCount).Select(worker => Task.Run(() =>
        {
            barrier.SignalAndWait(ct);
            for (var index = 0; index < AppendsPerWorker; index++)
            {
                session.Append(
                    new UserMessagePayload(MessageFactory.CreateUserText($"worker-{worker}-msg-{index}")),
                    new SurfaceOp.Append());
            }
        }, ct)).ToArray();

        await Task.WhenAll(tasks);
        await harness.Sessions.Flush(session);
        harness.Sessions.Release(sessionId);

        const int totalExpected = ConcurrentWorkerCount * AppendsPerWorker;
        Assert.Equal(0, overlapCount);
        Assert.Equal(Enumerable.Range(0, totalExpected).Select(seq => (long)seq).ToArray(), observedSeqs);

        using var reader = harness.SessionPersistence.Open(sessionId, SessionAccess.Read);
        var persisted = reader.Read();
        Assert.Equal(totalExpected, persisted.Count);
        for (var seq = 0; seq < totalExpected; seq++)
            Assert.Equal(seq, persisted[seq].Seq);
    }

    [Fact]
    public void R2_F3_TursoDatabaseSessionPersistence_RoundTripsV050Contracts()
    {
        var dbPath = Path.Combine(_root, "turso-v050.db");
        var sessionId = SessionId.Create($"s-turso-{Guid.NewGuid():N}");
        var agentId = AgentId.Create("agent-turso-v050");
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sessionId,
            CreatedAt = BaseTime.ToUnixTimeMilliseconds(),
            Cwd = _root,
            IsSeeded = false,
            AgentId = agentId,
            DelegationDepth = 2,
        };

        var sender = new MessagePrincipal(PrincipalKind.Agent, "coordinator", "Coordinator");
        var envelope = new AgentEnvelope(
            "env-turso-1",
            agentId,
            sessionId,
            sender,
            MessageTrustLevel.TrustedPeerAgent,
            AgentMessageIntent.Task,
            "run turso verification",
            CorrelationId: "corr-turso-1",
            IdempotencyKey: "idem-turso-1",
            CreatedAt: BaseTime.ToUnixTimeMilliseconds());
        var userMsg = MessageFactory.CreateUserText("inbox message");
        var attribution = new MessageAttribution(sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, envelope.EnvelopeId, envelope.CorrelationId);

        var session = Session.Create(sessionId, header: header);
        var envEvt = session.Append(new AgentEnvelopePayload(envelope, AgentDeliveryStatus.DeliveredLive));
        var spliceEvt = session.Append(new InboxSplicePayload(
            InboxTargets.NextTurn,
            0,
            0,
            [userMsg],
            Outcome: "inserted",
            Attributions: new Dictionary<string, MessageAttribution> { [userMsg.Id.Value] = attribution }));

        using (var db = new DatabaseSessionPersistence(dbPath, warn: _ => { }))
        {
            using var handle = db.Create(header);
            Assert.IsAssignableFrom<BufferedSessionHandle>(handle);
            var buffered = (BufferedSessionHandle)handle;
            Assert.Equal(0, buffered.ExpectedNextSeq);
            Assert.False(buffered.HasAccepted(envEvt));
            handle.Append([envEvt, spliceEvt]);
            Assert.Equal(2, buffered.ExpectedNextSeq);
            Assert.True(buffered.HasAccepted(envEvt));
            Assert.True(buffered.HasAccepted(spliceEvt));
            handle.Flush();
            handle.Close();
        }

        using (var reopened = new DatabaseSessionPersistence(dbPath, warn: _ => { }))
        {
            var stat = reopened.Stat(sessionId);
            Assert.NotNull(stat);
            Assert.Equal(agentId, stat.Header.AgentId);
            Assert.Equal(2, stat.Header.DelegationDepth);

            using var reader = reopened.Open(sessionId, SessionAccess.Read);
            var events = reader.Read();
            Assert.Equal(2, events.Count);

            var readEnvelope = Assert.IsType<AgentEnvelopePayload>(events[0].Data);
            Assert.Equal(envelope.EnvelopeId, readEnvelope.Envelope.EnvelopeId);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, readEnvelope.Status);

            var readSplice = Assert.IsType<InboxSplicePayload>(events[1].Data);
            Assert.Equal("inserted", readSplice.Outcome);
            Assert.NotNull(readSplice.Attributions);
            Assert.True(readSplice.Attributions.TryGetValue(userMsg.Id.Value, out var roundTrippedAttr));
            Assert.Equal(MessageTrustLevel.TrustedPeerAgent, roundTrippedAttr.TrustLevel);
            Assert.Equal("corr-turso-1", roundTrippedAttr.CorrelationId);
        }

        var jsonlRoot = Path.Combine(_root, "jsonl-v050");
        using (var jsonl = new JsonlSessionPersistence(jsonlRoot))
        {
            using var handle = jsonl.Create(header);
            handle.Flush();
            handle.Close();
        }
        using (var jsonlReopened = new JsonlSessionPersistence(jsonlRoot))
        {
            var jsonlStat = jsonlReopened.Stat(sessionId);
            Assert.NotNull(jsonlStat);
            Assert.Equal(agentId, jsonlStat.Header.AgentId);
            Assert.Equal(2, jsonlStat.Header.DelegationDepth);
        }
    }

    [Fact]
    public void R2_F3_BufferedSessionHandle_HasAccepted_UsesReferenceEqualityAfterRebase()
    {
        var dbPath = Path.Combine(_root, "rebase-ref.db");
        var sessionId = SessionId.Create($"s-rebase-{Guid.NewGuid():N}");
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sessionId,
            CreatedAt = BaseTime.ToUnixTimeMilliseconds(),
            Cwd = _root,
            IsSeeded = false,
        };
        var first = new SessionEvent
        {
            Type = SessionEventTypes.TurnStart,
            Seq = 0,
            Time = BaseTime.ToUnixTimeMilliseconds(),
            Data = new TurnStartPayload(1),
        };
        var second = new SessionEvent
        {
            Type = SessionEventTypes.AssistantChunk,
            Seq = 1,
            Time = BaseTime.ToUnixTimeMilliseconds(),
            Data = new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "a")),
        };
        var replacementAtSameSeq = new SessionEvent
        {
            Type = SessionEventTypes.AssistantChunk,
            Seq = 1,
            Time = BaseTime.ToUnixTimeMilliseconds(),
            Data = new AssistantChunkPayload(1, 1, new StreamChunk.TextDelta(0, "b")),
        };

        using var db = new DatabaseSessionPersistence(dbPath, warn: _ => { });
        using var handle = (BufferedSessionHandle)db.Create(header);
        handle.Append([first]);
        handle.Flush(); // _durableCursor is now 1
        handle.Append([second]); // buffered at seq 1 >= _durableCursor

        Assert.True(handle.HasAccepted(first));
        Assert.True(handle.HasAccepted(second));
        Assert.False(handle.HasAccepted(replacementAtSameSeq));
    }

    [Fact]
    public async Task R2_F4_FlushOfflineAsync_FlushesBeforeRetiringAndDeduplicatesExistingSessionEnvelope()
    {
        using var harness = new RuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;
        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("f4-agent", Cwd: harness.WorkspaceDir), ct);
        var envelope = new AgentEnvelope(
            "env-f4-1",
            profile.AgentId,
            null,
            new MessagePrincipal(PrincipalKind.Agent, "coord"),
            MessageTrustLevel.TrustedPeerAgent,
            AgentMessageIntent.Task,
            "deliver safely",
            IdempotencyKey: "idem-f4-1",
            WakeIfSuspended: false);

        var queued = await harness.Bus.SendAsync(envelope, ct);
        Assert.Equal(AgentDeliveryStatus.QueuedOffline, queued.Status);

        var agent = await harness.Manager.WakeAsync(profile.AgentId, ct);
        // Simulate a failed flush by enqueueing a second envelope and failing SessionFlushNotification once.
        var envelope2 = envelope with { EnvelopeId = "env-f4-2", IdempotencyKey = "idem-f4-2", Body = "needs flush" };
        Assert.True(harness.MailboxStore.Enqueue(envelope2));

        var failFlush = true;
        var unsubscribe = harness.Ctx.On<SessionFlushNotification>(_ =>
        {
            if (failFlush)
            {
                failFlush = false;
                throw new IOException("simulated transient flush failure");
            }
        });
        try
        {
            var flushError = await Assert.ThrowsAsync<AggregateException>(() => harness.Bus.FlushOfflineAsync(profile.AgentId, ct));
            Assert.Contains(flushError.InnerExceptions, error => error is IOException);
            Assert.Single(harness.Bus.PeekOffline(profile.AgentId), e => e.EnvelopeId == "env-f4-2");

            // Now simulate recovery where env-f4-2 already landed in the session log before mailbox cleanup.
            var countBeforeRetry = agent.Session.SnapshotEvents().Count(e => e.Data is AgentEnvelopePayload { Envelope.EnvelopeId: "env-f4-2" });
            Assert.Equal(1, countBeforeRetry);

            var secondPassDelivered = await harness.Bus.FlushOfflineAsync(profile.AgentId, ct);
            Assert.Equal(0, secondPassDelivered);
            Assert.Empty(harness.Bus.PeekOffline(profile.AgentId));
            var countAfterRetry = agent.Session.SnapshotEvents().Count(e => e.Data is AgentEnvelopePayload { Envelope.EnvelopeId: "env-f4-2" });
            Assert.Equal(1, countAfterRetry);
        }
        finally
        {
            unsubscribe();
        }
    }

    [Fact]
    public async Task R2_F5_SendAsyncAndWakeSession_RejectMismatchedSessionAndScopeOfflineFlush()
    {
        using var harness = new RuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;
        var profileA = await harness.Manager.CreateAsync(new AgentProfileRegistration("agent-a", Cwd: harness.WorkspaceDir), ct);
        var profileB = await harness.Manager.CreateAsync(new AgentProfileRegistration("agent-b", Cwd: harness.WorkspaceDir), ct);

        var liveA = await harness.Manager.WakeAsync(profileA.AgentId, ct);
        var liveB = await harness.Manager.WakeAsync(profileB.AgentId, ct);
        var sender = new MessagePrincipal(PrincipalKind.Agent, "coord");

        // Live mismatch rejected
        var liveMismatch = await harness.Bus.SendAsync(
            new AgentEnvelope("env-f5-live", profileA.AgentId, liveB.Id, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "wrong session"),
            ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, liveMismatch.Status);

        // Persisted mismatch rejected while suspended
        liveA.Session.Append(new TurnStartPayload(1));
        liveB.Session.Append(new TurnStartPayload(1));
        await harness.Sessions.Flush(liveA.Session);
        await harness.Sessions.Flush(liveB.Session);
        await harness.Manager.SuspendAsync(profileA.AgentId, ct);
        await harness.Manager.SuspendAsync(profileB.AgentId, ct);

        var persistedMismatch = await harness.Bus.SendAsync(
            new AgentEnvelope("env-f5-persisted", profileA.AgentId, liveB.Id, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "wrong persisted session"),
            ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, persistedMismatch.Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Manager.WakeSessionAsync(profileA.AgentId, liveB.Id, ct));

        // Offline mail targeted at an inactive session stays in mailbox while live-targeted mail flushes
        var secondarySessionHandle = await harness.Agents.Create(new CreateAgentOptions(Cwd: harness.WorkspaceDir, AgentId: profileA.AgentId), ct);
        var secondarySessionId = secondarySessionHandle.Agent.Id;
        await harness.Sessions.Flush(secondarySessionHandle.Agent.Session);
        secondarySessionHandle.Dispose.Dispose();

        await harness.Manager.WakeSessionAsync(profileA.AgentId, liveA.Id, ct);
        Assert.True(harness.MailboxStore.Enqueue(new AgentEnvelope(
            "env-f5-other-session", profileA.AgentId, secondarySessionId, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, "for secondary")));
        Assert.True(harness.MailboxStore.Enqueue(new AgentEnvelope(
            "env-f5-live-session", profileA.AgentId, liveA.Id, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, "for primary")));

        var flushed = await harness.Bus.FlushOfflineAsync(profileA.AgentId, ct);
        Assert.Equal(1, flushed);
        var remaining = Assert.Single(harness.Bus.PeekOffline(profileA.AgentId));
        Assert.Equal("env-f5-other-session", remaining.EnvelopeId);
    }

    [Fact]
    public async Task R2_F8_SendAsync_PopulatesDeliveredMessageId_OnLiveAndWokenDelivery()
    {
        using var harness = new RuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;
        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("f8-agent", Cwd: harness.WorkspaceDir), ct);
        var live = await harness.Manager.WakeAsync(profile.AgentId, ct);
        var sender = new MessagePrincipal(PrincipalKind.Agent, "coord");

        var liveResult = await harness.Bus.SendAsync(
            new AgentEnvelope("env-f8-live", profile.AgentId, live.Id, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "live msg"),
            ct);
        Assert.Equal(AgentDeliveryStatus.DeliveredLive, liveResult.Status);
        Assert.NotNull(liveResult.DeliveredMessageId);

        await harness.Sessions.Flush(live.Session);
        await harness.Manager.SuspendAsync(profile.AgentId, ct);

        var wokenResult = await harness.Bus.SendAsync(
            new AgentEnvelope("env-f8-wake", profile.AgentId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "wake msg", WakeIfSuspended: true),
            ct);
        Assert.Equal(AgentDeliveryStatus.WokeAndDelivered, wokenResult.Status);
        Assert.NotNull(wokenResult.DeliveredMessageId);
        Assert.NotEqual(liveResult.DeliveredMessageId, wokenResult.DeliveredMessageId);
    }

    [Fact]
    public async Task R2_F11_F12_LocalDelegationDepth_And_ReciprocalSuspend_WorkWithoutDeadlock()
    {
        using var harness = new RuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;

        var spawned = await harness.LocalBackend.DispatchAsync(
            new AgentDispatchRequest(
                Name: "depth-worker",
                Cwd: harness.WorkspaceDir,
                WaitForCompletion: false,
                DelegationDepth: 2,
                AgentOptions: new AgentOptions("test-provider", "test-model")),
            ct);
        var spawnedAgent = harness.Agents.Get(spawned.SessionId!.Value)!;
        Assert.Equal(2, spawnedAgent.Session.Header.DelegationDepth);
        Assert.Equal("test-model", spawnedAgent.Options.Model);

        // Reciprocal suspend: suspending agent A triggers AgentSuspended event which suspends agent B and touches A.
        var profileA = await harness.Manager.CreateAsync(new AgentProfileRegistration("rec-a", Cwd: harness.WorkspaceDir), ct);
        var profileB = await harness.Manager.CreateAsync(new AgentProfileRegistration("rec-b", Cwd: harness.WorkspaceDir), ct);
        await harness.Manager.WakeAsync(profileA.AgentId, ct);
        await harness.Manager.WakeAsync(profileB.AgentId, ct);

        var suspendedAOnce = 0;
        var suspendedBOnce = 0;
        using var subA = harness.Bus.Subscribe(
            new AgentEventSubscription("sub-rec-a", profileA.AgentId, null, [AgentRuntimeEventKind.AgentSuspended], WakeSubscriber: false),
            async ValueTask (AgentRuntimeEvent _) =>
            {
                if (Interlocked.Exchange(ref suspendedAOnce, 1) == 0)
                    await harness.Manager.SuspendAsync(profileB.AgentId, ct);
            });
        using var subB = harness.Bus.Subscribe(
            new AgentEventSubscription("sub-rec-b", profileB.AgentId, null, [AgentRuntimeEventKind.AgentSuspended], WakeSubscriber: false),
            async ValueTask (AgentRuntimeEvent _) =>
            {
                if (Interlocked.Exchange(ref suspendedBOnce, 1) == 0)
                    await harness.Manager.SuspendAsync(profileA.AgentId, ct);
            });

        await harness.Manager.SuspendAsync(profileA.AgentId, ct).WaitAsync(AsyncTimeout, ct);
        Assert.Equal(AgentLifecycleState.Suspended, harness.Manager.Get(profileA.AgentId)!.State);
        Assert.Equal(AgentLifecycleState.Suspended, harness.Manager.Get(profileB.AgentId)!.State);
    }

    [Fact]
    public async Task R2_F21_WildcardNonWakeObserver_ReceivesEventsFromAllPublishers()
    {
        using var harness = new RuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;
        var observed = new ConcurrentBag<AgentId>();
        var ignoredWakeCount = 0;

        using var wildcardSub = harness.Bus.Subscribe(
            new AgentEventSubscription("sub-wildcard", default, null, [AgentRuntimeEventKind.Custom], WakeSubscriber: false),
            evt =>
            {
                observed.Add(evt.AgentId);
                return ValueTask.CompletedTask;
            });

        // Wildcard with WakeSubscriber=true must NOT match wildcard observer rule.
        using var wakeWildcardSub = harness.Bus.Subscribe(
            new AgentEventSubscription("sub-wildcard-wake", default, AgentId.Create("observer"), [AgentRuntimeEventKind.Custom], WakeSubscriber: true),
            _ =>
            {
                Interlocked.Increment(ref ignoredWakeCount);
                return ValueTask.CompletedTask;
            });

        var p1 = AgentId.Create("pub-1");
        var p2 = AgentId.Create("pub-2");
        await harness.Bus.PublishEventAsync(new AgentRuntimeEvent("e1", p1, null, AgentRuntimeEventKind.Custom, "one", BaseTime.ToUnixTimeMilliseconds()), ct);
        await harness.Bus.PublishEventAsync(new AgentRuntimeEvent("e2", p2, null, AgentRuntimeEventKind.Custom, "two", BaseTime.ToUnixTimeMilliseconds()), ct);

        Assert.Contains(p1, observed);
        Assert.Contains(p2, observed);
        Assert.Equal(2, observed.Count);
        Assert.Equal(0, ignoredWakeCount);
    }

    [Fact]
    public async Task R2_F23_ConcurrentDuplicateEnvelopes_ReserveAtomicallyAndDeliverOnce()
    {
        using var harness = new RuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;
        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("f23-agent", Cwd: harness.WorkspaceDir), ct);
        var live = await harness.Manager.WakeAsync(profile.AgentId, ct);
        var sender = new MessagePrincipal(PrincipalKind.Agent, "coord");

        using var barrier = new Barrier(ConcurrentWorkerCount);
        var tasks = Enumerable.Range(0, ConcurrentWorkerCount).Select(index => Task.Run(async () =>
        {
            barrier.SignalAndWait(ct);
            var env = new AgentEnvelope(
                $"env-f23-{index}",
                profile.AgentId,
                live.Id,
                sender,
                MessageTrustLevel.TrustedPeerAgent,
                AgentMessageIntent.Task,
                "concurrent dup",
                IdempotencyKey: "shared-idem-f23");
            return await harness.Bus.SendAsync(env, ct);
        }, ct)).ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(r => r.Status == AgentDeliveryStatus.DeliveredLive));
        Assert.Equal(ConcurrentWorkerCount - 1, results.Count(r => r.Status == AgentDeliveryStatus.Deduplicated));

        var appended = live.Session.SnapshotEvents().Count(e => e.Data is AgentEnvelopePayload);
        Assert.Equal(1, appended);
    }

    [Fact]
    public async Task R2_F24_ScheduleWakeIndex_ReloadsAndMergesAcrossIndependentInstances()
    {
        var missingDir = Path.Combine(_root, "nonexistent-dir", "wake-index.json");
        var readOnlyIndex = new ScheduleWakeIndex(missingDir);
        Assert.Empty(readOnlyIndex.List());
        Assert.False(Directory.Exists(Path.GetDirectoryName(missingDir)));

        var indexPath = Path.Combine(_root, "shared-schedules", "wake-index.json");
        var indexA = new ScheduleWakeIndex(indexPath);
        var indexB = new ScheduleWakeIndex(indexPath);

        var entryA = new ScheduleWakeEntry(AgentId.Create("a1"), SessionId.Create("s1"), 1000);
        var entryB = new ScheduleWakeEntry(AgentId.Create("a2"), SessionId.Create("s2"), 2000);

        using var barrier = new Barrier(2);
        await Task.WhenAll(
            Task.Run(() => { barrier.SignalAndWait(TestContext.Current.CancellationToken); indexA.Upsert(entryA); }, TestContext.Current.CancellationToken),
            Task.Run(() => { barrier.SignalAndWait(TestContext.Current.CancellationToken); indexB.Upsert(entryB); }, TestContext.Current.CancellationToken));

        var merged = indexA.List();
        Assert.Equal(2, merged.Count);
        Assert.Contains(merged, e => e.SessionId == entryA.SessionId);
        Assert.Contains(merged, e => e.SessionId == entryB.SessionId);

        Assert.True(indexB.Remove(entryA.AgentId, entryA.SessionId));
        var afterRemove = indexA.List();
        var remaining = Assert.Single(afterRemove);
        Assert.Equal(entryB.SessionId, remaining.SessionId);
    }

    [Fact]
    public async Task R2_F25_ScheduleLedgerAndService_ReplayWindowedAndHandlePrefixReverts()
    {
        var sessionId = SessionId.Create($"s-f25-{Guid.NewGuid():N}");
        var revertedSchedule = new ScheduleRecord("sch-reverted", "rev", "reverted prompt", new ScheduleRule(ScheduleKind.At, BaseTime.AddMinutes(5)));
        var activeRecurring = new ScheduleRecord("sch-keep", "keep", "recurring prompt", new ScheduleRule(ScheduleKind.Every, BaseTime.AddMinutes(10), EverySeconds: 60));

        // Prefix: [0..3) where sch-reverted is created at seq 0, reverted at seq 1, and sch-keep created at seq 2.
        // Resident: [3..5) contains unrelated event at seq 3 and an orphan recurring Dispatch (no snapshot) at seq 4.
        SessionEvent[] allEvents =
        [
            new() { Type = ScheduleChangePayload.EventType, Seq = 0, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new ScheduleChangePayload(new ScheduleChange(ScheduleOperation.Create, revertedSchedule)) },
            new() { Type = SessionEventTypes.SessionRevert, Seq = 1, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new SessionRevertPayload(0, "undo") },
            new() { Type = ScheduleChangePayload.EventType, Seq = 2, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new ScheduleChangePayload(new ScheduleChange(ScheduleOperation.Create, activeRecurring)) },
            new() { Type = SessionEventTypes.TurnStart, Seq = 3, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new TurnStartPayload(1) },
            new()
            {
                Type = ScheduleChangePayload.EventType,
                Seq = 4,
                Time = BaseTime.ToUnixTimeMilliseconds(),
                Data = new ScheduleChangePayload(new ScheduleChange(ScheduleOperation.Dispatch, Id: activeRecurring.Id, OccurrenceAt: BaseTime.AddMinutes(10), NextAt: BaseTime.AddMinutes(11))),
            },
        ];

        var window = new SessionWindow(
            ResidentFrom: 3,
            TotalEvents: allEvents.Length,
            Resident: [allEvents[3], allEvents[4]],
            ReadPage: (offset, count) => [.. allEvents.Skip((int)offset).Take(count)]);

        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sessionId,
            CreatedAt = BaseTime.ToUnixTimeMilliseconds(),
            IsSeeded = false,
        };
        var windowedSession = Session.FromWindow(sessionId, window, header, inheritedEventCount: 0);
        var ledger = ScheduleLedger.Of(windowedSession, includePrefix: false);
        var active = Assert.Single(ledger.Active);
        Assert.Equal(activeRecurring.Id, active.Id);
        Assert.Equal(BaseTime.AddMinutes(11), active.Rule.ScheduledAt);

        // Unscheduled windowed session incurs 0 page faults when armed by ScheduleService.
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var time = new FakeTimeProvider(BaseTime);
        using var schedules = new ScheduleService(ctx, time, Path.Combine(_root, "f25-wake.json"));

        var unscheduledWindow = new SessionWindow(
            ResidentFrom: 2,
            TotalEvents: 3,
            Resident: [new() { Type = SessionEventTypes.TurnStart, Seq = 2, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new TurnStartPayload(1) }],
            ReadPage: (offset, count) => [new() { Type = SessionEventTypes.TurnStart, Seq = offset, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new TurnStartPayload(1) }]);
        var unscheduledId = SessionId.Create($"s-unsched-{Guid.NewGuid():N}");
        var unscheduledSession = Session.FromWindow(unscheduledId, unscheduledWindow, header with { Id = unscheduledId }, inheritedEventCount: 0);
        var stubAgent = new AgentLoopAgent(ctx, unscheduledId, new AgentOptions("p", "m"), unscheduledSession, _ => 0);
        var faultsBefore = unscheduledSession.PageFaults;
        // Directly test ScheduleLedger.Of(unscheduledSession) + Create/List incurs 0 page faults.
        Assert.Empty(ScheduleLedger.Of(unscheduledSession).Active);
        Assert.Equal(faultsBefore, unscheduledSession.PageFaults);
        _ = schedules.Create(stubAgent, "new", "new prompt", new ScheduleTiming.After(30));
        Assert.Single(schedules.List(stubAgent));
        Assert.Equal(faultsBefore, unscheduledSession.PageFaults);

        // Reverting an active schedule updates WakeIndex via session.Reverted subscription.
        var liveHandle = await agents.Create(new CreateAgentOptions(Cwd: _root), TestContext.Current.CancellationToken);
        using var ownership = liveHandle.Dispose;
        var liveRecord = schedules.Create(liveHandle.Agent, "live", "live prompt", new ScheduleTiming.After(60));
        Assert.NotNull(schedules.WakeIndex.Get(liveHandle.Agent.AgentId, liveHandle.Agent.Id));
        var createdEvent = liveHandle.Agent.Session.SnapshotEvents().Last(e => e.Data is ScheduleChangePayload);
        liveHandle.Agent.Session.Revert(createdEvent.Seq, "undo schedule");
        Assert.Empty(schedules.List(liveHandle.Agent));
        Assert.Null(schedules.WakeIndex.Get(liveHandle.Agent.AgentId, liveHandle.Agent.Id));
        _ = liveRecord;
    }

    [Fact]
    public async Task R2_F26_ScheduleService_BacksOffTransientFailuresAndRetiresPermanentFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseTime);
        var wakeIndexPath = Path.Combine(_root, "f26-wake.json");

        // Part A: Transient wake failure backs off for InitialWakeBackoff (5s), then retries.
        var transientAgentId = AgentId.Create("agent-f26-transient");
        var transientSessionId = SessionId.Create($"s-f26-t-{Guid.NewGuid():N}");
        var transientAttempts = 0;
        var ctxA = new Context();
        _ = new SessionStore(ctxA);
        var profileA = new AgentProfile(transientAgentId, "t", null, AgentBackendKind.Local, transientSessionId, [transientSessionId], AgentLifecycleState.Suspended);
        ctxA.Provide(IPersistentAgentManager.ServiceName, new ScriptedWakeManager((_, _, _) =>
        {
            Interlocked.Increment(ref transientAttempts);
            return Task.FromException<IAgent>(new IOException("transient storage lock"));
        }, profileA));

        new ScheduleWakeIndex(wakeIndexPath).Upsert(new ScheduleWakeEntry(transientAgentId, transientSessionId, BaseTime.AddSeconds(10).ToUnixTimeMilliseconds()));

        using (var schedulesA = new ScheduleService(ctxA, time, wakeIndexPath))
        {
            time.Advance(TimeSpan.FromSeconds(10));
            var deadline = DateTimeOffset.UtcNow + AsyncTimeout;
            while (Volatile.Read(ref transientAttempts) < 1 && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(10, ct);
            Assert.Equal(1, Volatile.Read(ref transientAttempts));
            Assert.NotNull(schedulesA.WakeIndex.Get(transientAgentId, transientSessionId));

            // Advancing by only 2s must NOT retry yet (5s backoff).
            time.Advance(TimeSpan.FromSeconds(2));
            await Task.Delay(50, ct);
            Assert.Equal(1, Volatile.Read(ref transientAttempts));

            // Advancing remaining 3s reaches 5s backoff and retries.
            time.Advance(TimeSpan.FromSeconds(3));
            deadline = DateTimeOffset.UtcNow + AsyncTimeout;
            while (Volatile.Read(ref transientAttempts) < 2 && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(10, ct);
            Assert.Equal(2, Volatile.Read(ref transientAttempts));
        }

        // Part B: Permanent failure retires wake index entry immediately.
        var permAgentId = AgentId.Create("agent-f26-perm");
        var permSessionId = SessionId.Create($"s-f26-p-{Guid.NewGuid():N}");
        var permIndexPath = Path.Combine(_root, "f26-perm-wake.json");
        var permAttempts = 0;
        var ctxB = new Context();
        _ = new SessionStore(ctxB);
        var profileB = new AgentProfile(permAgentId, "p", null, AgentBackendKind.Local, permSessionId, [permSessionId], AgentLifecycleState.Suspended);
        ctxB.Provide(IPersistentAgentManager.ServiceName, new ScriptedWakeManager((_, _, _) =>
        {
            Interlocked.Increment(ref permAttempts);
            return Task.FromException<IAgent>(new SessionPersistenceNotFoundException(permSessionId));
        }, profileB));

        new ScheduleWakeIndex(permIndexPath).Upsert(new ScheduleWakeEntry(permAgentId, permSessionId, BaseTime.AddSeconds(5).ToUnixTimeMilliseconds()));
        using var schedulesB = new ScheduleService(ctxB, time, permIndexPath);
        time.Advance(TimeSpan.FromSeconds(5));
        var permDeadline = DateTimeOffset.UtcNow + AsyncTimeout;
        while (schedulesB.WakeIndex.Get(permAgentId, permSessionId) is not null && DateTimeOffset.UtcNow < permDeadline)
            await Task.Delay(10, ct);
        Assert.Equal(1, Volatile.Read(ref permAttempts));
        Assert.Null(schedulesB.WakeIndex.Get(permAgentId, permSessionId));
    }

    [Fact]
    public async Task R2_F38_BoardNotifier_ConcurrentToolExecutions_UpdateCursorSafely()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var board = SwarmBoard.Register(ctx, new ManualClock());
        using var boardRegistration = BoardTools.Apply(ctx);
        tools.Register(new ToolDefinition
        {
            Name = "noop",
            Description = "noop",
            Parameters = new JsonObject(),
            Output = new ToolOutputDefinition(new JsonObject(), (_, _) => [new TextBlock("ok")]),
            IsConcurrencySafe = _ => true,
            Execute = (_, _) => Task.FromResult<object?>(new { ok = true }),
        });

        var main = (await agents.Create(new CreateAgentOptions(SessionId.Create($"board-main-{Guid.NewGuid():N}"), null, new AgentOptions("p", "m")), ct)).Agent;
        var peerId = SessionId.Create($"board-peer-{Guid.NewGuid():N}");
        var peerSession = ctx.Get<SessionStore>(SessionStore.ServiceName)!.Create(peerId, header: new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = peerId,
            CreatedAt = BaseTime.ToUnixTimeMilliseconds(),
            ParentSession = main.Id,
            RootSession = main.Id,
            DelegationDepth = 1,
            IsSeeded = false,
        });
        var peer = new AgentLoopAgent(ctx, peerId, new AgentOptions("p", "m"), peerSession, _ => 0);

        board.Post(peer, "main", BoardMessageKind.Info, "initial notice", null, "call-init");

        using var barrier = new Barrier(ConcurrentWorkerCount);
        var tasks = Enumerable.Range(0, ConcurrentWorkerCount).Select(index => Task.Run(async () =>
        {
            barrier.SignalAndWait(ct);
            if (index % 2 == 0)
                board.Post(peer, "main", BoardMessageKind.Info, $"msg-{index}", null, $"call-post-{index}");
            return await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create($"call-noop-{index}"),
                Name = "noop",
                Arguments = JsonDocument.Parse("{}").RootElement,
                Agent = main,
                Signal = ct,
            });
        }, ct)).ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, result => Assert.IsType<ToolExecutionResult.Success>(result));
        var noticeCount = results
            .OfType<ToolExecutionResult.Success>()
            .Count(s => s.Content.Any(b => b is TextBlock tb && tb.Text.Contains("<shared-board-notice>", StringComparison.Ordinal)));
        Assert.True(noticeCount >= 1);
    }

    [Fact]
    public async Task R2_F39_LocalExecutionHandle_ScopesOutcomeAndErrorsAcrossReusedTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        var turn = 0;
        await using var server = await MockDeepSeekServer.StartAsync(_ =>
        {
            var current = Interlocked.Increment(ref turn);
            return current switch
            {
                1 => (StatusCodes.Status400BadRequest, ["turn-1-failed"]),
                2 => (StatusCodes.Status200OK, TextSse("turn-2-ok")),
                _ => (StatusCodes.Status400BadRequest, ["turn-3-failed"]),
            };
        }, ct);

        using var harness = new RuntimeHarness(_root, llmBaseUrl: server.BaseUrl);
        var handle = await harness.LocalBackend.DispatchAsync(
            new AgentDispatchRequest(
                Prompt: "first",
                Cwd: harness.WorkspaceDir,
                WaitForCompletion: true,
                AgentOptions: new AgentOptions("test-provider", "test-model")),
            ct);

        var snap1 = await handle.GetStatusAsync(ct);
        Assert.True(snap1.Completed);
        Assert.Equal(AgentExecutionOutcome.Failed, snap1.Outcome);
        Assert.NotNull(snap1.Error);
        Assert.Null(snap1.Output);

        await handle.SendAsync("second", AgentMessageIntent.Task, cancellationToken: ct);
        await harness.Agents.Get(handle.SessionId!.Value)!.WhenIdle().WaitAsync(AsyncTimeout, ct);
        var snap2 = await handle.GetStatusAsync(ct);
        Assert.True(snap2.Completed);
        Assert.Equal(AgentExecutionOutcome.Completed, snap2.Outcome);
        Assert.Null(snap2.Error);
        Assert.Equal("turn-2-ok", snap2.Output);

        await handle.SendAsync("third", AgentMessageIntent.Task, cancellationToken: ct);
        await harness.Agents.Get(handle.SessionId!.Value)!.WhenIdle().WaitAsync(AsyncTimeout, ct);
        var snap3 = await handle.GetStatusAsync(ct);
        Assert.True(snap3.Completed);
        Assert.Equal(AgentExecutionOutcome.Failed, snap3.Outcome);
        Assert.NotNull(snap3.Error);
        Assert.Null(snap3.Output);
    }
}
