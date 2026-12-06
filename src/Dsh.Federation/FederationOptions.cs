using Dsh.Plugins;

namespace Dsh.Federation;

[DshPluginSettings]
public sealed record FederationOptions
{
    /// <summary>Local decentralized identifier (did:web or did:plc) for federated publishing.</summary>
    public string? Did { get; init; }

    /// <summary>Local federated handle used for ATProto and WebFinger discovery.</summary>
    public string? Handle { get; init; }

    /// <summary>Primary Personal Data Server (PDS) or directory base URL.</summary>
    public string? PdsEndpoint { get; init; }

    /// <summary>PLC directory base URL used when resolving did:plc identifiers.</summary>
    public string PlcDirectoryEndpoint { get; init; } = "https://plc.directory";

    /// <summary>Configured third-party labeler and verifier endpoints.</summary>
    public List<string> LabelerEndpoints { get; init; } = [];

    /// <summary>Additional federated directory or AppView endpoints queried during discovery.</summary>
    public List<string> DirectoryEndpoints { get; init; } = [];

    /// <summary>ActivityPub Actor URI exposed for structured server-to-server task dispatch.</summary>
    public string? ActivityPubActorUri { get; init; }

    /// <summary>Relative HTTP path for the ActivityPub inbox endpoint.</summary>
    public string ActivityPubInboxPath { get; init; } = "/ap/inbox";

    /// <summary>Relative HTTP path for the ActivityPub outbox endpoint.</summary>
    public string ActivityPubOutboxPath { get; init; } = "/ap/outbox";

    /// <summary>When true, outbound HTTP requests are restricted to loopback or private network endpoints.</summary>
    public bool PrivateEndpointsOnly { get; init; } = false;

    /// <summary>Timeout in milliseconds for federated HTTP and XRPC requests.</summary>
    public int RequestTimeoutMs { get; init; } = 5000;

    /// <summary>Optional default local AgentId targeted by inbound federated messages.</summary>
    public string? DefaultAgentId { get; init; }
}
