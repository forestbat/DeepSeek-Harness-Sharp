using YamlDotNet.Serialization;
using Dsh.Runtime;

namespace Dsh.Boot;

[YamlStaticContext]
[YamlSerializable(typeof(HarnessSettings))]
[YamlSerializable(typeof(ProviderSettings))]
[YamlSerializable(typeof(ProviderOptions))]
[YamlSerializable(typeof(ProviderModelSettings))]
[YamlSerializable(typeof(SubagentSettings))]
[YamlSerializable(typeof(SkillsSettings))]
[YamlSerializable(typeof(CompactionSettings))]
[YamlSerializable(typeof(SafetySettings))]
[YamlSerializable(typeof(McpServerSettings))]
[YamlSerializable(typeof(A2aSettings))]
[YamlSerializable(typeof(A2aRemoteSettings))]
[YamlSerializable(typeof(LoggingSettings))]
[YamlSerializable(typeof(StorageSettings))]
[YamlSerializable(typeof(ToolResultsSettings))]
[YamlSerializable(typeof(SessionStoreSettings))]
[YamlSerializable(typeof(FleetSettings))]
[YamlSerializable(typeof(MachineSettings))]
[YamlSerializable(typeof(OutboundTunnelSettings))]
[YamlSerializable(typeof(FleetDeploySettings))]
[YamlSerializable(typeof(NetworkSettings))]
[YamlSerializable(typeof(OutboundProxySettings))]
[YamlSerializable(typeof(SandboxSettings))]
[YamlSerializable(typeof(ScriptsSettings))]
[YamlSerializable(typeof(ScriptPermissions))]
[YamlSerializable(typeof(PermissionRules))]
[YamlSerializable(typeof(PermissionMatcher))]
[YamlSerializable(typeof(ToolsSettings))]
[YamlSerializable(typeof(ExternalEditorDefinition))]
[YamlSerializable(typeof(HostShareSettings))]
[YamlSerializable(typeof(MeshSettings))]
[YamlSerializable(typeof(CustomAgentAdapterSettings))]
[YamlSerializable(typeof(LatestReminderSettings))]
public partial class DshYamlStaticContext : StaticContext
{
}
