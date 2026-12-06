using Dsh.Plugins;

namespace Dsh.Decentralized;

[DshPluginSettings]
public sealed record DecentralizedOptions
{
    /// <summary>Configured relay WebSocket URLs for decentralized discovery and messaging.</summary>
    public List<string> Relays { get; init; } = [];

    /// <summary>When true, outbound relay connections are restricted to private/loopback or explicitly allowed relays.</summary>
    public bool PrivateRelaysOnly { get; init; } = true;

    /// <summary>Whitelist of explicitly allowed relay URLs.</summary>
    public List<string> AllowedRelays { get; init; } = [];

    /// <summary>Relative path under HarnessHome where the decentralized identity keypair file is stored.</summary>
    public string KeypairFile { get; init; } = "decentralized/identity.json";

    /// <summary>Maximum inbound messages accepted per sender pubkey per minute.</summary>
    public int RateLimitPerMinute { get; init; } = 60;

    /// <summary>Replay protection window duration in seconds.</summary>
    public int ReplayWindowSeconds { get; init; } = 300;

    /// <summary>Timeout in milliseconds for relay discovery and publish round-trips.</summary>
    public int DiscoveryTimeoutMs { get; init; } = 5000;

    /// <summary>Optional default local AgentId bound to inbound decentralized direct messages.</summary>
    public string? DefaultAgentId { get; init; }
}
