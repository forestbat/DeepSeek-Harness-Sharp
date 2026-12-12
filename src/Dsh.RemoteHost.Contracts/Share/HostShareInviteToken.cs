using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dsh.RemoteHost.Share;

/**
 * 邀请码里装的东西: 空间、一次性凭据与签发者。
 * 客户端拿到别人的邀请码时, 不必先连上宿主就能知道这是哪个空间、是不是发给这台宿主。
 */
public sealed record HostShareInviteTokenPayload(string SpaceId, string InviteId, string Secret, string OwnerNodeId, string Endpoint);

/**
 * 邀请码的紧凑编码: `dshshare1:` 前缀加 base64url。
 * 宿主签发(`host share invite`), 客户端在首次握手里原样回传, 由宿主侧兑现成成员资格。
 */
public static class HostShareInviteTokens
{
    private const string Prefix = "dshshare1:";

    public static string Encode(HostShareInviteTokenPayload payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, HostShareInviteTokenJsonContext.Default.HostShareInviteTokenPayload);
        return $"{Prefix}{Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_')}";
    }

    public static HostShareInviteTokenPayload Decode(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(Prefix, StringComparison.Ordinal))
            throw new FormatException("Invalid host share invite token prefix.");
        var encoded = token[Prefix.Length..].Replace('-', '+').Replace('_', '/');
        var padded = (encoded.Length % 4) switch { 2 => $"{encoded}==", 3 => $"{encoded}=", 0 => encoded, _ => throw new FormatException("Invalid invite token encoding.") };
        return JsonSerializer.Deserialize(Convert.FromBase64String(padded), HostShareInviteTokenJsonContext.Default.HostShareInviteTokenPayload)
            ?? throw new FormatException("Invite token payload is empty.");
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(HostShareInviteTokenPayload))]
internal partial class HostShareInviteTokenJsonContext : JsonSerializerContext;