using Dsh.Runtime.Events;

namespace Dsh.Plugins;

/** An external settings document change observed for one TypeScript plugin namespace. */
public sealed record PluginHostSettingsChangedNotification(
    string Package,
    string Namespace,
    string Revision,
    string ValueJson) : INotification
{
    public static string EventName => "plugin-host/settings-changed";
}
