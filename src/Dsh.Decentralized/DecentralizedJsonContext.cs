using System.Text.Json.Serialization;
using Dsh.Federation.Core;

namespace Dsh.Decentralized;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(NostrEvent))]
[JsonSerializable(typeof(NostrFilter))]
[JsonSerializable(typeof(NostrAgentCardPayload))]
[JsonSerializable(typeof(NostrWotEndorsementPayload))]
[JsonSerializable(typeof(NostrWotRevocationPayload))]
[JsonSerializable(typeof(NostrDirectMessagePayload))]
[JsonSerializable(typeof(DecentralizedIdentityDocument))]
[JsonSerializable(typeof(HybridSigningPublicKeyDto))]
[JsonSerializable(typeof(HybridEncryptionPublicKeyDto))]
[JsonSerializable(typeof(HybridSignatureDto))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(IReadOnlyList<int>))]
[JsonSerializable(typeof(IReadOnlyList<IReadOnlyList<string>>))]
internal sealed partial class DecentralizedJsonContext : JsonSerializerContext
{
}
