using System.ComponentModel;
using YamlDotNet.Serialization;

namespace Dsh.Boot;

/** Encrypted peer-to-peer host share configuration; disabled and loopback-only by default. */
public sealed class HostShareSettings
{
    public const string LoopbackScope = "loopback";
    public const string LanScope = "lan";

    /** 是否随宿主自动启用点对点共享监听。 */
    [DefaultValue(false)]
    [YamlMember(Alias = "enabled")]
    public bool Enabled { get; set; }

    /** 监听范围（loopback 或 lan）。 */
    [DefaultValue(LoopbackScope)]
    [YamlMember(Alias = "listen_scope")]
    public string ListenScope { get; set; } = LoopbackScope;
}
