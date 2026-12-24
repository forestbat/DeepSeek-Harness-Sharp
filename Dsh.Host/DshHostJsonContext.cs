using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Dsh.Core;
using Dsh.Llm;

namespace Dsh.Host;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AgentDiscoveryEntry))]
[JsonSerializable(typeof(IReadOnlyList<AgentDiscoveryEntry>))]
[JsonSerializable(typeof(AgentOutputSnapshot))]
[JsonSerializable(typeof(AgentExecutionSnapshot))]
[JsonSerializable(typeof(AgentDeliveryResult))]
[JsonSerializable(typeof(LanPeerBeacon))]
[JsonSerializable(typeof(IReadOnlyList<LanPeerBeacon>))]
[JsonSerializable(typeof(HostBoardSnapshot))]
[JsonSerializable(typeof(HostBoardMessageInfo))]
[JsonSerializable(typeof(HostBoardClaimInfo))]
[JsonSerializable(typeof(IReadOnlyList<HostBoardClaimInfo>))]
[JsonSerializable(typeof(CollaborationRoom))]
[JsonSerializable(typeof(IReadOnlyList<CollaborationRoom>))]
[JsonSerializable(typeof(RoomMessage))]
[JsonSerializable(typeof(IReadOnlyList<RoomMessage>))]
[JsonSerializable(typeof(JsonObject))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class DshHostJsonContext : JsonSerializerContext;
