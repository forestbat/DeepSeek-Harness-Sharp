using Dsh.Core;
using Dsh.RemoteHost;

namespace Dsh.Host;

/** Starts and controls harness, terminal-mode and ACP-mode agents. */
internal sealed class HarnessRemoteAgentBackend(
    HarnessRemoteRuntime runtime,
    IRemoteSessionBackend session,
    HostPtySessions ptys,
    ExternalAgentSessions agents) : IRemoteAgentBackend
{
    public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken)
        => ExternalAgentSessions.CatalogAsync(cancellationToken);

    public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
        => StartAgentForClientAsync(request, clientName: null, cancellationToken);

    public async Task<RemoteSessionSummary> StartAgentForClientAsync(RemoteAgentStartRequest request, string? clientName, CancellationToken cancellationToken)
    {
        if (request.AgentKind != HostAgentKinds.Dsharp)
            return await agents.StartAsync(request, cancellationToken).ConfigureAwait(false);
        var directory = await ExternalAgentSessions.PrepareDirectoryAsync(request.ProjectPath, request.Worktree, cancellationToken).ConfigureAwait(false);
        var hasOptions = request.DelegationDepth is not null;
        var created = hasOptions && session is IRemoteSessionOptionsBackend optionsBackend
            ? await optionsBackend.CreateSessionForClientAsync(
                new RemoteSessionCreateRequest(directory, request.Route, request.Provider, request.DelegationDepth),
                clientName,
                cancellationToken).ConfigureAwait(false)
            : await session.CreateSessionForClientAsync(directory, request.Route, request.Provider, clientName, cancellationToken).ConfigureAwait(false);
        if (request.InitialPrompt is { } prompt)
            await session.SendMessageForClientAsync(created.Id, prompt, [], attribution: null, clientName, cancellationToken).ConfigureAwait(false);
        return runtime.Sessions.Get(created.Id) ?? throw new InvalidOperationException($"session {created.Id} was not registered");
    }

    public Task PromptAgentAsync(string sessionId, string text, MessageAttribution? attribution, CancellationToken cancellationToken)
        => PromptAgentForClientAsync(sessionId, text, attribution, clientName: null, messageId: null, cancellationToken);

    public Task PromptAgentAsync(string sessionId, string text, MessageAttribution? attribution, string? messageId, CancellationToken cancellationToken)
        => PromptAgentForClientAsync(sessionId, text, attribution, clientName: null, messageId, cancellationToken);

    public Task PromptAgentForClientAsync(string sessionId, string text, MessageAttribution? attribution, string? clientName, CancellationToken cancellationToken)
        => PromptAgentForClientAsync(sessionId, text, attribution, clientName, messageId: null, cancellationToken);

    public Task PromptAgentForClientAsync(string sessionId, string text, MessageAttribution? attribution, string? clientName, string? messageId, CancellationToken cancellationToken)
    {
        if (agents.IsAcp(sessionId))
        {
            agents.Prompt(sessionId, text, attribution, messageId);
            return Task.CompletedTask;
        }
        return KindOf(sessionId) == HostSessionKinds.Harness
            ? session.SendMessageForClientAsync(sessionId, text, [], attribution, clientName, messageId, cancellationToken)
            : throw new InvalidOperationException($"session {sessionId} takes input through its terminal (host.pty.write)");
    }

    public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken)
        => KindOf(sessionId) switch
        {
            HostSessionKinds.Harness => session.InterruptAsync(sessionId, cancellationToken),
            HostSessionKinds.Acp => agents.CancelAsync(sessionId, cancellationToken),
            _ => throw new InvalidOperationException($"session {sessionId} is cancelled through its terminal (host.pty.write)"),
        };

    /** Releasing a harness handle ends its agent; terminal/external sessions end their process. */
    public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken)
    {
        switch (KindOf(sessionId))
        {
            case HostSessionKinds.Harness:
                runtime.Release(sessionId);
                return Task.CompletedTask;
            case HostSessionKinds.Terminal:
                return ptys.StopAsync(sessionId, cancellationToken);
            default:
                return agents.StopAsync(sessionId, cancellationToken);
        }
    }

    public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken)
        => ResumeAgentForClientAsync(sessionId, clientName: null, cancellationToken);

    public async Task<RemoteSessionSummary> ResumeAgentForClientAsync(string sessionId, string? clientName, CancellationToken cancellationToken)
    {
        // 登记表里只有宿主自己开过的会话: 没登记过的按 harness 会话从存储里续 —— 它可能是别的进程
        // 或上一个宿主留下的, 而"续一个已落盘的会话"正是客户端要的能力。
        if (RegisteredKind(sessionId) is { } kind && kind != HostSessionKinds.Harness)
            return await agents.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await session.ResumeSessionForClientAsync(sessionId, null, null, clientName, cancellationToken).ConfigureAwait(false);
        return runtime.Sessions.Get(sessionId) ?? throw new InvalidOperationException($"session {sessionId} was not registered");
    }

    /** 登记表里的类型; 没登记过返回 null(调用方据此决定"当作 harness 会话续"还是"报错")。 */
    private string? RegisteredKind(string sessionId) => runtime.Sessions.Get(sessionId)?.Kind;

    private string KindOf(string sessionId)
        => runtime.Sessions.Get(sessionId)?.Kind ?? throw new InvalidOperationException($"unknown session: {sessionId}");
}
