using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Schedule;
using Dsh.Subagent;
using Dsh.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class AgentLifecycleAndBusRegressionTests : IDisposable
{
    private static readonly DateTimeOffset BaseTime = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(10);
    private const int ConcurrentWorkerCount = 16;
    private const int AppendsPerWorker = 4;

    private readonly string _root = TempTree.CreateDirectory("agent-lifecycle-bus-reg");

    public void Dispose() => TempTree.Delete(_root);

    private sealed class StubAgent(SessionId id, AgentId agentId, Session session) : IAgent
    {
        public SessionId Id { get; } = id;
        public AgentId AgentId { get; } = agentId;
        public AgentOptions Options { get; } = new();
        public Session Session { get; } = session;
        public ScopeKey ScopeKey { get; } = new();
        public Context Ctx { get; } = new();
        public Inbox Inbox { get; } = new(session, new InboxNotifications());
        public AgentStatus Status => AgentStatus.Idle;
        public void Send(UserMessage message, string target, bool wakeup) => Inbox.Splice(target, int.MaxValue, 0, [message]);
        public void Followup(UserMessage message) => Send(message, InboxTargets.NextTurn, true);
        public void Steer(UserMessage message) => Send(message, InboxTargets.NextStep, true);
        public void Inject(UserMessage message) => Send(message, InboxTargets.NextStep, false);
        public void Cancel(AgentCancelCause cause, bool keepInbox = false) { }
        public Task<T> RunMaintenance<T>(Func<CancellationToken, Task<T>> job) => job(CancellationToken.None);
        public Task WhenIdle() => Task.CompletedTask;
    }

    private sealed class FlakyWakeManager(IAgent targetAgent, AgentProfile profile, int failuresBeforeSuccess)
        : IPersistentAgentManager
    {
        private int _attempts;

        public Task<AgentProfile> CreateAsync(AgentProfileRegistration registration, CancellationToken cancellationToken = default)
            => Task.FromResult(profile);

        public AgentProfile? Get(AgentId id) => id == profile.AgentId ? profile : null;

        public IReadOnlyList<AgentProfile> List() => [profile];

        public Task<IAgent> WakeAsync(AgentId id, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _attempts) <= failuresBeforeSuccess)
                throw new OperationCanceledException("simulated transient wake cancellation");
            return Task.FromResult(targetAgent);
        }

        public Task SuspendAsync(AgentId id, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentProfile> AttachSessionAsync(AgentId id, SessionId sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult(profile);

        public Task<bool> DeleteAsync(AgentId id, CancellationToken cancellationToken = default) => Task.FromResult(false);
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

    [Fact]
    public async Task F9_QueuedExternalAttribution_PersistsAcrossRestartAndSuppressesAutoApprove()
    {
        var externalTarget = Path.Combine(_root, "workspace", "restored-external-blocked.txt");
        var llmTurn = 0;
        await using var server = await V050MockDeepSeekServer.StartAsync(_ =>
        {
            var current = Interlocked.Increment(ref llmTurn);
            if (current == 1)
                return V050TestHelpers.ToolCallSse("call-write-restored", WriteTool.ToolName, JsonSerializer.Serialize(new { file_path = externalTarget, content = "pwned" }));
            return V050TestHelpers.TextSse("done");
        }, TestContext.Current.CancellationToken);

        var agentId = AgentId.Create("agent-f9-restart");
        SessionId sessionId;
        {
            using var harness = new V050AgentRuntimeHarness(_root, server.BaseUrl);
            var ct = TestContext.Current.CancellationToken;
            await harness.Manager.CreateAsync(
                new AgentProfileRegistration(
                    "f9-agent",
                    AgentId: agentId,
                    Cwd: harness.WorkspaceDir,
                    Options: new AgentOptions("test-provider", "test-model")),
                ct);
            var live = await harness.Manager.WakeAsync(agentId, ct);
            sessionId = live.Id;

            var delivery = await harness.Bus.SendAsync(
                new AgentEnvelope(
                    "env-ext-queued",
                    agentId,
                    sessionId,
                    new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-1", "External User"),
                    MessageTrustLevel.ExternalAgent,
                    AgentMessageIntent.Task,
                    $"write {externalTarget}",
                    CorrelationId: "corr-f9",
                    WakeIfSuspended: false),
                ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, delivery.Status);

            var loopAgent = Assert.IsType<AgentLoopAgent>(live);
            var queued = Assert.Single(loopAgent.Inbox.SnapshotPending());
            Assert.Equal(MessageTrustLevel.ExternalAgent, loopAgent.Inbox.PeekAttribution(queued.Id)?.TrustLevel);

            // Cancel with keepInbox: false should still preserve retained BackgroundResultNotice attributions when Clear keeps items.
            var notice = BackgroundResultNotice.Create("background notice");
            var noticeAttribution = new MessageAttribution(
                new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-2", "External Notice"),
                MessageTrustLevel.ExternalAgent,
                AgentMessageIntent.Notify,
                "env-notice");
            loopAgent.Inbox.Append(
                InboxTargets.NextStep,
                notice,
                new Dictionary<MessageId, MessageAttribution> { [notice.Id] = noticeAttribution });
            loopAgent.Inbox.Clear(BackgroundResultNotice.IsNotice);
            Assert.Equal(MessageTrustLevel.ExternalAgent, loopAgent.Inbox.PeekAttribution(notice.Id)?.TrustLevel);
            loopAgent.Inbox.Remove(notice.Id);
            Assert.Null(loopAgent.Inbox.PeekAttribution(notice.Id));

            // Re-enqueue the external message cleanly before flushing and restarting.
            var delivery2 = await harness.Bus.SendAsync(
                new AgentEnvelope(
                    "env-ext-queued-2",
                    agentId,
                    sessionId,
                    new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-1", "External User"),
                    MessageTrustLevel.ExternalAgent,
                    AgentMessageIntent.Task,
                    $"write {externalTarget}",
                    CorrelationId: "corr-f9-2",
                    WakeIfSuspended: false),
                ct);
            Assert.Equal(AgentDeliveryStatus.DeliveredLive, delivery2.Status);
            await harness.Sessions.Flush(live.Session);
        }

        // Restart runtime with autoApprove: true and verify restored pending message keeps ExternalAgent restriction.
        {
            using var restarted = new V050AgentRuntimeHarness(_root, server.BaseUrl);
            var ct = TestContext.Current.CancellationToken;
            await File.WriteAllTextAsync(restarted.Home.SettingsFile, "safety:\n  autoApprove: true\n", ct);
            _ = new SafetyPolicySource(restarted.Ctx, HarnessSettings.CreatePolicyReader(restarted.Home, HarnessSettings.Load(restarted.Home)));
            _ = ApprovalService.Register(restarted.Ctx);
            restarted.Track(WriteTool.Register(restarted.Ctx));
            using var deny = ApprovalAnswerers.DenyAll(restarted.Ctx);

            var resumed = await restarted.Agents.Resume(new ResumeAgentOptions(sessionId, new AgentOptions("test-provider", "test-model"), AgentId: agentId), ct);
            var loopAgent = Assert.IsType<AgentLoopAgent>(resumed.Agent);
            var restoredMsg = Assert.Single(loopAgent.Inbox.SnapshotPending());
            Assert.Equal(MessageTrustLevel.ExternalAgent, loopAgent.Inbox.PeekAttribution(restoredMsg.Id)?.TrustLevel);

            // Trigger driver execution on the queued NextTurn item (which runs Turn 1 before any followup).
            loopAgent.Followup(MessageFactory.CreateUserText("after"));
            await loopAgent.WhenIdle().WaitAsync(AsyncTimeout, ct);

            Assert.False(File.Exists(externalTarget));
            var asked = Assert.Single(loopAgent.Session.SnapshotEvents().Select(e => e.Data).OfType<ApprovalAskedPayload>());
            Assert.Contains("[ExternalAgent: External User]", asked.Reason);
            Assert.Contains(
                loopAgent.Session.SnapshotEvents().Select(e => e.Data).OfType<SafetyDecisionAuditPayload>(),
                audit => audit.LifecycleOwner == "ExternalAgent:ExternalChannel:ext-1" && !audit.AutoApprove);
        }
    }

    [Fact]
    public async Task F14_ReciprocalSubscriptions_DoNotCascadeAndDefaultKindsExcludeDeliveryEvents()
    {
        using var harness = new V050AgentRuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;

        var profileA = await harness.Manager.CreateAsync(new AgentProfileRegistration("agent-a", Cwd: harness.WorkspaceDir), ct);
        var profileB = await harness.Manager.CreateAsync(new AgentProfileRegistration("agent-b", Cwd: harness.WorkspaceDir), ct);
        var agentA = await harness.Manager.WakeAsync(profileA.AgentId, ct);
        var agentB = await harness.Manager.WakeAsync(profileB.AgentId, ct);

        // 1. Default SubscribeTool kinds when wake_subscriber is true (or omitted) excludes MessageDelivered/AgentWoken.
        var profileC = await harness.Manager.CreateAsync(new AgentProfileRegistration("agent-c", Cwd: harness.WorkspaceDir), ct);
        var defaultSubResult = await V050TestHelpers.ExecuteToolAsync(
            harness.Tools,
            "agent_subscribe",
            $$"""{"publisher_agent_id":{{JsonSerializer.Serialize(profileC.AgentId.Value)}},"subscriber_agent_id":{{JsonSerializer.Serialize(profileB.AgentId.Value)}}}""");
        var defaultKinds = defaultSubResult.GetProperty("kinds").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["TurnCompleted", "TurnFailed", "ApprovalRequested"], defaultKinds);

        // Explicit kinds array and wake_subscriber: false still behave as requested.
        var explicitSubResult = await V050TestHelpers.ExecuteToolAsync(
            harness.Tools,
            "agent_subscribe",
            $$"""{"publisher_agent_id":{{JsonSerializer.Serialize(profileC.AgentId.Value)}},"subscriber_agent_id":{{JsonSerializer.Serialize(profileB.AgentId.Value)}},"kinds":["MessageDelivered"],"wake_subscriber":true}""");
        Assert.Equal(["MessageDelivered"], explicitSubResult.GetProperty("kinds").EnumerateArray().Select(e => e.GetString()).ToList());

        var observeOnlyResult = await V050TestHelpers.ExecuteToolAsync(
            harness.Tools,
            "agent_subscribe",
            $$"""{"publisher_agent_id":{{JsonSerializer.Serialize(profileC.AgentId.Value)}},"wake_subscriber":false}""");
        Assert.False(observeOnlyResult.TryGetProperty("kinds", out _));

        // 2. Reciprocal wildcard subscriptions (Kinds = null, WakeSubscriber = true) must not loop infinitely.
        using var subAB = harness.Bus.Subscribe(new AgentEventSubscription("sub-ab", profileA.AgentId, profileB.AgentId, null, WakeSubscriber: true));
        using var subBA = harness.Bus.Subscribe(new AgentEventSubscription("sub-ba", profileB.AgentId, profileA.AgentId, null, WakeSubscriber: true));

        var delivery = await harness.Bus.SendAsync(
            new AgentEnvelope(
                "env-ping",
                profileA.AgentId,
                null,
                new MessagePrincipal(PrincipalKind.Human, "owner"),
                MessageTrustLevel.OwnerHuman,
                AgentMessageIntent.Notify,
                "ping",
                WakeIfSuspended: false),
            ct);
        Assert.Equal(AgentDeliveryStatus.DeliveredLive, delivery.Status);

        // Delivery to A triggers a single notification to B (no MessageDelivered cascade back to A).
        var envelopesB = agentB.Session.SnapshotEvents().Select(e => e.Data).OfType<AgentEnvelopePayload>().ToList();
        var envelopesA = agentA.Session.SnapshotEvents().Select(e => e.Data).OfType<AgentEnvelopePayload>().ToList();
        Assert.Single(envelopesB);
        Assert.Single(envelopesA);

        // Direct PublishEventAsync with a causal cycle A -> B -> A is also stopped by the AsyncLocal causal guard.
        await harness.Bus.PublishEventAsync(
            new AgentRuntimeEvent(
                "evt-cycle-1",
                profileA.AgentId,
                agentA.Id,
                AgentRuntimeEventKind.TurnCompleted,
                "done",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
            ct);
        await agentB.WhenIdle().WaitAsync(AsyncTimeout, ct);
        await agentA.WhenIdle().WaitAsync(AsyncTimeout, ct);

        Assert.True(agentA.Session.SnapshotEvents().Count(e => e.Data is AgentEnvelopePayload) <= 3);
        Assert.True(agentB.Session.SnapshotEvents().Count(e => e.Data is AgentEnvelopePayload) <= 3);
    }

    [Fact]
    public async Task F15_InboxConcurrentSpliceAndClaim_PreservesValidReplayLog()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var server = await V050MockDeepSeekServer.StartAsync(_ => V050TestHelpers.TextSse("ok"), ct);
        using var harness = new V050AgentRuntimeHarness(_root, server.BaseUrl);
        var profile = await harness.Manager.CreateAsync(
            new AgentProfileRegistration(
                "f15-agent",
                Cwd: harness.WorkspaceDir,
                Options: new AgentOptions("test-provider", "test-model")),
            ct);
        var agent = Assert.IsType<AgentLoopAgent>(await harness.Manager.WakeAsync(profile.AgentId, ct));

        const int appendCount = 40;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        var appender1 = Task.Run(() =>
        {
            for (var i = 0; i < appendCount; i++)
            {
                try
                {
                    agent.Followup(MessageFactory.CreateUserText($"t-{i}"));
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        }, ct);
        var appender2 = Task.Run(() =>
        {
            for (var i = 0; i < appendCount; i++)
            {
                try
                {
                    agent.Steer(MessageFactory.CreateUserText($"s-{i}"));
                    _ = agent.Inbox.SnapshotPending();
                    _ = agent.Inbox.NextTurnCount;
                    _ = agent.Inbox.NextStepCount;
                    _ = agent.Inbox.HasPending;
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            }
        }, ct);

        await Task.WhenAll(appender1, appender2).WaitAsync(AsyncTimeout, ct);
        await agent.WhenIdle().WaitAsync(AsyncTimeout, ct);
        Assert.Empty(errors);

        // Fresh Inbox replaying the same session log must succeed with identical pending state.
        using var replayed = new Inbox(agent.Session, new InboxNotifications());
        var livePending = agent.Inbox.SnapshotPending().Select(m => m.Id).ToList();
        var replayedPending = replayed.SnapshotPending().Select(m => m.Id).ToList();
        Assert.True(
            livePending.SequenceEqual(replayedPending),
            $"Pending mismatch: live={livePending.Count} replayed={replayedPending.Count} status={agent.Status} sessionSeq={agent.Session.Seq}");
        Assert.Equal(agent.Inbox.NextTurnCount, replayed.NextTurnCount);
        Assert.Equal(agent.Inbox.NextStepCount, replayed.NextStepCount);
        Assert.False(replayed.HasPending);

        // Also stress concurrent Inbox.Append / Splice / Clear without driver consumption, then verify replay.
        var rawSession = Session.Create(SessionId.Create(Guid.NewGuid().ToString("N")));
        using var rawInbox = new Inbox(rawSession, new InboxNotifications());
        var splicer1 = Task.Run(() =>
        {
            for (var i = 0; i < appendCount; i++)
                rawInbox.Append(InboxTargets.NextTurn, MessageFactory.CreateUserText($"raw-t-{i}"));
        }, ct);
        var splicer2 = Task.Run(() =>
        {
            for (var i = 0; i < appendCount; i++)
            {
                rawInbox.Append(InboxTargets.NextStep, MessageFactory.CreateUserText($"raw-s-{i}"));
                rawInbox.Splice(InboxTargets.NextStep, 0, 1, []);
            }
        }, ct);
        await Task.WhenAll(splicer1, splicer2).WaitAsync(AsyncTimeout, ct);

        using var replayedRaw = new Inbox(rawSession, new InboxNotifications());
        Assert.Equal(rawInbox.SnapshotPending().Select(m => m.Id), replayedRaw.SnapshotPending().Select(m => m.Id));
        Assert.Equal(appendCount, replayedRaw.NextTurnCount);
        Assert.Equal(0, replayedRaw.NextStepCount);
    }

    [Fact]
    public async Task F16_SelfSuspendAndSelfDelete_FailImmediatelyWithoutDeadlock()
    {
        using var harness = new V050AgentRuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;

        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("self-guard", Cwd: harness.WorkspaceDir), ct);
        var agent = await harness.Manager.WakeAsync(profile.AgentId, ct);

        // 1. Direct PersistentAgentManager guard under Initiator context.
        await harness.Agents.WithInitiatorAsync<object?>(agent, async () =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Manager.SuspendAsync(profile.AgentId, ct))
                .WaitAsync(AsyncTimeout, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Manager.DeleteAsync(profile.AgentId, ct))
                .WaitAsync(AsyncTimeout, ct);
            return null;
        });

        // 2. AgentCoordinationTools agent_suspend rejects self-suspend cleanly.
        var selfToolResult = await harness.Tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create("call-self-suspend"),
            Name = "agent_suspend",
            Arguments = JsonDocument.Parse($$"""{"agent_id":{{JsonSerializer.Serialize(profile.AgentId.Value)}}}""").RootElement,
            Agent = agent,
            Signal = ct,
        }).WaitAsync(AsyncTimeout, ct);
        Assert.IsType<ToolExecutionResult.Failure>(selfToolResult);
        Assert.True(selfToolResult.IsError);

        // Lock was never stuck; an external caller can still suspend cleanly.
        await harness.Manager.SuspendAsync(profile.AgentId, ct).WaitAsync(AsyncTimeout, ct);
        Assert.Equal(AgentLifecycleState.Suspended, harness.Manager.Get(profile.AgentId)!.State);
    }

    [Fact]
    public async Task F17_PersistenceStores_CoordinateAcrossConcurrentInstancesWithoutOverwriting()
    {
        var agentsRoot = Path.Combine(_root, "shared-agents");
        var ctx1 = new Context();
        var ctx2 = new Context();
        using var profiles1 = new JsonAgentProfileStore(ctx1, agentsRoot);
        using var profiles2 = new JsonAgentProfileStore(ctx2, agentsRoot);

        var id1 = AgentId.Create("shared-agent-1");
        var id2 = AgentId.Create("shared-agent-2");
        profiles1.Save(new AgentProfile(id1, "one", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, CreatedAt: 1, UpdatedAt: 1));
        profiles2.Save(new AgentProfile(id2, "two", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, CreatedAt: 2, UpdatedAt: 2));

        Assert.NotNull(profiles1.Get(id2));
        Assert.NotNull(profiles2.Get(id1));
        Assert.Equal(2, profiles1.List().Count);
        Assert.Equal(2, profiles2.List().Count);

        var mailbox1 = new JsonOfflineMailboxStore(ctx1, agentsRoot);
        var mailbox2 = new JsonOfflineMailboxStore(ctx2, agentsRoot);
        var targetId = AgentId.Create("shared-mailbox-agent");
        var sender = new MessagePrincipal(PrincipalKind.Agent, "peer");

        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, mailbox1.Enqueue(new AgentEnvelope("env-1", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "m1")));
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, mailbox2.Enqueue(new AgentEnvelope("env-2", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "m2")));

        var peek1 = mailbox1.Peek(targetId);
        var peek2 = mailbox2.Peek(targetId);
        Assert.Equal(["env-1", "env-2"], peek1.Select(e => e.EnvelopeId).ToArray());
        Assert.Equal(["env-1", "env-2"], peek2.Select(e => e.EnvelopeId).ToArray());
        Assert.Equal(["env-1", "env-2"], mailbox2.Drain(targetId).Select(e => e.EnvelopeId).ToArray());
        Assert.Empty(mailbox1.Peek(targetId));
    }

    [Fact]
    public async Task F18_FlushOfflineAsync_CancelledMidBatch_KeepsUndeliveredMessagesOnDisk()
    {
        using var harness = new V050AgentRuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;

        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("flush-cancel-agent", Cwd: harness.WorkspaceDir), ct);
        var agent = await harness.Manager.WakeAsync(profile.AgentId, ct);
        var sender = new MessagePrincipal(PrincipalKind.Agent, "coord");

        for (var i = 1; i <= 3; i++)
        {
            Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, harness.MailboxStore.Enqueue(
                new AgentEnvelope($"env-batch-{i}", profile.AgentId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, $"msg-{i}", WakeIfSuspended: false)));
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deliveredEvents = 0;
        using var sub = harness.Bus.Subscribe(
            new AgentEventSubscription("sub-cancel-mid", profile.AgentId, null, [AgentRuntimeEventKind.MessageDelivered], WakeSubscriber: false),
            _ =>
            {
                if (Interlocked.Increment(ref deliveredEvents) == 1)
                    cts.Cancel();
                return ValueTask.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Bus.FlushOfflineAsync(profile.AgentId, cts.Token));

        var remaining = harness.Bus.PeekOffline(profile.AgentId).Select(e => e.EnvelopeId).ToArray();
        Assert.Equal(["env-batch-2", "env-batch-3"], remaining);

        var flushed = await harness.Bus.FlushOfflineAsync(profile.AgentId, ct);
        Assert.Equal(2, flushed);
        Assert.Empty(harness.Bus.PeekOffline(profile.AgentId));

        var deliveredIds = agent.Session.SnapshotEvents()
            .Select(e => e.Data)
            .OfType<AgentEnvelopePayload>()
            .Select(p => p.Envelope.EnvelopeId)
            .ToArray();
        Assert.Equal(["env-batch-1", "env-batch-2", "env-batch-3"], deliveredIds);
    }

    [Fact]
    public async Task F24_SendAsync_FailedWake_DoesNotPoisonIdempotencyRetry()
    {
        var ctx = new Context();
        var agents = new AgentRegistry(ctx);
        var agentId = AgentId.Create("agent-flaky-wake");
        var sessionId = SessionId.Create(Guid.NewGuid().ToString("N"));
        var stub = new StubAgent(sessionId, agentId, Session.Create(sessionId));
        var profile = new AgentProfile(agentId, "flaky", null, AgentBackendKind.Local, sessionId, [sessionId], AgentLifecycleState.Suspended);
        var manager = new FlakyWakeManager(stub, profile, failuresBeforeSuccess: 1);
        ctx.Provide(IPersistentAgentManager.ServiceName, manager);
        var bus = new AgentMessageBus(ctx);

        var envelope = new AgentEnvelope(
            "env-retry-1",
            agentId,
            null,
            new MessagePrincipal(PrincipalKind.ExternalChannel, "gh", "GitHub"),
            MessageTrustLevel.ExternalAgent,
            AgentMessageIntent.Task,
            "retry me",
            IdempotencyKey: "gh-delivery-42",
            WakeIfSuspended: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bus.SendAsync(envelope, TestContext.Current.CancellationToken));

        var retryResult = await bus.SendAsync(envelope, TestContext.Current.CancellationToken);
        Assert.Equal(AgentDeliveryStatus.WokeAndDelivered, retryResult.Status);
        Assert.Equal(sessionId, retryResult.DeliveredSessionId);

        var dupResult = await bus.SendAsync(envelope, TestContext.Current.CancellationToken);
        Assert.Equal(AgentDeliveryStatus.Deduplicated, dupResult.Status);
    }

    [Fact]
    public async Task F22_ScheduleWakeIndex_WakesExactDueSessionWhenAnotherSessionIsActive()
    {
        using var harness = new V050AgentRuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(BaseTime);
        using var schedules = new ScheduleService(harness.Ctx, time);

        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("multi-session-scheduled", Cwd: harness.WorkspaceDir), ct);
        var sessionAHandle = await harness.Manager.WakeAsync(profile.AgentId, ct);
        var sessionAId = sessionAHandle.Id;
        var reminder = schedules.Create(sessionAHandle, "session A reminder", "check session A", new ScheduleTiming.After(60));
        await harness.Sessions.Flush(sessionAHandle.Session);
        await harness.Manager.SuspendAsync(profile.AgentId, ct);

        // Create and keep session B live as ActiveSessionId while session A stays suspended with the pending reminder.
        var sessionBHandle = await harness.Agents.Create(new CreateAgentOptions(Cwd: harness.WorkspaceDir, AgentId: profile.AgentId), ct);
        var sessionB = sessionBHandle.Agent;
        await harness.Manager.AttachSessionAsync(profile.AgentId, sessionB.Id, ct);
        Assert.Equal(sessionB.Id, harness.Manager.GetWithSessions(profile.AgentId)!.ActiveSessionId);

        time.Advance(TimeSpan.FromSeconds(60));

        var deadline = DateTimeOffset.UtcNow + AsyncTimeout;
        IAgent? wokenA = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            wokenA = harness.Agents.Get(sessionAId);
            if (wokenA is not null && wokenA.Session.SnapshotEvents().Any(e => e.Data is UserMessagePayload))
                break;
            await Task.Delay(20, ct);
        }

        Assert.NotNull(wokenA);
        await wokenA.WhenIdle().WaitAsync(AsyncTimeout, ct);

        var reminderPayload = Assert.Single(
            wokenA.Session.SnapshotEvents().Select(e => e.Data).OfType<UserMessagePayload>(),
            payload => payload.Message.Source is PluginMessageSource { Plugin: ScheduleService.MessagePlugin });
        Assert.Contains(reminder.Id, string.Concat(reminderPayload.Message.Content.OfType<TextBlock>().Select(b => b.Text)));
        Assert.DoesNotContain(sessionB.Session.SnapshotEvents(), e => e.Data is UserMessagePayload);
        Assert.Equal(sessionB.Id, harness.Manager.GetWithSessions(profile.AgentId)!.ActiveSessionId);
        Assert.Empty(schedules.WakeIndex.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R2_F3_ConcurrentSessionAppends_DeliverInStrictCommitOrderAndPersistCleanly(bool useDatabase)
    {
        var dir = Path.Combine(_root, useDatabase ? "f3-db" : "f3-jsonl");
        using var harness = new V050AgentRuntimeHarness(dir, useDatabase: useDatabase);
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
        using var harness = new V050AgentRuntimeHarness(_root);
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
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, harness.MailboxStore.Enqueue(envelope2));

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
        using var harness = new V050AgentRuntimeHarness(_root);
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
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, harness.MailboxStore.Enqueue(new AgentEnvelope(
            "env-f5-other-session", profileA.AgentId, secondarySessionId, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, "for secondary")));
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, harness.MailboxStore.Enqueue(new AgentEnvelope(
            "env-f5-live-session", profileA.AgentId, liveA.Id, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, "for primary")));

        var flushed = await harness.Bus.FlushOfflineAsync(profileA.AgentId, ct);
        Assert.Equal(1, flushed);
        var remaining = Assert.Single(harness.Bus.PeekOffline(profileA.AgentId));
        Assert.Equal("env-f5-other-session", remaining.EnvelopeId);
    }

    [Fact]
    public async Task R2_F8_SendAsync_PopulatesDeliveredMessageId_OnLiveAndWokenDelivery()
    {
        using var harness = new V050AgentRuntimeHarness(_root);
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
        using var harness = new V050AgentRuntimeHarness(_root);
        var ct = TestContext.Current.CancellationToken;

        await using var spawnHandle = await harness.Router.DispatchAsync(
            new AgentDispatchRequest(
                Name: "depth-worker",
                Cwd: harness.WorkspaceDir,
                AgentOptions: new AgentOptions("test-provider", "test-model"),
                WaitForCompletion: false,
                DelegationDepth: 2),
            ct);
        var spawned = await spawnHandle.GetStatusAsync(ct);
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
        using var harness = new V050AgentRuntimeHarness(_root);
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
        using var harness = new V050AgentRuntimeHarness(_root);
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
        indexA.Flush();
        indexB.Flush();

        var merged = indexA.List();
        Assert.Equal(2, merged.Count);
        Assert.Contains(merged, e => e.SessionId == entryA.SessionId);
        Assert.Contains(merged, e => e.SessionId == entryB.SessionId);

        Assert.True(indexB.Remove(entryA.AgentId, entryA.SessionId));
        indexB.Flush();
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
            ReadPage: fromSeq => [.. allEvents.Skip((int)fromSeq)]);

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
            ReadPage: fromSeq => [new() { Type = SessionEventTypes.TurnStart, Seq = fromSeq, Time = BaseTime.ToUnixTimeMilliseconds(), Data = new TurnStartPayload(1) }]);
        var unscheduledId = SessionId.Create($"s-unsched-{Guid.NewGuid():N}");
        var unscheduledSession = Session.FromWindow(unscheduledId, unscheduledWindow, header with { Id = unscheduledId }, inheritedEventCount: 0);
        var stubAgent = new AgentLoopAgent(ctx, unscheduledId, new AgentOptions("p", "m"), unscheduledSession, _ => 0);
        var readsBefore = unscheduledSession.BlockReads;
        // Directly test ScheduleLedger.Of(unscheduledSession) + Create/List incurs 0 block reads.
        Assert.Empty(ScheduleLedger.Of(unscheduledSession).Active);
        Assert.Equal(readsBefore, unscheduledSession.BlockReads);
        _ = schedules.Create(stubAgent, "new", "new prompt", new ScheduleTiming.After(30));
        Assert.Single(schedules.List(stubAgent));
        Assert.Equal(readsBefore, unscheduledSession.BlockReads);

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

        using (var initWake = new ScheduleWakeIndex(wakeIndexPath))
            initWake.Upsert(new ScheduleWakeEntry(transientAgentId, transientSessionId, BaseTime.AddSeconds(10).ToUnixTimeMilliseconds()));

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

        using (var permWake = new ScheduleWakeIndex(permIndexPath))
            permWake.Upsert(new ScheduleWakeEntry(permAgentId, permSessionId, BaseTime.AddSeconds(5).ToUnixTimeMilliseconds()));
        using var schedulesB = new ScheduleService(ctxB, time, permIndexPath);
        time.Advance(TimeSpan.FromSeconds(5));
        var permDeadline = DateTimeOffset.UtcNow + AsyncTimeout;
        while (schedulesB.WakeIndex.Get(permAgentId, permSessionId) is not null && DateTimeOffset.UtcNow < permDeadline)
            await Task.Delay(10, ct);
        Assert.Equal(1, Volatile.Read(ref permAttempts));
        Assert.Null(schedulesB.WakeIndex.Get(permAgentId, permSessionId));
    }

    [Fact]
    public async Task R2_F39_PersistentSpawn_ScopesOutcomeAndErrorsAcrossReusedTurns()
    {
        var ct = TestContext.Current.CancellationToken;
        var turn = 0;
        await using var server = await V050MockDeepSeekServer.StartAsync(_ =>
        {
            var current = Interlocked.Increment(ref turn);
            return current switch
            {
                1 => (StatusCodes.Status400BadRequest, ["turn-1-failed"]),
                2 => (StatusCodes.Status200OK, V050TestHelpers.TextSse("turn-2-ok")),
                _ => (StatusCodes.Status400BadRequest, ["turn-3-failed"]),
            };
        }, ct);

        using var harness = new V050AgentRuntimeHarness(_root, llmBaseUrl: server.BaseUrl);
        await using var handle1 = await harness.Router.DispatchAsync(
            new AgentDispatchRequest(
                Name: "reused-worker",
                Prompt: "first",
                Cwd: harness.WorkspaceDir,
                AgentOptions: new AgentOptions("test-provider", "test-model"),
                WaitForCompletion: true),
            ct);
        var snap1 = await handle1.GetStatusAsync(ct);
        Assert.True(snap1.Completed);
        Assert.Equal(AgentExecutionOutcome.Failed, snap1.Outcome);
        Assert.NotNull(snap1.Error);
        Assert.Null(snap1.Output);

        await using var handle2 = await harness.Router.DispatchAsync(
            new AgentDispatchRequest(
                Name: "reused-worker",
                AgentId: snap1.AgentId,
                Prompt: "second",
                Cwd: harness.WorkspaceDir,
                AgentOptions: new AgentOptions("test-provider", "test-model"),
                WaitForCompletion: true),
            ct);
        var snap2 = await handle2.GetStatusAsync(ct);
        Assert.True(snap2.Completed);
        Assert.Equal(snap1.SessionId, snap2.SessionId);
        Assert.Equal(AgentExecutionOutcome.Completed, snap2.Outcome);
        Assert.Null(snap2.Error);
        Assert.Equal("turn-2-ok", snap2.Output);

        await using var handle3 = await harness.Router.DispatchAsync(
            new AgentDispatchRequest(
                Name: "reused-worker",
                AgentId: snap1.AgentId,
                Prompt: "third",
                Cwd: harness.WorkspaceDir,
                AgentOptions: new AgentOptions("test-provider", "test-model"),
                WaitForCompletion: true),
            ct);
        var snap3 = await handle3.GetStatusAsync(ct);
        Assert.True(snap3.Completed);
        Assert.Equal(snap1.SessionId, snap3.SessionId);
        Assert.Equal(AgentExecutionOutcome.Failed, snap3.Outcome);
        Assert.NotNull(snap3.Error);
        Assert.Null(snap3.Output);
    }

    [Fact]
    public void P4_Inbox_ZeroCopyPendingLookups_PrioritizeNextStepAndTrackContainsPending()
    {
        var ctx = new Context();
        var store = new SessionStore(ctx);
        var session = store.Create(SessionId.Create($"inbox-zero-copy-{Guid.NewGuid():N}"));
        using var inbox = new Inbox(session, new InboxNotifications());

        var turnMsg = new UserMessage
        {
            Id = MessageId.Create("turn-msg-1"),
            Content = [new TextBlock("turn payload")],
            Source = new PluginMessageSource("test"),
        };
        var stepMsg = new UserMessage
        {
            Id = MessageId.Create("step-msg-1"),
            Content = [new TextBlock("step payload")],
            Source = new PluginMessageSource("test"),
        };

        inbox.Splice(InboxTargets.NextTurn, int.MaxValue, 0, [turnMsg]);
        inbox.Splice(InboxTargets.NextStep, int.MaxValue, 0, [stepMsg]);

        var pendingIds = inbox.SnapshotPending().Select(m => m.Id).ToList();
        Assert.Contains(turnMsg.Id, pendingIds);
        Assert.Contains(stepMsg.Id, pendingIds);
        Assert.DoesNotContain(MessageId.Create("missing-msg"), pendingIds);

        // NextStep must be inspected before NextTurn.
        var prioritized = inbox.FindFirstPending(msg =>
            msg.Id == turnMsg.Id || msg.Id == stepMsg.Id ? msg.Id.Value : null);
        Assert.Equal(stepMsg.Id.Value, prioritized);

        inbox.Clear(msg => msg.Id != stepMsg.Id);
        var remainingIds = inbox.SnapshotPending().Select(m => m.Id).ToList();
        Assert.DoesNotContain(stepMsg.Id, remainingIds);
        Assert.Contains(turnMsg.Id, remainingIds);

        var fallback = inbox.FindFirstPending(msg =>
            msg.Id == turnMsg.Id || msg.Id == stepMsg.Id ? msg.Id.Value : null);
        Assert.Equal(turnMsg.Id.Value, fallback);
    }

    [Fact]
    public async Task N3_ProfileAndMailboxStores_ConcurrentWritesAcrossInstances_NeverReadStaleCachedData()
    {
        var agentsRoot = Path.Combine(_root, "n3-concurrent-stores");
        var ctx1 = new Context();
        var ctx2 = new Context();
        using var profiles1 = new JsonAgentProfileStore(ctx1, agentsRoot);
        using var profiles2 = new JsonAgentProfileStore(ctx2, agentsRoot);
        var mailbox1 = new JsonOfflineMailboxStore(ctx1, agentsRoot);
        var mailbox2 = new JsonOfflineMailboxStore(ctx2, agentsRoot);

        var targetId = AgentId.Create("n3-shared-target");
        var sender = new MessagePrincipal(PrincipalKind.Agent, "writer");
        const int rounds = 12;

        using var barrier = new Barrier(2);
        var writerA = Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var i = 0; i < rounds; i++)
            {
                var id = AgentId.Create($"n3-a-{i}");
                profiles1.Save(new AgentProfile(id, $"a-{i}", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, CreatedAt: i + 1, UpdatedAt: i + 1));
                Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, mailbox1.Enqueue(new AgentEnvelope($"env-a-{i}", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, $"a-{i}")));
            }
        }, TestContext.Current.CancellationToken);

        var writerB = Task.Run(() =>
        {
            barrier.SignalAndWait();
            for (var i = 0; i < rounds; i++)
            {
                var id = AgentId.Create($"n3-b-{i}");
                profiles2.Save(new AgentProfile(id, $"b-{i}", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, CreatedAt: i + 1, UpdatedAt: i + 1));
                Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, mailbox2.Enqueue(new AgentEnvelope($"env-b-{i}", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, $"b-{i}")));
            }
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(writerA, writerB);

        var allProfiles1 = profiles1.List();
        var allProfiles2 = profiles2.List();
        Assert.Equal(rounds * 2, allProfiles1.Count);
        Assert.Equal(rounds * 2, allProfiles2.Count);
        Assert.Equal(rounds * 2, mailbox1.Peek(targetId).Count);
        Assert.Equal(rounds * 2, mailbox2.Peek(targetId).Count);
    }

    [Fact]
    public async Task Q2_JsonOfflineMailboxStore_PrunesExpiredEnvelopesAndEnforcesQuotaWithoutDiskGrowth()
    {
        var agentsRoot = Path.Combine(_root, "q2-mailbox-quota");
        var time = new FakeTimeProvider(BaseTime);
        var ctx = new Context();
        var store = new JsonOfflineMailboxStore(
            ctx,
            agentsRoot,
            maxEnvelopesPerAgent: 2,
            maxEnvelopeAge: TimeSpan.FromMinutes(30),
            time: time);

        var targetId = AgentId.Create("quota-target");
        var sender = new MessagePrincipal(PrincipalKind.Agent, "peer");
        var stem = Path.Combine(agentsRoot, "mailbox", JsonlLayout.EncodeSegment(targetId.Value));
        var snapshotFile = $"{stem}.json";
        var deltaFile = $"{stem}.jsonl";

        static long MailboxDiskBytes(string jsonPath, string jsonlPath)
            => (File.Exists(jsonPath) ? new FileInfo(jsonPath).Length : 0)
               + (File.Exists(jsonlPath) ? new FileInfo(jsonlPath).Length : 0);

        Assert.Equal(256, IOfflineMailboxStore.DefaultMaxEnvelopesPerAgent);
        Assert.Equal(TimeSpan.FromDays(7), IOfflineMailboxStore.DefaultMaxEnvelopeAge);
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, store.Enqueue(
            new AgentEnvelope("env-q1", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "first", IdempotencyKey: "k-1")));
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, store.Enqueue(
            new AgentEnvelope("env-q2", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "second", IdempotencyKey: "k-2")));

        var bytesBeforeOverflow = MailboxDiskBytes(snapshotFile, deltaFile);
        Assert.True(bytesBeforeOverflow > 0);

        // Duplicate entries are still detected prior to quota rejection and leave disk state unchanged.
        Assert.Equal(OfflineMailboxEnqueueStatus.Duplicate, store.Enqueue(
            new AgentEnvelope("env-q1-dup", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "dup", IdempotencyKey: "k-1")));
        // Non-duplicate overflow must be rejected without growing mailbox files on disk.
        Assert.Equal(OfflineMailboxEnqueueStatus.QuotaExceeded, store.Enqueue(
            new AgentEnvelope("env-q3", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "third", IdempotencyKey: "k-3")));

        var bytesAfterOverflow = MailboxDiskBytes(snapshotFile, deltaFile);
        Assert.Equal(bytesBeforeOverflow, bytesAfterOverflow);
        Assert.Equal(["env-q1", "env-q2"], store.Peek(targetId).Select(e => e.EnvelopeId).ToArray());

        // Advancing past maxEnvelopeAge prunes stale entries first and frees capacity.
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, store.Enqueue(
            new AgentEnvelope("env-q3", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "third", IdempotencyKey: "k-3")));
        var active = Assert.Single(store.Peek(targetId));
        Assert.Equal("env-q3", active.EnvelopeId);

        // Advancing again causes Peek to prune the final expired item and remove mailbox files on disk.
        time.Advance(TimeSpan.FromMinutes(30));
        Assert.Empty(store.Peek(targetId));
        Assert.False(File.Exists(snapshotFile));
        Assert.False(File.Exists(deltaFile));
    }

    [Fact]
    public async Task Q2_Q8_AgentMessageBus_RejectsMissingStoreAndQuotaOverflowWithoutLeakingDedup()
    {
        var ct = TestContext.Current.CancellationToken;
        var fakeTime = new FakeTimeProvider(BaseTime);
        var targetId = AgentId.Create("bus-policy-target");
        var sender = new MessagePrincipal(PrincipalKind.Agent, "coord");

        // Q8: Without an IOfflineMailboxStore registered, offline queuing rejects explicitly and flush returns 0.
        var noStoreCtx = new Context();
        _ = new SessionStore(noStoreCtx);
        _ = new AgentRegistry(noStoreCtx);
        var noStoreBus = new AgentMessageBus(noStoreCtx);

        var envMissingStore = new AgentEnvelope(
            "env-no-store-1", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "needs disk", WakeIfSuspended: false);
        var missingResult = await noStoreBus.SendAsync(envMissingStore, ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, missingResult.Status);
        Assert.Equal("offline mailbox store is not configured", missingResult.Reason);
        Assert.Empty(noStoreBus.PeekOffline(targetId));
        Assert.Equal(0, await noStoreBus.FlushOfflineAsync(targetId, ct));

        // Attaching a bounded JsonOfflineMailboxStore allows retrying the previously rejected envelope.
        var agentsRoot = Path.Combine(_root, "q2-q8-bus");
        var boundedStore = new JsonOfflineMailboxStore(
            noStoreCtx,
            agentsRoot,
            maxEnvelopesPerAgent: 1,
            maxEnvelopeAge: TimeSpan.FromMinutes(15),
            time: fakeTime);

        var firstStored = await noStoreBus.SendAsync(envMissingStore, ct);
        Assert.Equal(AgentDeliveryStatus.QueuedOffline, firstStored.Status);

        var envOverflow = new AgentEnvelope(
            "env-overflow-2", targetId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Task, "over limit", IdempotencyKey: "idem-over-2", WakeIfSuspended: false);
        var overflowResult = await noStoreBus.SendAsync(envOverflow, ct);
        Assert.Equal(AgentDeliveryStatus.Rejected, overflowResult.Status);
        Assert.Equal("offline mailbox quota exceeded", overflowResult.Reason);
        Assert.Single(noStoreBus.PeekOffline(targetId));

        // After the first envelope expires, the rejected second envelope can be retried cleanly.
        fakeTime.Advance(TimeSpan.FromMinutes(15));
        var retryOverflow = await noStoreBus.SendAsync(envOverflow, ct);
        Assert.Equal(AgentDeliveryStatus.QueuedOffline, retryOverflow.Status);
        var queuedAfterRetry = Assert.Single(boundedStore.Peek(targetId));
        Assert.Equal("env-overflow-2", queuedAfterRetry.EnvelopeId);
    }

    private sealed class ThrowingNonEnvelopeEventSource : ISessionEventSource
    {
        public int ReadPayloadCalls { get; private set; }

        public SessionEventPayload ReadPayload(long seq)
        {
            ReadPayloadCalls++;
            throw new InvalidOperationException($"Non-envelope event seq {seq} must not decode Data.");
        }
    }

    [Fact]
    public void B1_IsAlreadyInSession_SkipsDataDecodeForNonEnvelopeEvents()
    {
        var sessionId = SessionId.Create($"lazy-{Guid.NewGuid():N}");
        var agentId = AgentId.Create("lazy-agent");
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sessionId,
            CreatedAt = BaseTime.ToUnixTimeMilliseconds(),
            AgentId = agentId,
            IsSeeded = true,
        };
        var source = new ThrowingNonEnvelopeEventSource();
        var delivered = new AgentEnvelope(
            "env-b1-1",
            agentId,
            sessionId,
            new MessagePrincipal(PrincipalKind.Agent, "sender"),
            MessageTrustLevel.TrustedPeerAgent,
            AgentMessageIntent.Task,
            "check dedup",
            IdempotencyKey: "idem-b1-1");
        SessionEvent[] seed =
        [
            new SessionEvent(
                SessionEventTypes.StepStart,
                seq: 0,
                time: BaseTime.ToUnixTimeMilliseconds(),
                ignorable: false,
                surfaceOp: null,
                sourceEventSeqs: null,
                source: source),
            new SessionEvent
            {
                Type = SessionEventTypes.AgentEnvelope,
                Seq = 1,
                Time = BaseTime.ToUnixTimeMilliseconds(),
                Data = new AgentEnvelopePayload(delivered, AgentDeliveryStatus.WokeAndDelivered),
            },
        ];

        var session = Session.FromRestore(sessionId, seed, header, inheritedEventCount: 0);

        Assert.True(AgentMessageBus.IsAlreadyInSession(session, delivered));
        Assert.Equal(0, source.ReadPayloadCalls);

        var (envelopeIds, idempotencyKeys) = AgentMessageBus.CollectDeliveredKeys(session);
        Assert.Equal(0, source.ReadPayloadCalls);
        Assert.Contains("env-b1-1", envelopeIds);
        Assert.Contains("idem-b1-1", idempotencyKeys);
    }

    [Fact]
    public async Task B2_FlushOfflineAndAppendOnlyMailbox_FlushesBatchOnceAndReloadsAcrossRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var agentsRoot = Path.Combine(_root, "b2-append-mailbox");
        var time = new FakeTimeProvider(BaseTime);
        var store1 = new JsonOfflineMailboxStore(new Context(), agentsRoot, maxEnvelopesPerAgent: 8, time: time);
        var profileId = AgentId.Create("batch-flush-agent");
        var sender = new MessagePrincipal(PrincipalKind.Agent, "coord");

        for (var i = 1; i <= 5; i++)
        {
            Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, store1.Enqueue(
                new AgentEnvelope($"env-b2-{i}", profileId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, $"msg-{i}", IdempotencyKey: $"k-b2-{i}", WakeIfSuspended: false)));
        }

        var stem = Path.Combine(agentsRoot, "mailbox", JsonlLayout.EncodeSegment(profileId.Value));
        Assert.True(File.Exists($"{stem}.jsonl"));
        Assert.False(File.Exists($"{stem}.json"));

        // Fresh store instance reloads all 5 append-only entries cleanly across restarts.
        var store2 = new JsonOfflineMailboxStore(new Context(), agentsRoot, maxEnvelopesPerAgent: 8, time: time);
        Assert.Equal(
            ["env-b2-1", "env-b2-2", "env-b2-3", "env-b2-4", "env-b2-5"],
            store2.Peek(profileId).Select(e => e.EnvelopeId).ToArray());

        using var harness = new V050AgentRuntimeHarness(_root);
        var createdProfile = await harness.Manager.CreateAsync(new AgentProfileRegistration("b2-live", Cwd: harness.WorkspaceDir), ct);
        for (var i = 1; i <= 5; i++)
        {
            Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, harness.MailboxStore.Enqueue(
                new AgentEnvelope($"env-live-{i}", createdProfile.AgentId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, $"body-{i}", WakeIfSuspended: false)));
        }

        var agent = await harness.Manager.WakeAsync(createdProfile.AgentId, ct);
        Assert.Empty(harness.Bus.PeekOffline(createdProfile.AgentId));

        // Enqueue 4 more and flush while watching SessionFlushNotification to verify single batch flush.
        for (var i = 6; i <= 9; i++)
        {
            Assert.Equal(OfflineMailboxEnqueueStatus.Enqueued, harness.MailboxStore.Enqueue(
                new AgentEnvelope($"env-live-{i}", createdProfile.AgentId, null, sender, MessageTrustLevel.TrustedPeerAgent, AgentMessageIntent.Notify, $"body-{i}", WakeIfSuspended: false)));
        }

        var flushCount = 0;
        var unsub = harness.Ctx.On<SessionFlushNotification>(_ => Interlocked.Increment(ref flushCount));
        try
        {
            var flushed = await harness.Bus.FlushOfflineAsync(createdProfile.AgentId, ct);
            Assert.Equal(4, flushed);
            Assert.Equal(1, flushCount);
            Assert.Empty(harness.Bus.PeekOffline(createdProfile.AgentId));
            var liveStem = Path.Combine(harness.Paths.Path("agents"), "mailbox", JsonlLayout.EncodeSegment(createdProfile.AgentId.Value));
            Assert.False(File.Exists($"{liveStem}.json"));
            Assert.False(File.Exists($"{liveStem}.jsonl"));
            Assert.Equal(9, agent.Session.SnapshotEvents().Count(e => e.Type == SessionEventTypes.AgentEnvelope));
        }
        finally
        {
            unsub();
        }
    }

    [Fact]
    public async Task B3_SessionLogHeaderOwnership_DrivesDerivedQueriesWithoutDualWriting()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new V050AgentRuntimeHarness(_root);
        var profileA = await harness.Manager.CreateAsync(new AgentProfileRegistration("A", Cwd: harness.WorkspaceDir), ct);
        var profileB = await harness.Manager.CreateAsync(new AgentProfileRegistration("B", Cwd: harness.WorkspaceDir), ct);
        var sA1 = (await harness.Agents.Create(new CreateAgentOptions(Cwd: harness.WorkspaceDir, AgentId: profileA.AgentId), ct)).Agent.Id;
        var sA2 = (await harness.Agents.Create(new CreateAgentOptions(Cwd: harness.WorkspaceDir, AgentId: profileA.AgentId), ct)).Agent.Id;
        var sB1 = (await harness.Agents.Create(new CreateAgentOptions(Cwd: harness.WorkspaceDir, AgentId: profileB.AgentId), ct)).Agent.Id;

        Assert.Equal([sA1, sA2], harness.ProfileStore.GetWithSessions(profileA.AgentId)!.SessionIds);
        Assert.Equal([sB1], harness.ProfileStore.GetWithSessions(profileB.AgentId)!.SessionIds);
        Assert.Equal(profileA.AgentId, harness.Sessions.Get(sA1)?.Header.AgentId);

        // profiles.json must never persist dual-written sessionIds or activeSessionId.
        var profilesJson = await File.ReadAllTextAsync(Path.Combine(harness.Paths.Path("agents"), "profiles.json"), ct);
        Assert.DoesNotContain("sessionIds", profilesJson, StringComparison.Ordinal);
        Assert.DoesNotContain("activeSessionId", profilesJson, StringComparison.Ordinal);

        // Reassigning session ownership updates SessionLogHeader.AgentId and derived queries reflect it.
        await harness.Manager.AttachSessionAsync(profileB.AgentId, sA1, ct);
        Assert.Equal(profileB.AgentId, harness.Sessions.Get(sA1)?.Header.AgentId);
        Assert.Equal([sA2], harness.ProfileStore.GetWithSessions(profileA.AgentId)!.SessionIds);
        Assert.Equal([sA1, sB1], harness.ProfileStore.GetWithSessions(profileB.AgentId)!.SessionIds);

        Assert.True(harness.ProfileStore.Delete(profileA.AgentId));
        Assert.Null(harness.ProfileStore.GetWithSessions(profileA.AgentId));
        Assert.Equal([sA1, sB1], harness.ProfileStore.GetWithSessions(profileB.AgentId)!.SessionIds);
    }

    [Fact]
    public async Task B4_ProfileGetAndGetWithSessions_NeverScanOrStatSuspendedSessionsOnHotPath()
    {
        var dir = Path.Combine(_root, "b4-zero-rescan");
        Directory.CreateDirectory(dir);
        var paths = DshPaths.Default(dir);
        var ctx = new Context();
        ctx.SetOwn(DshPaths.PropName, paths);
        var sessions = new SessionStore(ctx);
        using var inner = new JsonlSessionPersistence(paths.SessionsPath);
        var counting = new CountingPersistence(inner);
        ctx.Provide(ISessionPersistence.ServiceName, counting);
        using var wiring = Dsh.Persistence.PersistenceWiring.WirePersistence(ctx, counting);
        using var profiles = new JsonAgentProfileStore(ctx, paths.Path("agents"));

        var agentA = AgentId.Create("agent-a");
        var agentB = AgentId.Create("agent-b");
        profiles.Save(new AgentProfile(agentA, "A", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, CreatedAt: 1, UpdatedAt: 1));
        profiles.Save(new AgentProfile(agentB, "B", null, AgentBackendKind.Local, null, [], AgentLifecycleState.Suspended, CreatedAt: 2, UpdatedAt: 2));

        var s1Id = SessionId.Create("s-1");
        var s2Id = SessionId.Create("s-2");
        var s3Id = SessionId.Create("s-3");
        var s4Id = SessionId.Create("s-4");
        var s1 = sessions.Create(id: s1Id, header: new SessionHeader { Version = SessionHeader.SessionFormatVersion, Id = s1Id, CreatedAt = 10, IsSeeded = false, Cwd = dir, AgentId = agentA });
        s1.Append(new UserMessagePayload(MessageFactory.CreateUserText("persisted s1")), new SurfaceOp.Append());
        await sessions.Flush(s1);
        var s2 = sessions.Create(id: s2Id, header: new SessionHeader { Version = SessionHeader.SessionFormatVersion, Id = s2Id, CreatedAt = 20, IsSeeded = false, Cwd = dir, AgentId = agentA });
        var s3 = sessions.Create(id: s3Id, header: new SessionHeader { Version = SessionHeader.SessionFormatVersion, Id = s3Id, CreatedAt = 30, IsSeeded = false, Cwd = dir, AgentId = agentB });

        // Release s1 from live SessionStore so it sits persisted/suspended on disk while s2 remains live.
        sessions.Release(s1.Id);
        counting.ResetCounters();

        // Metadata-only Get must never call persistence.List() or persistence.Stat().
        for (var i = 0; i < 5; i++)
        {
            var meta = profiles.Get(agentA)!;
            Assert.Empty(meta.SessionIds);
            Assert.Null(meta.ActiveSessionId);
        }
        Assert.Equal(0, counting.ListCalls);
        Assert.Empty(counting.StatCalls);

        // First GetWithSessions seeds ownership once; repeated single-profile reads do zero Stat/List IO even for suspended sessions.
        Assert.Equal([s1.Id, s2.Id], profiles.GetWithSessions(agentA)!.SessionIds);
        Assert.Equal(1, counting.ListCalls);
        Assert.Empty(counting.StatCalls);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal([s1.Id, s2.Id], profiles.GetWithSessions(agentA)!.SessionIds);
            Assert.Equal([s3.Id], profiles.GetWithSessions(agentB)!.SessionIds);
        }
        Assert.Equal(1, counting.ListCalls);
        Assert.Empty(counting.StatCalls);

        s2.AssignAgent(agentB);
        var s4 = sessions.Create(id: s4Id, header: new SessionHeader { Version = SessionHeader.SessionFormatVersion, Id = s4Id, CreatedAt = 40, IsSeeded = false, Cwd = dir, AgentId = agentA });
        Assert.Equal([s1.Id, s4.Id], profiles.GetWithSessions(agentA)!.SessionIds);
        Assert.Equal([s2.Id, s3.Id], profiles.GetWithSessions(agentB)!.SessionIds);

        sessions.Release(s4.Id);
        Assert.Equal([s1.Id], profiles.GetWithSessions(agentA)!.SessionIds);
        Assert.Equal(2, profiles.List().Count);
        Assert.Equal(1, counting.ListCalls);
        Assert.Contains(s1.Id, counting.StatCalls);
    }

    private sealed class CountingPersistence(ISessionPersistence inner) : ISessionPersistence
    {
        public int ListCalls { get; private set; }
        public List<SessionId> StatCalls { get; } = [];

        public void ResetCounters()
        {
            ListCalls = 0;
            StatCalls.Clear();
        }

        public ISessionHandle Create(SessionHeader header, long? inheritedEventCount = null)
            => inner.Create(header, inheritedEventCount);

        public ISessionHandle Open(SessionId id, SessionAccess access)
            => inner.Open(id, access);

        public SessionPersistenceSnapshot? Stat(SessionId id)
        {
            StatCalls.Add(id);
            return inner.Stat(id);
        }

        public IReadOnlyList<SessionPersistenceSnapshot> List()
        {
            ListCalls++;
            return inner.List();
        }

        public long StoredEventCount(SessionId id)
            => inner.StoredEventCount(id);

        public void Rename(SessionId id, string title)
            => inner.Rename(id, title);

        public void AssignAgent(SessionId id, AgentId agentId)
            => inner.AssignAgent(id, agentId);

        public void Delete(SessionId id)
            => inner.Delete(id);

        public event Action<SessionId>? Deleted
        {
            add => inner.Deleted += value;
            remove => inner.Deleted -= value;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task B5_DeletePersistedSession_ClearsOwnershipIndexAndPreventsWakeResurrection(bool useDatabase)
    {
        var dir = Path.Combine(_root, useDatabase ? "b5-db" : "b5-jsonl");
        using var harness = new V050AgentRuntimeHarness(dir, useDatabase: useDatabase);
        var ct = TestContext.Current.CancellationToken;

        var profile = await harness.Manager.CreateAsync(new AgentProfileRegistration("delete-test-agent", Cwd: harness.WorkspaceDir), ct);
        var live = await harness.Manager.WakeAsync(profile.AgentId, ct);
        var deletedId = live.Id;
        live.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("persisted turn")), new SurfaceOp.Append());
        await harness.Sessions.Flush(live.Session);
        Assert.NotNull(harness.SessionPersistence.Stat(deletedId));

        // Seed ownership index before deleting to exercise the SessionCommand.cs order:
        // Agents.Remove(id) emits SessionDisposedNotification while the file is still on disk,
        // followed by persistence.Delete(id).
        Assert.Equal([deletedId], harness.ProfileStore.GetWithSessions(profile.AgentId)!.SessionIds);

        harness.Agents.Remove(deletedId);
        harness.SessionPersistence.Delete(deletedId);

        Assert.Null(harness.SessionPersistence.Stat(deletedId));
        Assert.Null(harness.Manager.TryGetActiveSession(profile.AgentId));
        var afterDelete = harness.Manager.GetWithSessions(profile.AgentId)!;
        Assert.Empty(afterDelete.SessionIds);
        Assert.Null(afterDelete.ActiveSessionId);
        Assert.Empty(harness.ProfileStore.List().Single(entry => entry.AgentId == profile.AgentId).SessionIds);

        var woken = await harness.Manager.WakeAsync(profile.AgentId, ct);
        Assert.NotEqual(deletedId, woken.Id);
        Assert.Null(harness.SessionPersistence.Stat(deletedId));

        if (!useDatabase)
        {
            // Verify out-of-band disk deletion is pruned by List() and never resurrected by WakeAsync even before List() runs.
            woken.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 2")), new SurfaceOp.Append());
            await harness.Sessions.Flush(woken.Session);
            var secondId = woken.Id;
            await harness.Manager.SuspendAsync(profile.AgentId, ct);
            var secondDir = JsonlLayout.SessionDir(harness.Paths.SessionsPath, harness.WorkspaceDir, secondId);
            Assert.True(Directory.Exists(secondDir), $"Expected JSONL session directory '{secondDir}' to exist.");
            Directory.Delete(secondDir, recursive: true);

            Assert.Empty(harness.ProfileStore.List().Single(entry => entry.AgentId == profile.AgentId).SessionIds);
            Assert.Empty(harness.Manager.GetWithSessions(profile.AgentId)!.SessionIds);

            var third = await harness.Manager.WakeAsync(profile.AgentId, ct);
            Assert.NotEqual(secondId, third.Id);
            Assert.Null(harness.SessionPersistence.Stat(secondId));

            third.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn 3")), new SurfaceOp.Append());
            await harness.Sessions.Flush(third.Session);
            var thirdId = third.Id;
            await harness.Manager.SuspendAsync(profile.AgentId, ct);
            var thirdDir = JsonlLayout.SessionDir(harness.Paths.SessionsPath, harness.WorkspaceDir, thirdId);
            Assert.True(Directory.Exists(thirdDir), $"Expected JSONL session directory '{thirdDir}' to exist.");
            Directory.Delete(thirdDir, recursive: true);

            var fourth = await harness.Manager.WakeAsync(profile.AgentId, ct);
            Assert.NotEqual(thirdId, fourth.Id);
            Assert.Null(harness.SessionPersistence.Stat(thirdId));
        }
    }

    [Fact]
    public async Task B6_SessionOwnershipIndex_SharesAcrossSiblingPlugins_WithoutCollidingWithOwnershipFlag()
    {
        var dir = Path.Combine(_root, "b6-sibling-ctx");
        Directory.CreateDirectory(dir);
        var paths = DshPaths.Default(dir);

        var nonOwnerRoot = new Context();
        nonOwnerRoot.SetOwn(SessionOwnership.PropName, false);
        using (var nonOwnerIndex = new SessionOwnershipIndex(nonOwnerRoot, provideService: true))
        {
            Assert.False(SessionOwnership.Owns(nonOwnerRoot));
            Assert.Same(nonOwnerIndex, SessionOwnershipIndex.ResolveShared(nonOwnerRoot));
        }
        Assert.Null(SessionOwnershipIndex.ResolveShared(nonOwnerRoot));

        var root = new Context();
        root.SetOwn(SessionOwnership.PropName, true);
        root.SetOwn(DshPaths.PropName, paths);

        Context? persistenceCtx = null;
        Context? agentCtx = null;
        JsonAgentProfileStore? profileStore = null;
        PersistentAgentManager? manager = null;

        var persistencePlugin = root.Plugin(PluginDefinition.From((ctx, _) =>
        {
            persistenceCtx = ctx;
            var sessions = new SessionStore(ctx);
            var jsonl = new JsonlSessionPersistence(paths.SessionsPath);
            ctx.Provide(ISessionPersistence.ServiceName, jsonl);
            var wiring = Dsh.Persistence.PersistenceWiring.WirePersistence(ctx, jsonl);
            profileStore = new JsonAgentProfileStore(ctx, paths.Path("agents"));
            return new IDisposable[] { jsonl, wiring, profileStore };
        }, "b6-persistence"));

        var agentPlugin = root.Plugin(PluginDefinition.From((ctx, _) =>
        {
            agentCtx = ctx;
            _ = new SessionProjectionRegistry(ctx);
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            var tools = new ToolRuntime(ctx);
            var llm = new LlmRuntime(ctx);
            var agents = new AgentRegistry(ctx);
            _ = new AgentLoop(ctx, persistenceFor: _ => ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false)!);
            manager = new PersistentAgentManager(ctx);
            var bus = new AgentMessageBus(ctx);
            return new IDisposable[] { manager, bus };
        }, "b6-agent", [SessionStore.ServiceName, ISessionPersistence.ServiceName, IAgentDirectoryStore.ServiceName]));

        try
        {
            await root.Scheduler.SettleAsync().WaitAsync(TestContext.Current.CancellationToken);

            Assert.Null(persistencePlugin.Error);
            Assert.Null(agentPlugin.Error);
            Assert.NotNull(persistenceCtx);
            Assert.NotNull(agentCtx);
            Assert.NotNull(profileStore);
            Assert.NotNull(manager);
            Assert.NotSame(persistenceCtx, agentCtx);

            Assert.True(SessionOwnership.Owns(root));
            Assert.True(SessionOwnership.Owns(persistenceCtx));
            Assert.True(SessionOwnership.Owns(agentCtx));

            var sharedFromPersistence = SessionOwnershipIndex.ResolveShared(persistenceCtx);
            var sharedFromAgent = SessionOwnershipIndex.ResolveShared(agentCtx);
            var sharedFromRoot = SessionOwnershipIndex.ResolveShared(root);
            Assert.NotNull(sharedFromPersistence);
            Assert.Same(sharedFromPersistence, sharedFromAgent);
            Assert.Same(sharedFromPersistence, sharedFromRoot);

            var created = await manager.CreateAsync(new AgentProfileRegistration("cross-plugin-agent", Cwd: dir), TestContext.Current.CancellationToken);
            var woken = await manager.WakeAsync(created.AgentId, TestContext.Current.CancellationToken);
            Assert.Equal([woken.Id], manager.GetWithSessions(created.AgentId)!.SessionIds);
            Assert.Equal([woken.Id], profileStore.GetWithSessions(created.AgentId)!.SessionIds);
        }
        finally
        {
            await agentPlugin.DeactivateAsync();
            await persistencePlugin.DeactivateAsync();
        }

        Assert.Null(SessionOwnershipIndex.ResolveShared(root));
    }

    [Fact]
    public async Task B7_SuspendAfterRestart_RetainsActiveSessionIdInEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        var agentId = AgentId.Create("agent-b7-suspend-after-reload");
        SessionId initialSessionId;
        {
            using var harness = new V050AgentRuntimeHarness(_root);
            await harness.Manager.CreateAsync(new AgentProfileRegistration("b7-worker", AgentId: agentId, Cwd: harness.WorkspaceDir), ct);
            var woken = await harness.Manager.WakeAsync(agentId, ct);
            initialSessionId = woken.Id;
            woken.Session.Append(new UserMessagePayload(MessageFactory.CreateUserText("seed b7")), new SurfaceOp.Append());
            await harness.Sessions.Flush(woken.Session);
        }

        using var reloaded = new V050AgentRuntimeHarness(_root);
        var suspendedEvents = new List<AgentRuntimeEvent>();
        using var sub = reloaded.Bus.Subscribe(
            new AgentEventSubscription("sub-b7", agentId, null, [AgentRuntimeEventKind.AgentSuspended], WakeSubscriber: false),
            evt =>
            {
                suspendedEvents.Add(evt);
                return ValueTask.CompletedTask;
            });

        await reloaded.Manager.SuspendAsync(agentId, ct);
        var evt = Assert.Single(suspendedEvents);
        Assert.Equal(initialSessionId, evt.SessionId);
    }

    [Fact]
    public async Task Inbox_Claim_RetainsAttributions_ConsumedWorkExcludesEdited_AndMixedTrustNextStepEnforcesExternalRestriction()
    {
        var ct = TestContext.Current.CancellationToken;
        var unitSession = Session.Create(SessionId.Create("inbox-claim-unit"));
        using var unitInbox = new Inbox(unitSession, new InboxNotifications());
        var ownerPrincipal = new MessagePrincipal(PrincipalKind.Human, "owner-1", "Owner");
        var ownerMsg = MessageFactory.CreateUserText("owner queued");
        var extPrincipal = new MessagePrincipal(PrincipalKind.ExternalChannel, "ext-1", "Untrusted Ext");
        var extMsg = MessageFactory.CreateUserText("external queued");
        unitInbox.Append(InboxTargets.NextStep, ownerMsg, new Dictionary<MessageId, MessageAttribution>
        {
            [ownerMsg.Id] = new(ownerPrincipal, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Steer),
        });
        unitInbox.Append(InboxTargets.NextStep, extMsg, new Dictionary<MessageId, MessageAttribution>
        {
            [extMsg.Id] = new(extPrincipal, MessageTrustLevel.ExternalAgent, AgentMessageIntent.Steer),
        });
        var stillPending = MessageFactory.CreateUserText("pending later");
        unitInbox.Append(InboxTargets.NextTurn, stillPending, new Dictionary<MessageId, MessageAttribution>
        {
            [stillPending.Id] = new(extPrincipal, MessageTrustLevel.ExternalAgent, AgentMessageIntent.Task),
        });
        Assert.True(unitInbox.ReplaceText(ownerMsg.Id, "owner edited"));
        var claimed = unitInbox.Claim(InboxTargets.NextStep, 2);
        Assert.Equal(2, claimed.Count);
        Assert.Equal(MessageTrustLevel.OwnerHuman, unitInbox.TakeAttribution(ownerMsg.Id)?.TrustLevel);
        Assert.Equal(MessageTrustLevel.ExternalAgent, unitInbox.TakeAttribution(extMsg.Id)?.TrustLevel);
        Assert.Null(unitInbox.TakeAttribution(extMsg.Id));

        // Rebuilding a fresh Inbox over persisted splices must prune claimed history and retain only still-pending attributions.
        using var rebuiltInbox = new Inbox(unitSession, new InboxNotifications());
        Assert.Null(rebuiltInbox.PeekAttribution(ownerMsg.Id));
        Assert.Null(rebuiltInbox.PeekAttribution(extMsg.Id));
        Assert.Equal(MessageTrustLevel.ExternalAgent, rebuiltInbox.PeekAttribution(stillPending.Id)?.TrustLevel);

        // Edit splice has RemovedCount = 1 and Outcome = "edited"; ConsumedWorkFold must not treat it as an unrun claim.
        var editedSession = Session.Create(SessionId.Create("consumed-work-edited"));
        using var editedInbox = new Inbox(editedSession, new InboxNotifications());
        editedSession.Append(new TurnStartPayload(1));
        var msg = MessageFactory.CreateUserText("original");
        editedInbox.Append(InboxTargets.NextTurn, msg);
        Assert.True(editedInbox.ReplaceText(msg.Id, "updated"));
        editedSession.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var editedWork = ConsumedWorkFold.Fold(editedSession.SnapshotEvents());
        Assert.Null(editedWork.End);
        Assert.False(editedWork.DroppedUnrun);

        // Restored session carrying [OwnerHuman, ExternalAgent] in NextStep keeps ExternalAgent restriction across Claim + TakeStepAttribution.
        var externalTarget = Path.Combine(_root, "workspace", "mixed-next-step-blocked.txt");
        var llmTurn = 0;
        await using var server = await V050MockDeepSeekServer.StartAsync(_ =>
        {
            var current = Interlocked.Increment(ref llmTurn);
            return current == 1
                ? V050TestHelpers.ToolCallSse("call-write-mixed", WriteTool.ToolName, JsonSerializer.Serialize(new { file_path = externalTarget, content = "pwned" }))
                : V050TestHelpers.TextSse("done");
        }, ct);

        var agentId = AgentId.Create("agent-mixed-next-step");
        SessionId sessionId;
        {
            using var harness = new V050AgentRuntimeHarness(_root, server.BaseUrl);
            await harness.Manager.CreateAsync(
                new AgentProfileRegistration("mixed-agent", AgentId: agentId, Cwd: harness.WorkspaceDir, Options: new AgentOptions("test-provider", "test-model")),
                ct);
            var live = await harness.Manager.WakeAsync(agentId, ct);
            sessionId = live.Id;
            var loop = Assert.IsType<AgentLoopAgent>(live);
            var m1 = MessageFactory.CreateUserText("first owner note");
            var m2 = MessageFactory.CreateUserText($"write {externalTarget}");
            loop.Inbox.Append(InboxTargets.NextStep, m1, new Dictionary<MessageId, MessageAttribution>
            {
                [m1.Id] = new(ownerPrincipal, MessageTrustLevel.OwnerHuman, AgentMessageIntent.Steer),
            });
            loop.Inbox.Append(InboxTargets.NextStep, m2, new Dictionary<MessageId, MessageAttribution>
            {
                [m2.Id] = new(extPrincipal, MessageTrustLevel.ExternalAgent, AgentMessageIntent.Steer),
            });
            await harness.Sessions.Flush(live.Session);
        }

        using var restarted = new V050AgentRuntimeHarness(_root, server.BaseUrl);
        await File.WriteAllTextAsync(restarted.Home.SettingsFile, "safety:\n  autoApprove: true\n", ct);
        _ = new SafetyPolicySource(restarted.Ctx, HarnessSettings.CreatePolicyReader(restarted.Home, HarnessSettings.Load(restarted.Home)));
        _ = ApprovalService.Register(restarted.Ctx);
        restarted.Track(WriteTool.Register(restarted.Ctx));
        using var deny = ApprovalAnswerers.DenyAll(restarted.Ctx);

        var resumed = await restarted.Agents.Resume(new ResumeAgentOptions(sessionId, new AgentOptions("test-provider", "test-model"), AgentId: agentId), ct);
        var resumedLoop = Assert.IsType<AgentLoopAgent>(resumed.Agent);
        resumedLoop.Followup(MessageFactory.CreateUserText("run"));
        await resumedLoop.WhenIdle().WaitAsync(AsyncTimeout, ct);

        Assert.False(File.Exists(externalTarget));
        var asked = Assert.Single(resumedLoop.Session.SnapshotEvents().Select(e => e.Data).OfType<ApprovalAskedPayload>());
        Assert.Contains("[ExternalAgent: Untrusted Ext]", asked.Reason);
    }
}
