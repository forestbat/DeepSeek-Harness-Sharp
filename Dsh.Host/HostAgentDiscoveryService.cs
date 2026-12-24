using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.AgentAdapters;
using Dsh.Board;
using Dsh.Boot;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Workspace;
using Microsoft.Extensions.Caching.Memory;

namespace Dsh.Host;

/**
 * Unifies cross-agent discovery, heterogeneous dispatch, peer messaging, output inspection, and board coordination on the host.
 * Reuses IPersistentAgentManager, IAgentMessageBus, AgentExecutionRouter, ExternalAgentSessions, HostPtySessions, SwarmBoard, HostShare, and LocalInstanceDirectory.
 */
internal sealed class HostAgentDiscoveryService : IDisposable
{
    private const int GitStatusCacheCapacity = 256;
    private static readonly TimeSpan GitStatusCacheTtl = TimeSpan.FromSeconds(3);
    private const string DefaultHostBoardId = "host";

    private sealed record GitSummaryCacheEntry(string? RepoRoot, string? Branch, int ChangedFilesCount);

    private readonly HarnessApp _app;
    private readonly HostSessionRegistry _sessions;
    private readonly HostPtySessions _ptys;
    private readonly ExternalAgentSessions _agents;
    private readonly HostShareControl _shareControl;
    private readonly LanPeerDiscovery _lanDiscovery;
    private readonly Func<string?> _localInstanceDirectoryPath;
    private readonly MemoryCache _gitCache = new(new MemoryCacheOptions { SizeLimit = GitStatusCacheCapacity });
    private bool _disposed;

    public HostAgentDiscoveryService(
        HarnessApp app,
        HostSessionRegistry sessions,
        HostPtySessions ptys,
        ExternalAgentSessions agents,
        HostShareControl shareControl,
        LanPeerDiscovery lanDiscovery,
        Func<string?>? localInstanceDirectoryPath = null)
    {
        _app = app;
        _sessions = sessions;
        _ptys = ptys;
        _agents = agents;
        _shareControl = shareControl;
        _lanDiscovery = lanDiscovery;
        _localInstanceDirectoryPath = localInstanceDirectoryPath ?? (() => LocalInstanceDirectory.DefaultRoot());
    }

    private IPersistentAgentManager? PersistentAgents => _app.Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
    private IAgentMessageBus? Bus => _app.Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
    private AgentExecutionRouter? Router => _app.Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName, false);
    private AgentRegistry? LiveAgents => _app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
    private SessionStore? Sessions => _app.Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
    private ISessionPersistence? Persistence => _app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
    private SwarmBoard? Board => _app.Ctx.Get<SwarmBoard>(SwarmBoard.ServiceName, false);

    public async Task<IReadOnlyList<AgentDiscoveryEntry>> DiscoverAsync(
        AgentDiscoveryQuery query,
        HostMeshCaller? caller,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entries = new List<AgentDiscoveryEntry>();
        var settings = ReadSettings();
        var isScoped = caller?.IsScoped == true;

        if (query.Scope is AgentDiscoveryScope.All or AgentDiscoveryScope.Host or AgentDiscoveryScope.Space)
        {
            await CollectHostEntriesAsync(entries, query.IncludeExited, cancellationToken).ConfigureAwait(false);
        }

        if (!isScoped && query.Scope is AgentDiscoveryScope.All or AgentDiscoveryScope.LocalMachine)
        {
            if (settings.Mesh?.DiscoverLocalInstances != false)
                await CollectLocalInstancesAsync(entries, cancellationToken).ConfigureAwait(false);
            if (settings.Mesh?.ScanLocalProcesses == true)
                CollectLocalOsProcesses(entries);
        }

        if (query.Scope is AgentDiscoveryScope.All or AgentDiscoveryScope.Space)
            CollectSpacePeers(entries, isScoped ? caller?.SpaceId : query.SpaceId);

        if (!isScoped && query.Scope is AgentDiscoveryScope.All or AgentDiscoveryScope.Lan)
            CollectLanBeacons(entries);

        if (!isScoped && query.Scope is AgentDiscoveryScope.All)
            CollectA2aRemotes(entries, settings.A2a);

        return FilterAndSort(entries, query, caller);
    }

    public async Task<AgentExecutionSnapshot> DispatchAsync(
        RemoteMeshDispatchRequest request,
        MessagePrincipal sender,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentKind);
        cancellationToken.ThrowIfCancellationRequested();

        var cwd = string.IsNullOrWhiteSpace(request.Cwd) ? Environment.CurrentDirectory : request.Cwd;
        RemoteWorktreeChoice? worktree = null;
        if (!string.IsNullOrWhiteSpace(request.WorktreeBranch) || !string.IsNullOrWhiteSpace(request.WorktreePath))
        {
            var wtPath = string.IsNullOrWhiteSpace(request.WorktreePath)
                ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(cwd)) ?? cwd, $".worktree-{request.WorktreeBranch!.Replace('/', '-')}")
                : request.WorktreePath!;
            worktree = new RemoteWorktreeChoice(wtPath, request.WorktreeBranch, request.WorktreeStartPoint);
        }

        if (string.Equals(request.AgentKind, HostAgentKinds.Dsharp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.AgentKind, "local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.AgentKind, "fleet", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.AgentKind, "a2a", StringComparison.OrdinalIgnoreCase))
        {
            var resolvedDir = await ExternalAgentSessions.PrepareDirectoryAsync(cwd, worktree, cancellationToken).ConfigureAwait(false);
            return await DispatchViaRouterAsync(request, resolvedDir, sender, cancellationToken).ConfigureAwait(false);
        }

        var mode = string.IsNullOrWhiteSpace(request.Mode)
            ? (string.Equals(request.AgentKind, AgentKinds.Acp, StringComparison.OrdinalIgnoreCase) ? RemoteAgentModes.Acp : RemoteAgentModes.Terminal)
            : request.Mode;

        var start = new RemoteAgentStartRequest(
            request.AgentKind,
            cwd,
            InitialPrompt: mode == RemoteAgentModes.Terminal ? request.Prompt : request.Prompt,
            Worktree: worktree,
            Mode: mode,
            Title: request.Name);
        var started = await _agents.StartAsync(start, cancellationToken).ConfigureAwait(false);
        var sessionId = SessionId.Create(started.SessionId);
        var agentId = !string.IsNullOrWhiteSpace(request.AgentId)
            ? AgentId.Create(request.AgentId)
            : AgentId.FromSession(sessionId);

        if (request.WaitForCompletion && mode == RemoteAgentModes.Acp && !string.IsNullOrWhiteSpace(request.Prompt))
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (request.WaitTimeoutMs > 0)
                timeoutCts.CancelAfter(request.WaitTimeoutMs);
            await _agents.WaitTurnAsync(started.SessionId, timeoutCts.Token).ConfigureAwait(false);
        }

        var refreshed = _sessions.Get(started.SessionId) ?? started;
        return new AgentExecutionSnapshot(
            agentId,
            sessionId,
            mode == RemoteAgentModes.Acp ? AgentBackendKind.Acp : AgentBackendKind.Local,
            request.TargetId ?? $"{mode}:{request.AgentKind}",
            MapStatus(refreshed.Status),
            Summary: refreshed.Title,
            Completed: refreshed.Status == HostSessionStatuses.Exited || (mode == RemoteAgentModes.Acp && refreshed.Status == HostSessionStatuses.Idle),
            UpdatedAt: refreshed.LastActivityAt);
    }

    public async Task<AgentDeliveryResult> SendAsync(
        string targetId,
        string body,
        AgentMessageIntent intent,
        MessagePrincipal sender,
        MessageTrustLevel trustLevel,
        string? correlationId = null,
        string? idempotencyKey = null,
        bool wakeIfSuspended = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        ArgumentException.ThrowIfNullOrWhiteSpace(body);
        cancellationToken.ThrowIfCancellationRequested();

        if (targetId.StartsWith("instance:", StringComparison.OrdinalIgnoreCase))
            return await SendToSiblingInstanceAsync(targetId, body, intent, correlationId, idempotencyKey, wakeIfSuspended, cancellationToken).ConfigureAwait(false);

        if (PersistentAgents is { } persistent && Bus is { } bus && persistent.Get(AgentId.Create(targetId)) is not null)
        {
            var envelope = AgentEnvelopeFactory.Create(
                AgentId.Create(targetId),
                sender,
                trustLevel,
                intent,
                body,
                correlationId: correlationId,
                idempotencyKey: idempotencyKey,
                wakeIfSuspended: wakeIfSuspended);
            return await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
        }

        var session = _sessions.Get(targetId);
        if (_agents.IsAcp(targetId))
        {
            if (session?.Status == HostSessionStatuses.Exited && wakeIfSuspended)
                await _agents.ResumeAsync(targetId, cancellationToken).ConfigureAwait(false);
            _agents.Prompt(targetId, body, messageId: idempotencyKey);
            return new AgentDeliveryResult(idempotencyKey ?? $"acp-{Guid.NewGuid():N}", AgentDeliveryStatus.DeliveredLive, AgentId.FromSession(SessionId.Create(targetId)), SessionId.Create(targetId));
        }

        if (session?.Kind is HostSessionKinds.External or HostSessionKinds.Terminal)
        {
            var bytes = Encoding.UTF8.GetBytes(body.EndsWith('\n') || body.EndsWith('\r') ? body : $"{body}\r");
            await _ptys.WriteAsync(targetId, bytes, cancellationToken).ConfigureAwait(false);
            return new AgentDeliveryResult($"pty-{Guid.NewGuid():N}", AgentDeliveryStatus.DeliveredLive, AgentId.FromSession(SessionId.Create(targetId)), SessionId.Create(targetId));
        }

        if (LiveAgents?.Get(SessionId.Create(targetId)) is { } liveAgent)
        {
            var msg = MessageFactory.CreateUserMessage([new TextBlock(body)], new PluginMessageSource("mesh-interop", sender.Id));
            if (liveAgent is AgentLoopAgent loopAgent)
                loopAgent.SetMessageAttribution(msg.Id, new MessageAttribution(sender, trustLevel, intent, CorrelationId: correlationId));
            if (intent == AgentMessageIntent.Steer)
                liveAgent.Steer(msg);
            else
                liveAgent.Followup(msg);
            return new AgentDeliveryResult($"live-{Guid.NewGuid():N}", AgentDeliveryStatus.DeliveredLive, liveAgent.AgentId, liveAgent.Id, DeliveredMessageId: msg.Id);
        }

        throw new KeyNotFoundException($"unknown agent or session target: {targetId}");
    }

    public Task<AgentOutputSnapshot> ReadOutputAsync(
        string targetId,
        long afterSeq,
        int maxLines,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var limit = maxLines > 0 ? Math.Min(maxLines, 500) : 120;
        var summary = _sessions.Get(targetId);

        if (summary?.Kind is HostSessionKinds.External or HostSessionKinds.Terminal
            && _ptys.TryReadLines(targetId, limit) is { } ptyLines)
        {
            return Task.FromResult(new AgentOutputSnapshot(
                targetId,
                AgentDiscoverySource.TerminalPty,
                MapStatus(summary.Status),
                summary.Status == HostSessionStatuses.Exited,
                ptyLines,
                NextCursor: ptyLines.Count,
                UpdatedAt: summary.LastActivityAt,
                Summary: summary.Title));
        }

        var sessionId = ResolveSessionId(targetId);
        var events = sessionId is { } sid ? ReadEvents(sid) : null;
        if (events is not null)
        {
            var (lines, nextCursor, completed) = ExtractLines(events, afterSeq, limit);
            var isAcp = summary?.Kind == HostSessionKinds.Acp;
            var source = isAcp ? AgentDiscoverySource.AcpSession : AgentDiscoverySource.HarnessSession;
            var state = MapStatus(summary?.Status);
            return Task.FromResult(new AgentOutputSnapshot(
                targetId,
                source,
                state,
                completed,
                lines,
                nextCursor,
                summary?.LastActivityAt ?? 0,
                summary?.Title));
        }

        if (_ptys.TryReadLines(targetId, limit) is { } rawPty)
        {
            return Task.FromResult(new AgentOutputSnapshot(targetId, AgentDiscoverySource.TerminalPty, AgentLifecycleState.Active, false, rawPty, rawPty.Count));
        }

        throw new KeyNotFoundException($"no output stream found for target: {targetId}");
    }

    public async Task<AgentExecutionSnapshot> WaitAsync(string targetId, int timeoutMs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeoutMs > 0)
            cts.CancelAfter(timeoutMs);

        var session = _sessions.Get(targetId);
        if (_agents.IsAcp(targetId))
        {
            await _agents.WaitTurnAsync(targetId, cts.Token).ConfigureAwait(false);
            var refreshed = _sessions.Get(targetId);
            return new AgentExecutionSnapshot(
                AgentId.FromSession(SessionId.Create(targetId)),
                SessionId.Create(targetId),
                AgentBackendKind.Acp,
                targetId,
                MapStatus(refreshed?.Status),
                Summary: refreshed?.Title,
                Completed: true,
                UpdatedAt: refreshed?.LastActivityAt ?? 0,
                Outcome: AgentExecutionOutcome.Completed);
        }

        var sessionId = ResolveSessionId(targetId) ?? throw new KeyNotFoundException($"unknown target: {targetId}");
        var agentId = ResolveAgentId(targetId) ?? AgentId.FromSession(sessionId);
        var deadline = timeoutMs > 0 ? DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs) : DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cts.Token.ThrowIfCancellationRequested();
            var live = LiveAgents?.Get(sessionId);
            var reg = _sessions.Get(sessionId.Value);
            var status = live?.Status;
            var idle = (live is null && reg?.Status != HostSessionStatuses.Running) || status == AgentStatus.Idle;
            if (idle)
            {
                return new AgentExecutionSnapshot(
                    agentId,
                    sessionId,
                    AgentBackendKind.Local,
                    targetId,
                    AgentLifecycleState.Idle,
                    Completed: true,
                    UpdatedAt: reg?.LastActivityAt ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Outcome: AgentExecutionOutcome.Completed);
            }
            await Task.Delay(100, cts.Token).ConfigureAwait(false);
        }
        throw new TimeoutException($"timed out waiting for agent target {targetId}");
    }

    public async Task<bool> CancelAsync(string targetId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_agents.IsAcp(targetId))
        {
            await _agents.CancelAsync(targetId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        var summary = _sessions.Get(targetId);
        if (summary?.Kind is HostSessionKinds.External or HostSessionKinds.Terminal)
        {
            await _ptys.StopAsync(targetId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        var sessionId = ResolveSessionId(targetId);
        if (sessionId is { } sid && LiveAgents?.Get(sid) is { } live)
        {
            live.Cancel(new AgentCancelCause.User());
            return true;
        }
        return false;
    }

    public HostBoardSnapshot ReadBoard(HostBoardReadRequest request)
    {
        var board = Board ?? throw new InvalidOperationException("SwarmBoard service is not available");
        var boardId = string.IsNullOrWhiteSpace(request.BoardId) ? DefaultHostBoardId : request.BoardId.Trim();
        var limit = request.Limit is >= 1 and <= SwarmBoard.MaxReadLimit ? request.Limit : SwarmBoard.DefaultReadLimit;
        var page = board.ReadExplicit(boardId, since: request.Since, limit: limit);
        var claims = board.ClaimsExplicit(boardId);
        return new HostBoardSnapshot(
            boardId,
            [.. page.Messages.Select(ToBoardMessageInfo)],
            [.. claims.Select(ToBoardClaimInfo)],
            page.Cursor,
            page.HasMore);
    }

    public HostBoardMessageInfo PostBoard(HostBoardPostRequest request)
    {
        var board = Board ?? throw new InvalidOperationException("SwarmBoard service is not available");
        var boardId = string.IsNullOrWhiteSpace(request.BoardId) ? DefaultHostBoardId : request.BoardId.Trim();
        var sender = SessionId.Create(string.IsNullOrWhiteSpace(request.SenderId) ? "host" : request.SenderId.Trim());
        var kind = BoardMessageKindWire.Parse(request.Kind.ToUpperInvariant());
        var posted = board.PostExplicit(
            sender,
            boardId,
            request.To,
            kind,
            request.Body,
            $"rpc-{Guid.NewGuid():N}",
            request.ReplyTo);
        return ToBoardMessageInfo(posted);
    }

    public IReadOnlyList<LanPeerBeacon> ListLanPeers() => _lanDiscovery.ListBeacons();

    private async Task<AgentExecutionSnapshot> DispatchViaRouterAsync(
        RemoteMeshDispatchRequest request,
        string cwd,
        MessagePrincipal sender,
        CancellationToken cancellationToken)
    {
        var router = Router ?? throw new InvalidOperationException("AgentExecutionRouter is not available");
        AgentBackendKind? preferred = request.AgentKind.ToLowerInvariant() switch
        {
            "fleet" => AgentBackendKind.Fleet,
            "a2a" => AgentBackendKind.A2a,
            "acp" => AgentBackendKind.Acp,
            _ => AgentBackendKind.Local,
        };
        var dispatch = new AgentDispatchRequest(
            TargetId: request.TargetId,
            PreferredBackend: preferred,
            Prompt: request.Prompt,
            Cwd: cwd,
            Name: request.Name,
            AgentId: string.IsNullOrWhiteSpace(request.AgentId) ? null : AgentId.Create(request.AgentId),
            WaitForCompletion: request.WaitForCompletion,
            Sender: sender,
            AgentPreset: request.AgentKind,
            WaitTimeout: request.WaitTimeoutMs > 0 ? TimeSpan.FromMilliseconds(request.WaitTimeoutMs) : null);
        var handle = await router.DispatchAsync(dispatch, cancellationToken).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
            return await handle.GetStatusAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task CollectHostEntriesAsync(
        List<AgentDiscoveryEntry> entries,
        bool includeExited,
        CancellationToken cancellationToken)
    {
        var seenSessions = new HashSet<string>(StringComparer.Ordinal);
        if (PersistentAgents is { } persistent)
        {
            foreach (var profile in persistent.List())
            {
                if (!includeExited && profile.State == AgentLifecycleState.Disposed)
                    continue;
                if (profile.ActiveSessionId is { } activeSid)
                    seenSessions.Add(activeSid.Value);
                var git = await ResolveGitSummaryAsync(profile.Cwd, cancellationToken).ConfigureAwait(false);
                entries.Add(new AgentDiscoveryEntry(
                    $"persistent:{profile.AgentId.Value}",
                    profile.Name,
                    AgentDiscoverySource.Persistent,
                    profile.AgentPreset ?? HostAgentKinds.Dsharp,
                    profile.BackendKind.ToString().ToLowerInvariant(),
                    profile.State,
                    profile.ActiveSessionId?.Value,
                    profile.AgentId,
                    profile.TargetUri ?? profile.TargetMachine ?? profile.AgentId.Value,
                    profile.TargetMachine,
                    null,
                    profile.Cwd,
                    git?.RepoRoot,
                    git?.Branch,
                    git?.ChangedFilesCount ?? 0,
                    profile.Capabilities,
                    profile.Description,
                    profile.TargetUri,
                    profile.UpdatedAt));
            }
        }

        foreach (var summary in _sessions.List())
        {
            if (!includeExited && summary.Status == HostSessionStatuses.Exited)
                continue;
            seenSessions.Add(summary.SessionId);
            var source = summary.Kind switch
            {
                HostSessionKinds.Acp => AgentDiscoverySource.AcpSession,
                HostSessionKinds.External or HostSessionKinds.Terminal => AgentDiscoverySource.TerminalPty,
                _ => AgentDiscoverySource.HarnessSession,
            };
            var mode = summary.Kind == HostSessionKinds.Acp
                ? RemoteAgentModes.Acp
                : summary.Kind is HostSessionKinds.External or HostSessionKinds.Terminal
                    ? RemoteAgentModes.Terminal
                    : HostSessionKinds.Harness;
            var git = await ResolveGitSummaryAsync(summary.ProjectPath, cancellationToken).ConfigureAwait(false);
            entries.Add(new AgentDiscoveryEntry(
                $"session:{summary.SessionId}",
                summary.Title ?? summary.AgentKind ?? summary.SessionId,
                source,
                summary.AgentKind ?? HostAgentKinds.Dsharp,
                mode,
                MapStatus(summary.Status),
                summary.SessionId,
                AgentId.FromSession(SessionId.Create(summary.SessionId)),
                summary.SessionId,
                MachineSpec.LocalName,
                null,
                summary.ProjectPath,
                git?.RepoRoot,
                git?.Branch,
                git?.ChangedFilesCount ?? 0,
                null,
                null,
                null,
                summary.LastActivityAt));
        }

        if (LiveAgents is { } live)
        {
            foreach (var agent in live.List())
            {
                if (!seenSessions.Add(agent.Id.Value))
                    continue;
                var isSubagent = agent.Session.Header.ParentSession is not null;
                var cwd = agent.Session.Header.Cwd;
                var git = await ResolveGitSummaryAsync(cwd, cancellationToken).ConfigureAwait(false);
                entries.Add(new AgentDiscoveryEntry(
                    $"live:{agent.Id.Value}",
                    agent.Session.Header.SubagentLabel ?? agent.Session.Header.Title ?? agent.Id.Value,
                    isSubagent ? AgentDiscoverySource.Subagent : AgentDiscoverySource.HarnessSession,
                    HostAgentKinds.Dsharp,
                    HostSessionKinds.Harness,
                    agent.Status == AgentStatus.Running ? AgentLifecycleState.Active : AgentLifecycleState.Idle,
                    agent.Id.Value,
                    agent.AgentId,
                    agent.Id.Value,
                    MachineSpec.LocalName,
                    null,
                    cwd,
                    git?.RepoRoot,
                    git?.Branch,
                    git?.ChangedFilesCount ?? 0,
                    null,
                    null,
                    null,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            }
        }
    }

    private async Task CollectLocalInstancesAsync(List<AgentDiscoveryEntry> entries, CancellationToken cancellationToken)
    {
        var dir = _localInstanceDirectoryPath();
        var selfHome = Path.GetFullPath(_app.Home.Root);
        foreach (var instance in LocalInstanceDirectory.ListLive(dir, pruneDead: true))
        {
            if (string.Equals(Path.GetFullPath(instance.HomePath), selfHome, StringComparison.Ordinal))
                continue;
            try
            {
                await using var client = await RemoteHostConnector.TryConnectClientAsync(
                    instance.HomePath, null, "dsharp-discovery", cancellationToken).ConfigureAwait(false);
                if (client?.GetCapability<IWorkspaceMesh>() is not { } mesh)
                    continue;
                var remoteEntries = await mesh.DiscoverAgentsAsync(
                    new AgentDiscoveryQuery(Scope: AgentDiscoveryScope.Host), cancellationToken).ConfigureAwait(false);
                foreach (var remote in remoteEntries)
                {
                    entries.Add(remote with
                    {
                        EntryId = $"instance:{instance.InstanceId}:{remote.EntryId}",
                        Source = AgentDiscoverySource.LocalInstance,
                        TargetId = $"instance:{instance.InstanceId}:{remote.TargetId ?? remote.SessionId ?? remote.AgentId?.Value}",
                        MachineId = instance.Label ?? instance.InstanceId,
                        Endpoint = instance.EndpointPath,
                    });
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }
    }

    private async Task<AgentDeliveryResult> SendToSiblingInstanceAsync(
        string compoundTargetId,
        string body,
        AgentMessageIntent intent,
        string? correlationId,
        string? idempotencyKey,
        bool wakeIfSuspended,
        CancellationToken cancellationToken)
    {
        var parts = compoundTargetId.Split(':', 3, StringSplitOptions.None);
        if (parts.Length < 3)
            throw new ArgumentException($"invalid sibling instance target id: {compoundTargetId}");
        var instanceId = parts[1];
        var remoteTarget = parts[2];
        var record = LocalInstanceDirectory.ListLive(_localInstanceDirectoryPath())
            .FirstOrDefault(item => string.Equals(item.InstanceId, instanceId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"sibling instance {instanceId} is no longer running");
        await using var client = await RemoteHostConnector.TryConnectClientAsync(
            record.HomePath, null, "dsharp-peer-send", cancellationToken).ConfigureAwait(false)
            ?? throw new IOException($"unable to connect to sibling instance {instanceId}");
        if (client.GetCapability<IWorkspaceMesh>() is { } mesh)
        {
            return await mesh.SendToAgentAsync(new RemoteMeshSendRequest(
                remoteTarget, body, intent, CorrelationId: correlationId, IdempotencyKey: idempotencyKey, WakeIfSuspended: wakeIfSuspended), cancellationToken).ConfigureAwait(false);
        }
        await client.Agent.PromptAgentAsync(remoteTarget, body, idempotencyKey, cancellationToken).ConfigureAwait(false);
        return new AgentDeliveryResult(idempotencyKey ?? $"inst-{Guid.NewGuid():N}", AgentDeliveryStatus.DeliveredLive, AgentId.Create(remoteTarget));
    }

    private void CollectLocalOsProcesses(List<AgentDiscoveryEntry> entries)
    {
        string[] known = ["claude", "codex", "opencode", "kilo", "gemini"];
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == Environment.ProcessId)
                    continue;
                var name = proc.ProcessName;
                if (!known.Any(item => name.Contains(item, StringComparison.OrdinalIgnoreCase)))
                    continue;
                entries.Add(new AgentDiscoveryEntry(
                    $"proc:{proc.Id}",
                    $"{name} (PID {proc.Id})",
                    AgentDiscoverySource.ExternalMux,
                    name.ToLowerInvariant(),
                    RemoteAgentModes.Terminal,
                    AgentLifecycleState.Active,
                    TargetId: $"proc:{proc.Id}",
                    MachineId: MachineSpec.LocalName));
            }
            catch (Exception)
            {
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private void CollectSpacePeers(List<AgentDiscoveryEntry> entries, string? spaceFilter)
    {
        foreach (var peer in _shareControl.Store.ListPeers())
        {
            var matchingSpace = string.IsNullOrWhiteSpace(spaceFilter)
                ? peer.SpaceIds.FirstOrDefault()
                : peer.SpaceIds.FirstOrDefault(id => string.Equals(id, spaceFilter, StringComparison.Ordinal));
            if (string.IsNullOrWhiteSpace(matchingSpace) && !string.IsNullOrWhiteSpace(spaceFilter))
                continue;
            entries.Add(new AgentDiscoveryEntry(
                $"space-peer:{peer.NodeId}",
                peer.DisplayName ?? peer.NodeId,
                AgentDiscoverySource.SpacePeer,
                HostAgentKinds.Dsharp,
                HostSessionKinds.Harness,
                AgentLifecycleState.Active,
                TargetId: peer.NodeId,
                SpaceId: matchingSpace,
                Capabilities: [peer.Capabilities.ToString()],
                UpdatedAt: peer.LastSeenUtc.ToUnixTimeMilliseconds()));
        }
    }

    private void CollectLanBeacons(List<AgentDiscoveryEntry> entries)
    {
        foreach (var beacon in _lanDiscovery.ListBeacons())
        {
            entries.Add(new AgentDiscoveryEntry(
                $"lan:{beacon.NodeId}",
                beacon.DisplayName,
                AgentDiscoverySource.LanPeer,
                HostAgentKinds.Dsharp,
                "lan-beacon",
                AgentLifecycleState.Idle,
                TargetId: beacon.NodeId,
                Capabilities: beacon.CapabilitiesDigest is { Length: > 0 } ? [beacon.CapabilitiesDigest] : null,
                Endpoint: beacon.Endpoint,
                UpdatedAt: beacon.SeenAt));
        }
    }

    private static void CollectA2aRemotes(List<AgentDiscoveryEntry> entries, A2aSettings? a2a)
    {
        if (a2a is null || a2a.Remotes.Count == 0)
            return;
        foreach (var (name, spec) in a2a.Remotes)
        {
            entries.Add(new AgentDiscoveryEntry(
                $"a2a:{name}",
                name,
                AgentDiscoverySource.A2aRemote,
                "a2a",
                "a2a",
                AgentLifecycleState.Idle,
                TargetId: $"a2a:{name}",
                Endpoint: spec.RpcUrl ?? spec.Url));
        }
    }

    private static IReadOnlyList<AgentDiscoveryEntry> FilterAndSort(
        List<AgentDiscoveryEntry> entries,
        AgentDiscoveryQuery query,
        HostMeshCaller? caller)
    {
        IEnumerable<AgentDiscoveryEntry> filtered = entries;
        if (caller?.IsScoped == true && caller.SpaceId is { } callerSpace)
        {
            filtered = filtered.Where(item => string.IsNullOrWhiteSpace(item.SpaceId) || string.Equals(item.SpaceId, callerSpace, StringComparison.Ordinal));
        }
        if (!string.IsNullOrWhiteSpace(query.Kind))
            filtered = filtered.Where(item => string.Equals(item.AgentKind, query.Kind, StringComparison.OrdinalIgnoreCase));
        if (query.State is { } desiredState)
            filtered = filtered.Where(item => item.State == desiredState);
        if (!string.IsNullOrWhiteSpace(query.Cwd))
            filtered = filtered.Where(item => item.Cwd is { } cwd && cwd.Contains(query.Cwd, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(query.SpaceId))
            filtered = filtered.Where(item => string.Equals(item.SpaceId, query.SpaceId, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            var term = query.Query.Trim();
            filtered = filtered.Where(item =>
                item.Name.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.EntryId.Contains(term, StringComparison.OrdinalIgnoreCase)
                || item.AgentKind.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (item.GitBranch?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.Cwd?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (item.Description?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false));
        }
        var limit = query.Limit > 0 ? query.Limit : 100;
        return [.. filtered
            .OrderByDescending(item => item.State == AgentLifecycleState.Active)
            .ThenByDescending(item => item.UpdatedAt)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)];
    }

    private async Task<GitSummaryCacheEntry?> ResolveGitSummaryAsync(string? cwd, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
            return null;
        var key = Path.GetFullPath(cwd);
        if (_gitCache.TryGetValue(key, out GitSummaryCacheEntry? cached))
            return cached;
        try
        {
            var inspector = new GitInspector(key);
            var root = await inspector.GetRootAsync(cancellationToken).ConfigureAwait(false);
            var status = await inspector.StatusAsync(cancellationToken).ConfigureAwait(false);
            var changed = status.Staged.Count + status.Unstaged.Count + status.Untracked.Count + status.Conflicted.Count;
            var entry = new GitSummaryCacheEntry(root, status.Branch.Head, changed);
            _gitCache.Set(key, entry, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = GitStatusCacheTtl });
            return entry;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private SessionId? ResolveSessionId(string targetId)
    {
        if (PersistentAgents is { } persistent && persistent.GetWithSessions(AgentId.Create(targetId)) is { } profile)
            return profile.ActiveSessionId ?? profile.SessionIds.LastOrDefault();
        return SessionId.Create(targetId);
    }

    private AgentId? ResolveAgentId(string targetId)
    {
        if (PersistentAgents?.Get(AgentId.Create(targetId)) is { } profile)
            return profile.AgentId;
        return null;
    }

    private IReadOnlyList<SessionEvent>? ReadEvents(SessionId sid)
    {
        if (_agents.TryReadTranscriptEvents(sid.Value) is { } acpEvents)
            return acpEvents;
        if (Sessions?.Get(sid) is { } live)
            return live.SnapshotEvents();
        if (Persistence?.Stat(sid) is not null)
        {
            using var handle = Persistence.Open(sid, SessionAccess.Read);
            return handle.Read();
        }
        return null;
    }

    private static (IReadOnlyList<string> Lines, long NextCursor, bool Completed) ExtractLines(
        IReadOnlyList<SessionEvent> events,
        long afterSeq,
        int limit)
    {
        var lines = new List<string>();
        var cursor = afterSeq;
        var completed = false;
        foreach (var evt in events)
        {
            cursor = Math.Max(cursor, evt.Seq);
            if (evt.Data is TurnStartPayload)
                completed = false;
            else if (evt.Data is TurnEndPayload)
                completed = true;
            if (evt.Seq <= afterSeq)
                continue;
            var line = FormatEventLine(evt);
            if (line is not null)
                lines.Add(line);
        }
        return (lines.Count <= limit ? lines : lines[^limit..], cursor, completed);
    }

    private static string? FormatEventLine(SessionEvent evt) => evt.Data switch
    {
        UserMessagePayload user => $"[user] {TextOfBlocks(user.Message.Content)}",
        AssistantMessagePayload assistant => $"[assistant] {TextOfBlocks(assistant.Message.Content)}",
        ToolCallPayload call => $"[tool] {call.Name}",
        SystemMessagePayload sys => $"[system] {TextOfBlocks(sys.Message.Content)}",
        _ => null,
    };

    private static string TextOfBlocks(IReadOnlyList<ContentBlock> blocks)
        => string.Join(" ", blocks.OfType<TextBlock>().Select(block => block.Text));

    private HarnessSettings ReadSettings()
        => _app.Ctx.Get<SafetyPolicySource>(SafetyPolicySource.ServiceName, false)?.Read()
            ?? (File.Exists(_app.Home.SettingsFile) ? HarnessSettings.Load(_app.Home) : new HarnessSettings());

    private static AgentLifecycleState MapStatus(string? status) => status switch
    {
        HostSessionStatuses.Running => AgentLifecycleState.Active,
        HostSessionStatuses.Idle => AgentLifecycleState.Idle,
        HostSessionStatuses.Exited => AgentLifecycleState.Suspended,
        _ => AgentLifecycleState.Idle,
    };

    private static HostBoardMessageInfo ToBoardMessageInfo(BoardMessage message)
        => new(message.Id, message.Seq, message.Timestamp, message.From.Value, message.To, BoardMessageKindWire.Of(message.Kind), message.Body, message.ReplyTo);

    private static HostBoardClaimInfo ToBoardClaimInfo(BoardClaim claim)
        => new(claim.Id, claim.Owner.Value, claim.Path, claim.StartLine, claim.EndLine, claim.Intent, claim.Timestamp, claim.ExpiresAt);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _gitCache.Dispose();
    }
}
