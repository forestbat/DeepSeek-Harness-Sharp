using Dsh.Boot;
using Dsh.Plugins;
using Dsh.RemoteHost;

namespace Dsh.Host;

/** Plugin metadata, broker permissions and execution settings backed by the installed plugin manager. */
internal sealed class HarnessRemotePluginsBackend(HarnessApp app, HarnessPluginManager manager) : IRemotePluginsBackend
{
    public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken)
    {
        var settings = HarnessSettings.Load(app.Home);
        var metadata = manager.GetInstalledPlugins(includePaths: false).ToDictionary(item => item.Package, StringComparer.Ordinal);
        return Task.FromResult<IReadOnlyList<RemotePluginInfo>>([.. manager.PackageNames.Order(StringComparer.Ordinal).Select(package =>
        {
            var setting = settings.Plugins.GetValueOrDefault(package);
            var permissions = setting?.Permissions ?? PluginPermissions.AllAllowed;
            var installed = metadata.TryGetValue(package, out var item) && item.Installed;
            return new RemotePluginInfo(package, installed ? manager.Describe(package) : "not-installed",
                installed && (setting?.Enabled ?? true),
                permissions.Read, permissions.Write, permissions.Network,
                setting?.Execution switch { PluginExecution.Host => "host", PluginExecution.Sandbox => "sandbox", _ => null },
                installed, item?.Form);
        })]);
    }

    public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PluginPermission>(permission, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
            throw new ArgumentException($"unknown plugin permission: {permission}", nameof(permission));
        return manager.SetPermissionAsync(package, parsed, allowed, cancellationToken);
    }

}
