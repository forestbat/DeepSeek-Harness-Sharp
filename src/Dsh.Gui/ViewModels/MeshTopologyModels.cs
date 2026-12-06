using Dsh.Core;

namespace Dsh.Gui.ViewModels;

public enum MeshNodeCategory
{
    All,
    Agents,
    Backends,
    Rooms,
    Discovered,
    Channels,
}

public enum MeshWorkspaceLayout
{
    Split,
    StarMapFocus,
    ConsoleFocus,
}

public sealed record MeshNodeItem(
    string NodeId,
    MeshNodeCategory Category,
    string Kind,
    string Title,
    string Subtitle,
    string Badge,
    bool IsActive,
    bool IsWarning,
    bool IsError,
    bool IsExternalTainted,
    int TrustGrantedCount,
    int TrustTotalCount,
    AgentBackendKind? BackendKind = null);

public sealed record MeshEdgeItem(
    string SourceId,
    string TargetId,
    string Kind,
    bool IsExternalTainted,
    bool IsActive);

public sealed record MeshTopologySnapshot(
    string MachineName,
    bool Connected,
    IReadOnlyList<MeshNodeItem> Nodes,
    IReadOnlyList<MeshEdgeItem> Edges);

public sealed record MeshSelectedDetail(
    string NodeId,
    string Kind,
    string Title,
    string Subtitle,
    string IdentityCode,
    string StatusBadge,
    string SafetyNotice,
    string MetaLine,
    bool IsAgentSelected,
    bool IsRoomSelected,
    bool IsDiscoveredSelected,
    bool IsChannelOrTriggerSelected,
    bool IsBackendSelected,
    AgentProfile? Agent = null,
    CollaborationRoom? Room = null,
    DiscoveredAgentRowViewModel? Discovered = null,
    ChannelBinding? Channel = null,
    AutomationTriggerRule? Trigger = null);

/** Projects AgentMeshViewModel live collections into constellation topology models and contextual inspector details. */
public static class MeshSnapshotProjector
{
    private static readonly (AgentBackendKind Kind, string Label, string RoleTag)[] CanonicalBackends =
    [
        (AgentBackendKind.A2a, "A2A", "远端协同协议"),
        (AgentBackendKind.Fleet, "Fleet", "多机集群通道"),
        (AgentBackendKind.Local, "Subagent", "本机隔离代理"),
        (AgentBackendKind.Plugin, "Workflow", "编排与插件流"),
        (AgentBackendKind.Acp, "ACP", "外部会话适配器"),
        (AgentBackendKind.Fabric, "Fabric", "P2P 安全流"),
    ];

    public static MeshTopologySnapshot Empty { get; } = new("local", false, [], []);

    public static MeshTopologySnapshot Project(
        string machineName,
        bool connected,
        IReadOnlyList<AgentProfile> agents,
        IReadOnlyList<RemoteExecutionTarget> targets,
        IReadOnlyList<CollaborationRoom> rooms,
        IReadOnlyList<DiscoveredAgentRowViewModel> discovered,
        IReadOnlyList<ChannelBinding> channels,
        IReadOnlyList<AutomationTriggerRule> triggers)
    {
        var nodes = new List<MeshNodeItem>();
        var edges = new List<MeshEdgeItem>();

        foreach (var (kind, label, roleTag) in CanonicalBackends)
        {
            var matchingTargets = targets.Where(t => t.Kind == kind).ToList();
            var availableCount = matchingTargets.Count(t => t.Available);
            nodes.Add(new MeshNodeItem(
                $"backend:{kind}",
                MeshNodeCategory.Backends,
                "backend",
                label,
                roleTag,
                $"{matchingTargets.Count} 目标",
                availableCount > 0,
                false,
                false,
                false,
                0,
                0,
                kind));
        }

        foreach (var agent in agents)
        {
            var nodeId = $"agent:{agent.AgentId.Value}";
            var isAwake = agent.State is AgentLifecycleState.Active or AgentLifecycleState.Idle;
            nodes.Add(new MeshNodeItem(
                nodeId,
                MeshNodeCategory.Agents,
                "agent",
                agent.Name,
                agent.Description ?? agent.BackendKind.ToString(),
                agent.State.ToString(),
                isAwake,
                false,
                agent.State == AgentLifecycleState.Disposed,
                false,
                0,
                0,
                agent.BackendKind));
            edges.Add(new MeshEdgeItem(nodeId, $"backend:{agent.BackendKind}", "backend", false, isAwake));
        }

        foreach (var room in rooms)
        {
            var nodeId = $"room:{room.Id.Value}";
            nodes.Add(new MeshNodeItem(
                nodeId,
                MeshNodeCategory.Rooms,
                "room",
                room.Name,
                $"{room.Participants.Count} 成员",
                room.Policy.AllowCollaboratorApprovals ? "协作审批" : "Owner 审批",
                room.Participants.Count > 0,
                false,
                false,
                false,
                0,
                0));
            foreach (var participant in room.Participants)
            {
                if (participant.AgentId is { } agentId && agents.Any(a => a.AgentId == agentId))
                    edges.Add(new MeshEdgeItem($"agent:{agentId.Value}", nodeId, "room", false, true));
            }
        }

        foreach (var card in discovered)
        {
            var nodeId = $"discovered:{card.CardId}";
            var granted = CountGrantedPermissions(card.TrustRecord?.Permissions);
            var isRevoked = card.TrustStatus == AgentTrustStatus.Revoked;
            var isPending = !card.IsTrusted && !isRevoked;
            nodes.Add(new MeshNodeItem(
                nodeId,
                MeshNodeCategory.Discovered,
                "discovered",
                card.Name,
                card.CapabilitiesText,
                card.IsTrusted ? "Trusted" : card.TrustStatus.ToString(),
                card.IsTrusted,
                isPending,
                isRevoked,
                !card.IsTrusted,
                granted,
                6,
                card.BackendKind));

            var targetBackend = $"backend:{card.BackendKind}";
            edges.Add(new MeshEdgeItem(targetBackend, nodeId, "discovery", !card.IsTrusted, card.IsTrusted));
        }

        foreach (var channel in channels)
        {
            var nodeId = $"channel:{channel.BindingId}";
            nodes.Add(new MeshNodeItem(
                nodeId,
                MeshNodeCategory.Channels,
                "channel",
                $"{channel.AdapterKind}:{channel.ChannelKey}",
                "ExternalAgent 污点入口",
                channel.Enabled ? "SafetyGate" : "已停用",
                channel.Enabled,
                true,
                false,
                true,
                0,
                0));
            var targetId = $"agent:{channel.TargetAgentId.Value}";
            if (agents.Any(a => a.AgentId == channel.TargetAgentId))
                edges.Add(new MeshEdgeItem(nodeId, targetId, "channel", true, channel.Enabled));
            if (channel.TargetRoomId is { } roomId && rooms.Any(r => r.Id == roomId))
                edges.Add(new MeshEdgeItem(nodeId, $"room:{roomId.Value}", "channel", true, channel.Enabled));
        }

        foreach (var trigger in triggers)
        {
            var nodeId = $"trigger:{trigger.RuleId}";
            nodes.Add(new MeshNodeItem(
                nodeId,
                MeshNodeCategory.Channels,
                "trigger",
                trigger.Name,
                $"{trigger.SourceKind} · {trigger.EventPattern}",
                trigger.Enabled ? "Trigger" : "暂停",
                trigger.Enabled,
                true,
                false,
                true,
                0,
                0));
            var targetId = $"agent:{trigger.TargetAgentId.Value}";
            if (agents.Any(a => a.AgentId == trigger.TargetAgentId))
                edges.Add(new MeshEdgeItem(nodeId, targetId, "trigger", true, trigger.Enabled));
        }

        return new MeshTopologySnapshot(machineName, connected, nodes, edges);
    }

    public static MeshSelectedDetail BuildDetail(
        MeshTopologySnapshot snapshot,
        string? nodeId,
        IReadOnlyList<AgentProfile> agents,
        IReadOnlyList<RemoteExecutionTarget> targets,
        IReadOnlyList<CollaborationRoom> rooms,
        IReadOnlyList<DiscoveredAgentRowViewModel> discovered,
        IReadOnlyList<ChannelBinding> channels,
        IReadOnlyList<AutomationTriggerRule> triggers)
    {
        if (nodeId is not null && nodeId.StartsWith("agent:", StringComparison.Ordinal))
        {
            var id = nodeId["agent:".Length..];
            if (agents.FirstOrDefault(a => a.AgentId.Value == id) is { } agent)
                return BuildAgentDetail(agent);
        }

        if (nodeId is not null && nodeId.StartsWith("room:", StringComparison.Ordinal))
        {
            var id = nodeId["room:".Length..];
            if (rooms.FirstOrDefault(r => r.Id.Value == id) is { } room)
                return BuildRoomDetail(room);
        }

        if (nodeId is not null && nodeId.StartsWith("discovered:", StringComparison.Ordinal))
        {
            var id = nodeId["discovered:".Length..];
            if (discovered.FirstOrDefault(d => d.CardId == id) is { } card)
                return BuildDiscoveredDetail(card);
        }

        if (nodeId is not null && nodeId.StartsWith("channel:", StringComparison.Ordinal))
        {
            var id = nodeId["channel:".Length..];
            if (channels.FirstOrDefault(c => c.BindingId == id) is { } channel)
                return BuildChannelDetail(channel);
        }

        if (nodeId is not null && nodeId.StartsWith("trigger:", StringComparison.Ordinal))
        {
            var id = nodeId["trigger:".Length..];
            if (triggers.FirstOrDefault(t => t.RuleId == id) is { } trigger)
                return BuildTriggerDetail(trigger);
        }

        if (nodeId is not null && nodeId.StartsWith("backend:", StringComparison.Ordinal))
        {
            var rawKind = nodeId["backend:".Length..];
            if (Enum.TryParse<AgentBackendKind>(rawKind, out var kind))
                return BuildBackendDetail(kind, targets);
        }

        if (agents.FirstOrDefault() is { } firstAgent)
            return BuildAgentDetail(firstAgent);

        return new MeshSelectedDetail(
            "overview",
            "overview",
            $"智能体网络 · {snapshot.MachineName}",
            snapshot.Connected ? "点击星图节点以检查详情或直接操作" : "等待连接至目标机器智能体网络",
            snapshot.MachineName,
            snapshot.Connected ? "ONLINE" : "OFFLINE",
            "入站 ExternalAgent 流量强制经过 SafetyGate 审批边界，不会绕过人机确认策略。",
            $"节点 {snapshot.Nodes.Count} · 路由连线 {snapshot.Edges.Count}",
            false,
            false,
            false,
            false,
            false);
    }

    public static int CountGrantedPermissions(AgentTrustPermissions? permissions)
    {
        if (permissions is null)
            return 0;
        var count = 0;
        if (permissions.AllowMessaging) count++;
        if (permissions.AllowTaskDelegation) count++;
        if (permissions.AllowEventSubscription) count++;
        if (permissions.AllowRoomParticipation) count++;
        if (permissions.AllowFileAccess) count++;
        if (permissions.AllowToolControl) count++;
        return count;
    }

    private static MeshSelectedDetail BuildAgentDetail(AgentProfile agent)
        => new(
            $"agent:{agent.AgentId.Value}",
            "agent",
            agent.Name,
            agent.Description ?? "持久化智能体",
            agent.AgentId.Value,
            $"{agent.State} · {agent.BackendKind}",
            agent.ActiveSessionId is { } sid ? $"活跃会话: {sid.Value}" : "当前处于休眠或待命，投递 Task 信封将自动唤醒。",
            $"历史会话 {agent.SessionIds.Count} · 机器 {agent.TargetMachine ?? "local"}",
            true,
            false,
            false,
            false,
            false,
            Agent: agent);

    private static MeshSelectedDetail BuildRoomDetail(CollaborationRoom room)
        => new(
            $"room:{room.Id.Value}",
            "room",
            $"协作室 · {room.Name}",
            $"Owner: {room.OwnerPrincipalId}",
            room.Id.Value,
            $"{room.Participants.Count} 位成员",
            room.Policy.AllowCollaboratorApprovals
                ? "协作策略：允许 Collaborator 审批"
                : "协作策略：仅 Owner / Approver 可批复工具审批",
            room.Policy.RequireExplicitAgentMention ? "需要显式 @AgentId 触发" : "广播房间消息",
            false,
            true,
            false,
            false,
            false,
            Room: room);

    private static MeshSelectedDetail BuildDiscoveredDetail(DiscoveredAgentRowViewModel card)
    {
        var granted = CountGrantedPermissions(card.TrustRecord?.Permissions);
        return new(
            $"discovered:{card.CardId}",
            "discovered",
            card.Name,
            card.Description,
            card.Endpoint,
            card.TrustBadge,
            card.IsTrusted
                ? $"已授予 {granted}/6 项渐进式信任边界权限。"
                : "未授权节点默认标记为 ExternalAgent，仅在显式勾选权限后才可委派或访问文件。",
            $"协议 {card.BackendKind} · 能力: {card.CapabilitiesText}",
            false,
            false,
            true,
            false,
            false,
            Discovered: card);
    }

    private static MeshSelectedDetail BuildChannelDetail(ChannelBinding channel)
        => new(
            $"channel:{channel.BindingId}",
            "channel",
            $"外部通道 · {channel.AdapterKind}",
            $"路由目标 Agent: {channel.TargetAgentId.Value}",
            channel.ChannelKey,
            "ExternalAgent · SafetyGate",
            "安全隔离：所有外部通道入站消息永久携带 ExternalAgent 污点标记，不可绕过 SafetyGate 工具审批。",
            string.IsNullOrWhiteSpace(channel.SecretRef) ? "无签名密钥引用" : $"SecretRef: {channel.SecretRef}",
            false,
            false,
            false,
            true,
            false,
            Channel: channel);

    private static MeshSelectedDetail BuildTriggerDetail(AutomationTriggerRule trigger)
        => new(
            $"trigger:{trigger.RuleId}",
            "trigger",
            $"触发规则 · {trigger.Name}",
            $"{trigger.SourceKind} : {trigger.EventPattern} -> {trigger.TargetAgentId.Value}",
            trigger.RuleId,
            "ExternalAgent · SafetyGate",
            "自动触发同样受 SafetyGate 污点隔离保护，高风险工具执行仍需显式授权。",
            trigger.WakeAgent ? "触发时自动唤醒目标智能体" : "仅投递给在线智能体",
            false,
            false,
            false,
            true,
            false,
            Trigger: trigger);

    private static MeshSelectedDetail BuildBackendDetail(AgentBackendKind kind, IReadOnlyList<RemoteExecutionTarget> targets)
    {
        var matching = targets.Where(t => t.Kind == kind).ToList();
        var (_, title, roleTag) = CanonicalBackends.FirstOrDefault(b => b.Kind == kind);
        var summary = matching.Count > 0
            ? string.Join(", ", matching.Select(t => $"{t.DisplayName} ({t.TargetId})"))
            : "当前尚未注册活跃目标";
        return new(
            $"backend:{kind}",
            "backend",
            $"执行后端 · {title ?? kind.ToString()}",
            roleTag ?? kind.ToString(),
            kind.ToString(),
            $"{matching.Count} 个可用目标",
            "Router 按请求 PreferredBackend 与 TargetId 路由并强制执行委派深度边界。",
            summary,
            false,
            false,
            false,
            false,
            true);
    }
}
