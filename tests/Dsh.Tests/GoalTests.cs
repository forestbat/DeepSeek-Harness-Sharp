using Dsh.Runtime;
using Dsh.Core;
using Dsh.Goal;
using Dsh.Llm;
using Dsh.Agent;

namespace Dsh.Tests;

public class GoalTests
{
    private sealed class Harness : IDisposable
    {
        public Context Ctx { get; } = new();
        public AgentRegistry Agents { get; }
        public SessionProjectionRegistry Projections { get; }

        public Harness()
        {
            Agents = new AgentRegistry(Ctx);
            Projections = new SessionProjectionRegistry(Ctx);
            _ = new GoalService(Ctx);
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public void GoalService_Creates_Reads_And_Completes_Goal()
    {
        using var harness = new Harness();
        var agent = new TestAgent(harness.Ctx, status: AgentStatus.Running);
        harness.Agents.Register(agent);
        var goals = harness.Ctx.Get<GoalService>(GoalService.ServiceName)!;

        var created = goals.Create(agent, new CreateGoalRequest("Build the release"));
        Assert.Equal(GoalPhase.Active, created.Phase);
        Assert.Equal(1, created.Revision);
        Assert.Equal("Build the release", created.Objective);

        var read = goals.Get(agent);
        Assert.NotNull(read);
        Assert.Equal(created.Id, read!.Id);

        var completed = goals.Complete(agent, new GoalRef(created.Id, created.Revision));
        Assert.Equal(GoalPhase.Complete, completed.Phase);
        Assert.Equal(2, completed.Revision);
        Assert.Equal(GoalPhase.Complete, goals.Get(agent)!.Phase);
    }
}
