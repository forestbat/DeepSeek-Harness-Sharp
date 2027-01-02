using System.Text.Json.Serialization;

namespace Dsh.Core;

[JsonConverter(typeof(JsonStringEnumConverter<AgentDiscoverySource>))]
public enum AgentDiscoverySource
{
    Persistent,
    AcpSession,
    TerminalPty,
    HarnessSession,
    Subagent,
    LocalInstance,
    SpacePeer,
    LanPeer,
    ExternalMux,
    A2aRemote,
}

[JsonConverter(typeof(JsonStringEnumConverter<AgentDiscoveryScope>))]
public enum AgentDiscoveryScope
{
    All,
    Host,
    LocalMachine,
    Lan,
    Space,
}

public sealed record AgentDiscoveryQuery(
    string? Query = null,
    string? Kind = null,
    AgentLifecycleState? State = null,
    AgentDiscoveryScope Scope = AgentDiscoveryScope.All,
    string? Cwd = null,
    string? SpaceId = null,
    bool IncludeExited = false,
    int Limit = 100);

public sealed record AgentDiscoveryEntry(
    string EntryId,
    string Name,
    AgentDiscoverySource Source,
    string AgentKind,
    string Mode,
    AgentLifecycleState State,
    string? SessionId = null,
    AgentId? AgentId = null,
    string? TargetId = null,
    string? MachineId = null,
    string? SpaceId = null,
    string? Cwd = null,
    string? RepoRoot = null,
    string? GitBranch = null,
    int ChangedFilesCount = 0,
    IReadOnlyList<string>? Capabilities = null,
    string? Description = null,
    string? Endpoint = null,
    long UpdatedAt = 0);

public sealed record AgentOutputSnapshot(
    string TargetId,
    AgentDiscoverySource Source,
    AgentLifecycleState State,
    bool TurnCompleted,
    IReadOnlyList<string> Lines,
    long NextCursor = 0,
    long UpdatedAt = 0,
    string? Summary = null);

public sealed record LanPeerBeacon(
    string NodeId,
    string DisplayName,
    string Endpoint,
    int Port,
    string? CapabilitiesDigest = null,
    long SeenAt = 0);

public sealed record LocalHostInstanceRecord(
    string InstanceId,
    int Pid,
    string HomePath,
    string EndpointPath,
    string? Label = null,
    long StartedAt = 0);

public sealed record HostBoardMessageInfo(
    string Id,
    long Seq,
    long Timestamp,
    string From,
    string To,
    string Kind,
    string Body,
    string? ReplyTo = null);

public sealed record HostBoardClaimInfo(
    string Id,
    string Owner,
    string Path,
    int StartLine,
    int EndLine,
    string Intent,
    long Timestamp,
    long ExpiresAt);

public sealed record HostBoardSnapshot(
    string BoardId,
    IReadOnlyList<HostBoardMessageInfo> Messages,
    IReadOnlyList<HostBoardClaimInfo> Claims,
    long Cursor,
    bool HasMore);

public sealed record HostBoardReadRequest(
    string? BoardId = null,
    long Since = 0,
    int Limit = 50);

public sealed record HostBoardPostRequest(
    string To,
    string Kind,
    string Body,
    string? BoardId = null,
    string? SenderId = null,
    string? ReplyTo = null);

public sealed record RemoteMeshReadRequest(
    string TargetId,
    long AfterSeq = 0,
    int MaxLines = 120);

public sealed record RemoteMeshWaitRequest(
    string TargetId,
    int TimeoutMs = 30_000);

public sealed record RemoteMeshDispatchRequest(
    string AgentKind,
    string? Mode = null,
    string? Cwd = null,
    string? Prompt = null,
    string? Name = null,
    string? TargetId = null,
    string? AgentId = null,
    string? WorktreeBranch = null,
    string? WorktreePath = null,
    string? WorktreeStartPoint = null,
    bool WaitForCompletion = false,
    int WaitTimeoutMs = 120_000);
