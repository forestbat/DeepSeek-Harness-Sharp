using System.Security.Cryptography;
using System.Text.Json;

namespace Dsh.Decentralized;

public sealed record UnwrappedNostrMessage(NostrEvent Rumor, string SenderPubKeyHex, long SealCreatedAt);

/** NIP-17 / NIP-59 three-layer Gift Wrap envelope (unsigned Rumor -> signed Seal -> ephemeral signed GiftWrap). */
public static class NostrGiftWrap
{
    private const int MaxTimestampJitterSeconds = 172_800;

    public static NostrEvent Wrap(
        NostrKeyPair sender,
        string recipientPubKeyOrNpub,
        int rumorKind,
        string rumorContent,
        IReadOnlyList<IReadOnlyList<string>>? rumorTags = null,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(rumorContent);

        var recipientHex = NostrCrypto.ResolveHexPubKey(recipientPubKeyOrNpub);
        var recipientBytes = Convert.FromHexString(recipientHex);
        var nowSec = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();

        var tags = rumorTags ?? [["p", recipientHex]];
        var rumor = NostrEvent.CreateUnsigned(sender.PublicKeyHex, nowSec, rumorKind, tags, rumorContent);
        var rumorJson = JsonSerializer.Serialize(rumor, DecentralizedJsonContext.Default.NostrEvent);

        var sealKey = NostrNip44.GetConversationKey(sender.PrivateKey, recipientBytes);
        string sealContent;
        try
        {
            sealContent = NostrNip44.Encrypt(rumorJson, sealKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sealKey);
        }
        var seal = NostrEvent.CreateSigned(sender, RandomizedPastTimestamp(nowSec), NostrKinds.Seal, [], sealContent);
        var sealJson = JsonSerializer.Serialize(seal, DecentralizedJsonContext.Default.NostrEvent);

        var ephemeral = NostrCrypto.GenerateKeyPair();
        var wrapKey = NostrNip44.GetConversationKey(ephemeral.PrivateKey, recipientBytes);
        try
        {
            var wrapContent = NostrNip44.Encrypt(sealJson, wrapKey);
            return NostrEvent.CreateSigned(
                ephemeral,
                RandomizedPastTimestamp(nowSec),
                NostrKinds.GiftWrap,
                [["p", recipientHex]],
                wrapContent);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
            CryptographicOperations.ZeroMemory(ephemeral.PrivateKey);
        }
    }

    public static UnwrappedNostrMessage Unwrap(NostrKeyPair recipient, NostrEvent giftWrap)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(giftWrap);
        if (giftWrap.Kind != NostrKinds.GiftWrap)
            throw new CryptographicException($"Expected NIP-59 GiftWrap kind {NostrKinds.GiftWrap}, got {giftWrap.Kind}.");
        if (!giftWrap.VerifySignature())
            throw new CryptographicException("GiftWrap BIP-340 signature verification failed.");

        var ephemeralPubBytes = Convert.FromHexString(giftWrap.PubKey);
        var wrapKey = NostrNip44.GetConversationKey(recipient.PrivateKey, ephemeralPubBytes);
        string sealJson;
        try
        {
            sealJson = NostrNip44.Decrypt(giftWrap.Content, wrapKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrapKey);
        }

        var seal = JsonSerializer.Deserialize(sealJson, DecentralizedJsonContext.Default.NostrEvent)
            ?? throw new CryptographicException("Malformed NIP-59 seal event.");
        if (seal.Kind != NostrKinds.Seal)
            throw new CryptographicException($"Expected NIP-59 Seal kind {NostrKinds.Seal}, got {seal.Kind}.");
        if (seal.Tags is null || seal.Tags.Count != 0)
            throw new CryptographicException("NIP-59 Seal event tags must be empty.");
        if (!seal.VerifySignature())
            throw new CryptographicException("Seal BIP-340 signature verification failed.");

        var senderPubBytes = Convert.FromHexString(seal.PubKey);
        var sealKey = NostrNip44.GetConversationKey(recipient.PrivateKey, senderPubBytes);
        string rumorJson;
        try
        {
            rumorJson = NostrNip44.Decrypt(seal.Content, sealKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sealKey);
        }

        var rumor = JsonSerializer.Deserialize(rumorJson, DecentralizedJsonContext.Default.NostrEvent)
            ?? throw new CryptographicException("Malformed NIP-17 rumor event.");
        if (!rumor.VerifyRumorId())
            throw new CryptographicException("Rumor event ID verification failed.");
        if (!string.Equals(rumor.PubKey, seal.PubKey, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException("Rumor pubkey does not match outer Seal pubkey.");

        return new UnwrappedNostrMessage(rumor, seal.PubKey.ToLowerInvariant(), seal.CreatedAt);
    }

    private static long RandomizedPastTimestamp(long nowSeconds)
    {
        var offset = RandomNumberGenerator.GetInt32(0, MaxTimestampJitterSeconds);
        return Math.Max(0, nowSeconds - offset);
    }
}
