using YamlDotNet.Serialization;

namespace Dsh.Boot;

/**
 * settings.yaml 的 fleet 段: 机器清单与远端自动部署偏好, GUI、`dsharp machine|session|doctor` 与 WebBridge 共用。
 * 隐式的本机(local)不写在这里; 读写与校验见 Dsh.Fleet.MachineStore, 省略的字段取默认值。
 */
public sealed class FleetSettings
{
    /** 一次操作的时限(建连或一次性操作)的默认秒数。 */
    public const int DefaultTimeoutSeconds = 30;

    [YamlMember(Alias = "machines")]
    public List<MachineSettings> Machines { get; set; } = [];

    [YamlMember(Alias = "deploy")]
    public FleetDeploySettings? Deploy { get; set; }

    /** 一次操作的时限秒数(建连: ssh 认证、握手、host.info 与初始投影; 一次性操作: 诊断一步、出口探测、远端命令); 省略取默认 30。 */
    [YamlMember(Alias = "timeout_seconds")]
    public int? TimeoutSeconds { get; set; }

    /** 连续失败(建连报错或心跳超时)达到该次数就停止重连, 等用户手动重试; 0 表示不限。正常断开不计入。 */
    [YamlMember(Alias = "reconnect_max_attempts")]
    public int? ReconnectMaxAttempts { get; set; }

    /** 停下之后每隔多少秒再探一轮; 0 表示不再自己试、只等用户动作。 */
    [YamlMember(Alias = "reconnect_probe_seconds")]
    public int? ReconnectProbeSeconds { get; set; }

    /** machine_* 工具等一台机器连上的上限秒数; 连不上的机器不会把整个调用拖住。 */
    [YamlMember(Alias = "session_connect_wait_seconds")]
    public int? SessionConnectWaitSeconds { get; set; }

    /** machine_* 工具一次最多列出多少个会话。 */
    [YamlMember(Alias = "session_list_limit")]
    public int? SessionListLimit { get; set; }
}

/** 一台机器; kind 为 ssh、iroh 或 local, local 只用 name 与 harnessHome。 */
public sealed class MachineSettings
{
    [YamlMember(Alias = "name")]
    public string? Name { get; set; }

    [YamlMember(Alias = "kind")]
    public string? Kind { get; set; }

    [YamlMember(Alias = "host")]
    public string? Host { get; set; }

    [YamlMember(Alias = "port")]
    public int? Port { get; set; }

    [YamlMember(Alias = "user")]
    public string? User { get; set; }

    /** agent / key / password。 */
    [YamlMember(Alias = "auth")]
    public string? Auth { get; set; }

    [YamlMember(Alias = "keyPath")]
    public string? KeyPath { get; set; }

    /** ssh 的 ProxyCommand。 */
    [YamlMember(Alias = "proxy")]
    public string? Proxy { get; set; }

    /** 远端放 dsharp 的目录, 也是远端新会话的默认工作目录。 */
    [YamlMember(Alias = "remotePath")]
    public string? RemotePath { get; set; }

    /** 密码认证时的密码; settings.yaml 仅属主可读写。 */
    [YamlMember(Alias = "password")]
    public string? Password { get; set; }

    /** 该机器上 host 使用的 harness home; 留空 = 那台机器的默认解析。 */
    [YamlMember(Alias = "harnessHome")]
    public string? HarnessHome { get; set; }

    /** 额外的 ssh -o 选项(Key=Value), 排在内置选项之前。 */
    [YamlMember(Alias = "sshOptions")]
    public List<string>? SshOptions { get; set; }

    [YamlMember(Alias = "endpointId")]
    public string? EndpointId { get; set; }

    /** iroh 专用 relay 地址, 留空使用上游默认列表。 */
    [YamlMember(Alias = "relayUrls")]
    public List<string>? RelayUrls { get; set; }

    /** 本机 iroh-ssh 可执行文件路径; 留空时从 PATH 解析。 */
    [YamlMember(Alias = "irohExecutablePath")]
    public string? IrohExecutablePath { get; set; }

    /** 传给 iroh-ssh 的其他参数。 */
    [YamlMember(Alias = "irohArguments")]
    public string? IrohArguments { get; set; }

    /** Optional application egress borrowed through SSH, independent of the machine's SSH proxy. */
    [YamlMember(Alias = "outboundTunnel")]
    public OutboundTunnelSettings? OutboundTunnel { get; set; }

    /** kind 为 share 时: 对端空间 id(与 target 一样写进机器记录, 便于一眼看清共享范围)。 */
    [YamlMember(Alias = "space")]
    public string? Space { get; set; }

    /** kind 为 share 时: 一次性邀请 token; 加入后即可删除, 之后的成员资格由空间签名链维持。 */
    [YamlMember(Alias = "invite")]
    public string? Invite { get; set; }
}

/** Omitted fields do not enable an outbound tunnel. */
public sealed class OutboundTunnelSettings
{
    [YamlMember(Alias = "mode")]
    public string? Mode { get; set; }

    [YamlMember(Alias = "proxyUrl")]
    public string? ProxyUrl { get; set; }

    [YamlMember(Alias = "localPort")]
    public int? LocalPort { get; set; }
}

/** 远端自动部署偏好; 省略的字段取默认值(自动部署开启、官方发布地址、latest、下载位置 auto)。 */
public sealed class FleetDeploySettings
{
    [YamlMember(Alias = "autoDeploy")]
    public bool? AutoDeploy { get; set; }

    [YamlMember(Alias = "releaseBaseUrl")]
    public string? ReleaseBaseUrl { get; set; }

    /** latest 或发布标签(带不带 v 前缀均可)。 */
    [YamlMember(Alias = "releaseVersion")]
    public string? ReleaseVersion { get; set; }

    /** auto / client / server: 发布包在哪里下载。 */
    [YamlMember(Alias = "via")]
    public string? Via { get; set; }

    /** 远端下载发布包时用的代理。 */
    [YamlMember(Alias = "serverProxy")]
    public string? ServerProxy { get; set; }
}
