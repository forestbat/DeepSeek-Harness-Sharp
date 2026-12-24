using Dsh.RemoteHost.Rpc;

namespace Dsh.RemoteHost;

/** Client implementation of the optional SessionEditing domain. */
public sealed class RemoteSessionEditingClient : IWorkspaceSessionEditing
{
    private readonly RemoteHostClient _host;
    private readonly ISessionEditingRpc _rpc;

    internal RemoteSessionEditingClient(RemoteHostClient host, ISessionEditingRpc rpc)
    {
        _host = host;
        _rpc = rpc;
    }

    public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken = default)
        => _rpc.ExecuteCommandAsync(new RemoteCommandRequest(sessionId, line), cancellationToken);

    public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken = default)
        => _rpc.ListCommandsAsync(new RemoteCommandRequest(sessionId, string.Empty), cancellationToken);

    public async Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken = default)
        => await _rpc.RenameAsync(new RemoteSessionRenameRequest(sessionId, title), cancellationToken).ConfigureAwait(false);

    public async Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
        => await _rpc.DeleteAsync(new RemoteSessionRef(sessionId), cancellationToken).ConfigureAwait(false);

    public async Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken = default)
        => await _rpc.SetApprovalPolicyAsync(new RemoteSessionPolicyRequest(sessionId, policy), cancellationToken).ConfigureAwait(false);

    public Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(string sessionId, CancellationToken cancellationToken = default)
        => _rpc.SessionTimelineAsync(new RemoteSessionRef(sessionId), cancellationToken);

    public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken = default)
        => _rpc.ListSubagentsAsync(new RemoteSessionRef(rootSessionId), cancellationToken);

    public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken = default)
        => _rpc.SearchSessionsAsync(new RemoteSessionSearchRequest(query, limit), cancellationToken);

    public Task<RemoteInboxMutationResult> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken = default)
    {
        if (!_host.Supports(SessionEditingProtocol.InboxCapability))
            throw new NotSupportedException("The target Host does not support session.inbox; upgrade it to edit queued messages.");
        return _rpc.EditQueuedMessageAsync(new RemoteInboxEditRequest(sessionId, messageId, text), cancellationToken);
    }

    public Task<RemoteInboxMutationResult> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken = default)
    {
        if (!_host.Supports(SessionEditingProtocol.InboxCapability))
            throw new NotSupportedException("The target Host does not support session.inbox; upgrade it to cancel queued messages.");
        return _rpc.CancelQueuedMessageAsync(new RemoteInboxCancelRequest(sessionId, messageId), cancellationToken);
    }

    public Task<RemoteSessionSummary> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn = null, bool? manualUnread = null, CancellationToken cancellationToken = default)
    {
        if (!_host.Supports(SessionEditingProtocol.ReadStateCapability))
            throw new NotSupportedException("The target Host does not support session.readState; upgrade it to sync read/unread state.");
        return _rpc.SetSessionReadStateAsync(new RemoteSessionReadStateRequest(sessionId, acknowledgeThroughTurn, manualUnread), cancellationToken);
    }
}
