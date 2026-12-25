using Dsh.Boot;
using Dsh.Plugins;
using Dsh.RemoteHost;

namespace Dsh.Host;

/** Plugin metadata, broker permissions and execution settings backed by the installed plugin manager's coherent snapshot. */
internal sealed class HarnessRemotePluginsBackend(HarnessPluginManager manager) : IRemotePluginsBackend
{
    public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<RemotePluginInfo>>([.. manager.GetPluginSummaries(cancellationToken).Select(summary =>
        {
            var permissions = summary.Permissions ?? PluginPermissions.AllAllowed;
            return new RemotePluginInfo(
                summary.Package,
                summary.Description ?? "",
                summary.Enabled,
                permissions.Read,
                permissions.Write,
                permissions.Network,
                summary.Execution switch
                {
                    PluginExecution.Host => "host",
                    PluginExecution.Sandbox => "sandbox",
                    _ => null,
                },
                summary.Installed);
        })]);
    }

    public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PluginPermission>(permission, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"unknown plugin permission: {permission}", nameof(permission));
        return manager.SetPermissionAsync(package, parsed, allowed, cancellationToken);
    }
}
