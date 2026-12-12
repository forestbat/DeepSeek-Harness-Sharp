using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Sdk;

namespace Dsh.Host;

/** Commands, persisted session mutations and subagent inspection. */
internal sealed class HarnessRemoteSessionEditingBackend(HarnessRemoteRuntime runtime, IRemoteAgentBackend agents, HostPtySessions ptys) : IRemoteSessionEditingBackend
{
    public async Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken)
    {
        var commands = runtime.App.Ctx.Get<CommandsService>(CommandsService.ServiceName, false);
        var execution = commands is null ? null : await commands.Execute(runtime.Require(sessionId), line).ConfigureAwait(false);
        if (execution?.Result is CommandResult.Success result)
        {
            RegisterForkedSession(result.Text);
            return new(true, result.Text, result.FollowupPrompt, true);
        }
        return execution?.Result switch
        {
            CommandResult.Error error => new(true, error.Text, error.FollowupPrompt, false),
            _ => new(false, null, null, false),
        };
    }

    private void RegisterForkedSession(string? output)
    {
        if (output is not { Length: > 0 })
            return;
        const string marker = "forked -> ";
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return;
        var rest = output[(start + marker.Length)..];
        var end = rest.IndexOfAny([':', ' ', '\n']);
        var forkedId = end < 0 ? rest : rest[..end];
        if (forkedId.Length == 0 || runtime.Persistence?.Stat(SessionId.Create(forkedId))?.Header is not { } header)
            return;
        runtime.Sessions.Register(new RemoteSessionSummary(
            header.Id.Value, header.Cwd ?? "", HostSessionStatuses.Exited, header.CreatedAt, header.Title, null, header.CreatedAt));
    }

    public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var commands = runtime.App.Ctx.Get<CommandsService>(CommandsService.ServiceName, false)?.List(runtime.Require(sessionId)) ?? [];
        return Task.FromResult<IReadOnlyList<RemoteCommandDescriptor>>([.. commands.Select(command => new RemoteCommandDescriptor(command.Name, command.Description))]);
    }

    public Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        var persistence = runtime.Persistence ?? throw new InvalidOperationException("session persistence is unavailable");
        // 空会话默认不落盘, 但改名是用户明确动作: 先把只含头的日志建出来, 标题才能持久化。
        var header = runtime.Store.Get(id)?.Header ?? persistence.Stat(id)?.Header;
        if (header is not null)
            persistence.RenameSession(header with { Title = title }, title);
        if (runtime.Store.Get(id) is { } session)
            session.Rename(title);
        runtime.Sessions.SetTitle(sessionId, title);
        return Task.CompletedTask;
    }

    /**
     * 会话整条消失: 先结束它的进程, 再删日志与登记。
     * 终端类会话的 PTY 由 daemon 持有, 删除时要连启动记录一起丢掉 —— 只删登记的话, 它还能被重新列出来或按记录复活。
     */
    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken)
    {
        switch (runtime.Sessions.Get(sessionId)?.Kind)
        {
            case HostSessionKinds.Terminal:
            case HostSessionKinds.External:
                await ptys.DeleteAsync(sessionId, cancellationToken).ConfigureAwait(false);
                break;
            case not null:
                await agents.StopAgentAsync(sessionId, cancellationToken).ConfigureAwait(false);
                break;
        }
        (runtime.Persistence ?? throw new InvalidOperationException("session persistence is unavailable")).Delete(SessionId.Create(sessionId));
        runtime.Sessions.Remove(sessionId);
    }

    public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<ApprovalPolicy>(policy, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"unknown approval policy: {policy}", nameof(policy));
        var approvals = runtime.App.Ctx.Get<ApprovalService>(ApprovalService.ServiceName)
            ?? throw new InvalidOperationException("approval service is unavailable");
        approvals.SetPolicy(runtime.Require(sessionId), parsed);
        return Task.CompletedTask;
    }

    /**
     * 会话整段的用户消息时间线: 活会话扫内存, 非活会话读日志。
     * 客户端要用它在"还没渲染多少历史"的时候就把时间轴画满, 因此这里不能依赖客户端已拿到多少事件。
     */
    public Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        IReadOnlyList<SessionTimeline.Entry> entries;
        if (runtime.Store.Get(id) is { } live)
        {
            entries = SessionTimeline.UserMessages(live);
        }
        else
        {
            var persistence = runtime.Persistence
                ?? throw new InvalidOperationException("session persistence is unavailable");
            using var handle = persistence.Open(id, SessionAccess.Read);
            entries = SessionTimeline.FromEvents(handle.Read());
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<RemoteTimelineEntry>>(
            [.. entries.Select(entry => new RemoteTimelineEntry(entry.Seq, entry.Time, SessionTimeline.Preview(entry.Text)))]);
    }

    public async Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken)
    {        var subagents = runtime.App.Ctx.Get<ISubagentService>(ISubagentService.ServiceName, false);
        if (subagents is null)
            return [];
        var entries = await subagents.ListDescendantsAsync(SessionId.Create(rootSessionId), signal: cancellationToken).ConfigureAwait(false);
        return [.. entries.OfType<SubagentListEntry.Child>().Select(child =>
        {
            var live = subagents.GetLive(child.Id);
            var header = live?.Session.Header ?? runtime.Persistence?.Stat(child.Id)?.Header;
            return new RemoteSubagentInfo(child.Id.Value, child.Parent?.Value, child.Depth ?? 1, child.Mode, child.Label,
                child.HasChildren, live is not null, header?.CreatedAt ?? 0);
        })];
    }

    /**
     * 会话全文检索: 索引与库都在宿主这边, 客户端不必为了侧栏搜索打开会话库。
     * 检索会读历史日志(首次建索引), 放到线程池上跑, 免得占住 JSON-RPC 的读循环。
     */
    public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken)
    {
        var service = runtime.App.Ctx.Get<Dsh.SessionQuery.SessionQueryService>(Dsh.SessionQuery.SessionQueryService.ServiceName, false);
        if (service is null || string.IsNullOrWhiteSpace(query))
            return Task.FromResult<IReadOnlyList<RemoteSessionSearchHit>>([]);
        var take = Math.Max(1, limit);
        return Task.Run<IReadOnlyList<RemoteSessionSearchHit>>(() =>
            [.. service.Search(query, take).Select(hit => new RemoteSessionSearchHit(hit.SessionId, hit.Seq, hit.Type, hit.Snippet))],
            cancellationToken);
    }
}
