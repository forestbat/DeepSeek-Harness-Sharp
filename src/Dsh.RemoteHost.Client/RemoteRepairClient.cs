using Dsh.RemoteHost.Rpc;
using Dsh.Workspace;

namespace Dsh.RemoteHost;

/** 客户端侧的会话库修复: 转发给宿主, 动作本体在宿主里。 */
public sealed class RemoteRepairClient(IRepairRpc rpc) : IWorkspaceRepair
{
    public Task<RemoteRepairResult> ImportAsync(string? directory = null, CancellationToken cancellationToken = default)
        => rpc.ImportAsync(new RemoteRepairRequest(null, directory), cancellationToken);

    public Task<RemoteRepairResult> ExportAsync(string sessionId, string? directory = null, CancellationToken cancellationToken = default)
        => rpc.ExportAsync(new RemoteRepairRequest(sessionId, directory), cancellationToken);
}
