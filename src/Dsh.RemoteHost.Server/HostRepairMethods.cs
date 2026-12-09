using Dsh.RemoteHost.Rpc;

namespace Dsh.RemoteHost;

/** host.repair.*: 会话库的导入/导出。动作本体在宿主里, 这里只做鉴权与转发。 */
internal sealed class HostRepairMethods(IRepairBackend backend, Action ensureAuthenticated) : IRepairRpc
{
    public Task<RemoteRepairResult> ImportAsync(RemoteRepairRequest request, CancellationToken cancellationToken)
    {
        ensureAuthenticated();
        return backend.RepairImportAsync(request.Directory, cancellationToken);
    }

    public Task<RemoteRepairResult> ExportAsync(RemoteRepairRequest request, CancellationToken cancellationToken)
    {
        ensureAuthenticated();
        return backend.RepairExportAsync(request.SessionId, request.Directory, cancellationToken);
    }
}
