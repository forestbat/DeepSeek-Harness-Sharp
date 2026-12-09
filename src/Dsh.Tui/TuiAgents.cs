using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Tui;

/**
 * 窗格从哪拿会话: 本进程的 `AgentRegistry`(自己就是 harness), 还是 host 的远端会话。
 *
 * TUI 变成真正的 UI 之后只剩后者; 前者留给"本进程就是会话拥有者"的形态(截图、捕获计划、
 * 以及在没有 host 的环境里单独跑 `dsharp tui` 做本地调试)。
 */
public interface ITuiAgents
{
    Task<IAgent> CreateAsync(string cwd, AgentOptions options, CancellationToken cancellationToken);

    Task<IAgent> ResumeAsync(SessionId sessionId, AgentOptions options, CancellationToken cancellationToken);

    IAgent? Get(SessionId sessionId);

    IReadOnlyList<IAgent> List();
}

/** 本进程就是 harness: 直接走 `AgentRegistry`。 */
public sealed class LocalTuiAgents(AgentRegistry registry) : ITuiAgents
{
    public async Task<IAgent> CreateAsync(string cwd, AgentOptions options, CancellationToken cancellationToken)
    {
        var handle = await registry.Create(new CreateAgentOptions(SessionId.Create($"session-{Guid.NewGuid()}"), cwd, options));
        return handle.Agent;
    }

    public async Task<IAgent> ResumeAsync(SessionId sessionId, AgentOptions options, CancellationToken cancellationToken)
    {
        if (registry.Get(sessionId) is { } live)
            return live;
        var handle = await registry.Resume(new ResumeAgentOptions(sessionId, options));
        return handle.Agent;
    }

    public IAgent? Get(SessionId sessionId) => registry.Get(sessionId);

    public IReadOnlyList<IAgent> List() => registry.List();
}

/** 会话在 host 里: 建/续/列都走 RPC, 每条会话在本进程有一个 `RemoteAgent` 替身。 */
public sealed class RemoteTuiAgents(IWorkspaceHost host, Context ctx) : ITuiAgents, IDisposable
{
    private readonly Dictionary<SessionId, RemoteAgent> _open = [];
    private readonly Lock _gate = new();

    public async Task<IAgent> CreateAsync(string cwd, AgentOptions options, CancellationToken cancellationToken)
    {
        var summary = await host.Agent.StartAgentAsync(
            new RemoteAgentStartRequest(HostAgentKinds.Dsharp, cwd), cancellationToken).ConfigureAwait(false);
        return await OpenAsync(summary.SessionId, options, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IAgent> ResumeAsync(SessionId sessionId, AgentOptions options, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_open.TryGetValue(sessionId, out var existing))
                return existing;
        }
        await host.Agent.ResumeAgentAsync(sessionId.Value, cancellationToken).ConfigureAwait(false);
        return await OpenAsync(sessionId.Value, options, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IAgent> OpenAsync(string sessionId, AgentOptions options, CancellationToken cancellationToken)
    {
        var agent = await RemoteAgent.OpenAsync(ctx, host, sessionId, options, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _open[agent.Id] = agent;
        }
        return agent;
    }

    public IAgent? Get(SessionId sessionId)
    {
        lock (_gate)
            return _open.GetValueOrDefault(sessionId);
    }

    public IReadOnlyList<IAgent> List()
    {
        lock (_gate)
            return [.. _open.Values];
    }

    public void Dispose()
    {
        RemoteAgent[] open;
        lock (_gate)
        {
            open = [.. _open.Values];
            _open.Clear();
        }
        foreach (var agent in open)
            agent.Dispose();
    }
}



