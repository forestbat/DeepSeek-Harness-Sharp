using Dsh.Boot;
using Dsh.Plugins;
using Dsh.Workspace;
using Dsh.Runtime;

namespace Dsh.Gui.Services;

/** Shared settings-file mutations without a slash command; session commands run through HostChatSession. */
public sealed class SettingsFacade(Context ctx, HarnessHome home, FleetWorkspace? workspace = null)
{
    private readonly Lock _secretsGate = new();
    private string?[] _networkSecrets = [];
    private IWorkspaceServices Services => ctx.Get<IWorkspaceProvider>(IWorkspaceProvider.ServiceName)!
            .Create(home, GuiSettings.RemoteClientName);

    public event Action? Changed;

    public string SettingsPath => Path.Combine(home.Root, "settings.yaml");

    public HarnessSettings Load()
    {
        var settings = HarnessSettings.Load(home);
        var secrets = new List<string?> { settings.Network?.OutboundProxy?.Url, settings.Network?.OutboundProxy?.ProbeUrl };
        foreach (var machine in settings.Fleet?.Machines ?? [])
        {
            secrets.Add(machine.Password);
            secrets.Add(machine.Proxy);
            secrets.Add(machine.OutboundTunnel?.ProxyUrl);
        }
        lock (_secretsGate)
            _networkSecrets = [.. secrets];
        return settings;
    }

    internal IReadOnlyDictionary<string, PluginSetting> ReadPluginSettings()
        => HarnessSettings.Load(home).Plugins;

    public void UpdateSafety(bool autoApprove, IReadOnlyDictionary<string, PermissionMatcher> blacklist,
        IReadOnlyDictionary<string, PermissionMatcher> whitelist)
    {
        var settings = Load();
        settings.Safety = new SafetySettings
        {
            AutoApprove = autoApprove,
            Blacklist = new(blacklist),
            Whitelist = new(whitelist),
        };
        settings.Save(home);
        Changed?.Invoke();
    }

    /** Persist the baseline without changing the explicit borrowed selection. */
    public void UpdateOutboundProxy(OutboundProxySettings proxy)
    {
        HarnessSettings.SaveOutboundProxy(home, proxy, OutboundProxy.FromContext(ctx));
        Changed?.Invoke();
    }

    public async Task UpdateOutboundProxyAsync(OutboundProxySettings proxy, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        UpdateOutboundProxy(proxy);
        await ReloadLocalHostsAsync(cancellationToken);
    }

    public void UpdateExternalEditors(IReadOnlyList<ExternalEditorDefinition> editors)
    {
        var settings = Load();
        settings.ExternalEditor = [.. editors];
        settings.Save(home);
        Changed?.Invoke();
    }

    public IReadOnlyList<string> BorrowedOutboundMachines()
        => Services.Store.Load().Machines
            .Where(machine => !machine.IsLocal && machine.OutboundTunnel is not null)
            .Select(machine => machine.Name).Order(StringComparer.Ordinal).ToArray();

    internal string RedactNetworkError(string detail)
    {
        string?[] secrets;
        lock (_secretsGate)
            secrets = _networkSecrets;
        return OutboundProxy.Redact(detail, secrets);
    }

    public IWorkspaceProxyProbe CreateProxyProbe()
        => (workspace?.Services ?? Services).CreateProxyProbe();

    public async Task SelectBorrowedOutboundAsync(string? machine, CancellationToken cancellationToken)
    {
        await Services.SelectBorrowedOutboundAsync(machine, cancellationToken);
        Changed?.Invoke();
        await ReloadLocalHostsAsync(cancellationToken);
    }

    public Task<ProxyProbeResult> ProbeBorrowedOutboundAsync(string machine, Guid operationId, CancellationToken cancellationToken)
        => Services.ProbeBorrowedOutboundAsync(machine, operationId, cancellationToken);

    private Task ReloadLocalHostsAsync(CancellationToken cancellationToken)
        => workspace?.ReloadLocalOutboundAsync(home.Root, cancellationToken) ?? Task.CompletedTask;

    /** 某个插件的参数段(例如 GUI 自己的外观/显卡设置); 合并已有键后写回。 */
    public void SavePluginParameters(string package, IReadOnlyDictionary<string, object?> parameters)
    {
        var settings = Load();
        var existing = settings.Plugins.GetValueOrDefault(package);
        var merged = new Dictionary<string, object?>(existing?.Parameters ?? [], StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
            merged[key] = value;
        settings.Plugins[package] = (existing ?? new PluginSetting()) with { Parameters = merged };
        settings.SavePlugins(home);
        Changed?.Invoke();
    }

}
