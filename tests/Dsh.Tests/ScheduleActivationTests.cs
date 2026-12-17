using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Schedule;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests;

public sealed class ScheduleActivationTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 15, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan TurnDeadline = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivatedAfterAgentRegistration_DeliversExistingAndNewReminders(bool existingReminder)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        _ = new SessionProjectionRegistry(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var handle = await agents.Create(new CreateAgentOptions(), TestContext.Current.CancellationToken);
        using var ownership = handle.Dispose;
        var time = new FakeTimeProvider(Start);
        var timing = new ScheduleTiming.After(30);
        var record = new ScheduleRecord("schedule-before-activation", "check", "check the build", ScheduleRules.Resolve(timing, Start));
        if (existingReminder)
        {
            handle.Agent.Session.Append(new ScheduleChangePayload(new ScheduleChange(ScheduleOperation.Create, record)));
            time.Advance(TimeSpan.FromMinutes(1));
        }

        using var schedules = new ScheduleService(ctx, time);
        if (!existingReminder)
            record = schedules.Create(handle.Agent, record.Title, record.Prompt, timing);
        time.Advance(TimeSpan.FromSeconds(30));
        await handle.Agent.WhenIdle().WaitAsync(TurnDeadline, TestContext.Current.CancellationToken);

        var reminder = Assert.Single(handle.Agent.Session.SnapshotEvents().Select(item => item.Data).OfType<UserMessagePayload>(),
            payload => payload.Message.Source is PluginMessageSource { Plugin: ScheduleService.MessagePlugin });
        Assert.Contains(record.Id, Assert.Single(reminder.Message.Content.OfType<TextBlock>()).Text);
        Assert.Empty(schedules.List(handle.Agent));
        var dispatch = Assert.Single(handle.Agent.Session.SnapshotEvents().Select(item => item.Data).OfType<ScheduleChangePayload>(),
            payload => payload.Change.Operation == ScheduleOperation.Dispatch);
        Assert.Equal(record.Id, dispatch.Change.Id);
        Assert.Equal(record.Rule.ScheduledAt, dispatch.Change.OccurrenceAt);
    }

    [Fact]
    public async Task DisposedDuringActivation_IsNotRearmedFromRegistrySnapshot()
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        _ = new SessionProjectionRegistry(ctx);
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        var first = await agents.Create(new CreateAgentOptions(), TestContext.Current.CancellationToken);
        using var firstOwnership = first.Dispose;
        var second = await agents.Create(new CreateAgentOptions(), TestContext.Current.CancellationToken);
        using var secondOwnership = second.Dispose;
        foreach (var handle in new[] { first, second })
            handle.Agent.Session.Append(new ScheduleChangePayload(new ScheduleChange(ScheduleOperation.Create,
                new ScheduleRecord($"schedule-{handle.Agent.Id.Value}", "check", "check the build", new ScheduleRule(ScheduleKind.At, Start)))));
        var unsubscribe = ctx.On<AgentInboxInsertedNotification>(notification =>
        {
            if (ReferenceEquals(notification.Agent, first.Agent))
                second.Dispose.Dispose();
        }, new EventOptions { Global = true });
        try
        {
            using var schedules = new ScheduleService(ctx, new FakeTimeProvider(Start.AddMinutes(1)));
            await first.Agent.WhenIdle().WaitAsync(TurnDeadline, TestContext.Current.CancellationToken);
            await second.Agent.WhenIdle().WaitAsync(TurnDeadline, TestContext.Current.CancellationToken);

            Assert.Null(agents.Get(second.Agent.Id));
            Assert.Single(first.Agent.Session.SnapshotEvents(), item => item.Data is UserMessagePayload);
            Assert.DoesNotContain(second.Agent.Session.SnapshotEvents(), item => item.Data is UserMessagePayload
                or ScheduleChangePayload { Change.Operation: ScheduleOperation.Dispatch });
            Assert.Single(ScheduleLedger.Of(second.Agent.Session).Active);
        }
        finally
        {
            unsubscribe();
        }
    }

    [Fact]
    public async Task N3_ScheduleWakeIndex_CrossInstanceWrites_ReloadWithoutStaleStamp()
    {
        var tempDir = TempTree.CreateDirectory("schedule-wake-n3");
        try
        {
            var indexPath = Path.Combine(tempDir, "wake-index.json");
            var idxA = new ScheduleWakeIndex(indexPath);
            var idxB = new ScheduleWakeIndex(indexPath);

            const int writesPerInstance = 10;
            using var barrier = new Barrier(2);
            var taskA = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < writesPerInstance; i++)
                {
                    idxA.Upsert(new ScheduleWakeEntry(
                        AgentId.Create($"sched-a-{i}"),
                        SessionId.Create($"sess-a-{i}"),
                        1000 + i));
                }
            }, TestContext.Current.CancellationToken);

            var taskB = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (var i = 0; i < writesPerInstance; i++)
                {
                    idxB.Upsert(new ScheduleWakeEntry(
                        AgentId.Create($"sched-b-{i}"),
                        SessionId.Create($"sess-b-{i}"),
                        2000 + i));
                }
            }, TestContext.Current.CancellationToken);

            await Task.WhenAll(taskA, taskB);
            idxA.Flush();
            idxB.Flush();

            Assert.Equal(writesPerInstance * 2, idxA.List().Count);
            Assert.Equal(writesPerInstance * 2, idxB.List().Count);
            Assert.NotNull(idxA.Get(AgentId.Create("sched-b-0"), SessionId.Create("sess-b-0")));
            Assert.NotNull(idxB.Get(AgentId.Create("sched-a-0"), SessionId.Create("sess-a-0")));
        }
        finally
        {
            TempTree.Delete(tempDir);
        }
    }

    [Fact]
    public async Task Q7_ScheduleService_PersistedWakeIndex_RescansCrossProcessEntryWithinMaxInterval()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), ScheduleWakeIndex.MaxRescanInterval);

        var tempDir = TempTree.CreateDirectory("schedule-wake-q7");
        try
        {
            var sessionsDir = Path.Combine(tempDir, "sessions");
            var indexPath = Path.Combine(tempDir, "wake-index.json");
            var ct = TestContext.Current.CancellationToken;
            var time = new FakeTimeProvider(Start);

            var ctx = new Context();
            var sessions = new SessionStore(ctx);
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            _ = new ToolRuntime(ctx);
            _ = new LlmRuntime(ctx);
            _ = new SessionProjectionRegistry(ctx);
            using var persistence = new JsonlSessionPersistence(sessionsDir);
            ctx.Provide(ISessionPersistence.ServiceName, persistence);
            using var wired = PersistenceWiring.WirePersistence(ctx, persistence);
            var agents = new AgentRegistry(ctx);
            _ = new AgentLoop(ctx, persistenceFor: _ => persistence);

            var handle = await agents.Create(new CreateAgentOptions(), ct);
            var sessionId = handle.Agent.Id;
            var agentId = handle.Agent.AgentId;
            var dueAt = Start.AddSeconds(10);
            handle.Agent.Session.Append(new ScheduleChangePayload(new ScheduleChange(
                ScheduleOperation.Create,
                new ScheduleRecord("sched-cross-proc", "rescan", "cross process reminder", new ScheduleRule(ScheduleKind.At, dueAt)))));
            await sessions.Flush(handle.Agent.Session);
            handle.Dispose.Dispose();
            Assert.Null(agents.Get(sessionId));

            // Start ScheduleService while the persisted wake-index file is still absent/empty.
            using var schedules = new ScheduleService(ctx, time, indexPath);
            Assert.True(schedules.WakeIndex.IsPersisted);
            Assert.Empty(schedules.WakeIndex.List());

            // Simulate a sibling process writing a due wake entry externally and coalescing to disk on dispose.
            using (var externalWriter = new ScheduleWakeIndex(indexPath))
                externalWriter.Upsert(new ScheduleWakeEntry(agentId, sessionId, dueAt.ToUnixTimeMilliseconds()));

            time.Advance(ScheduleWakeIndex.MaxRescanInterval);

            var deadline = DateTimeOffset.UtcNow + TurnDeadline;
            IAgent? woken = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                woken = agents.Get(sessionId);
                if (woken is not null && woken.Session.SnapshotEvents().Any(e => e.Data is UserMessagePayload))
                    break;
                await Task.Delay(20, ct);
            }

            Assert.NotNull(woken);
            await woken.WhenIdle().WaitAsync(TurnDeadline, ct);
            var reminder = Assert.Single(
                woken.Session.SnapshotEvents().Select(e => e.Data).OfType<UserMessagePayload>(),
                payload => payload.Message.Source is PluginMessageSource { Plugin: ScheduleService.MessagePlugin });
            Assert.Contains("cross process reminder", string.Concat(reminder.Message.Content.OfType<TextBlock>().Select(b => b.Text)));
        }
        finally
        {
            TempTree.Delete(tempDir);
        }
    }

    [Fact]
    public void ScheduleWakeIndex_CoalescesDirtyMutationsIntoSingleFlush()
    {
        var tempDir = TempTree.CreateDirectory("schedule-wake-coalesce");
        try
        {
            var indexPath = Path.Combine(tempDir, "wake-index.json");
            var time = new FakeTimeProvider(Start);
            using var index = new ScheduleWakeIndex(indexPath, time);

            index.Upsert(new ScheduleWakeEntry(AgentId.Create("a1"), SessionId.Create("s1"), 1000));
            index.Upsert(new ScheduleWakeEntry(AgentId.Create("a2"), SessionId.Create("s2"), 2000));
            Assert.False(File.Exists(indexPath));
            Assert.Equal(2, index.List().Count);

            time.Advance(TimeSpan.FromMilliseconds(50));
            Assert.True(File.Exists(indexPath));
            var reloaded = new ScheduleWakeIndex(indexPath);
            Assert.Equal(2, reloaded.List().Count);
        }
        finally
        {
            TempTree.Delete(tempDir);
        }
    }
}
