using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace Dsh.Decentralized;

/** Real NIP-44 v2 encrypted payload implementation (secp256k1 ECDH + HKDF-SHA256 + ChaCha20 + HMAC-SHA256). */
public static class NostrNip44
{
    public const byte Version = 2;
    public const int ConversationKeyBytes = 32;
    public const int NonceBytes = 32;
    public const int MacBytes = 32;
    public const int MinPlaintextBytes = 1;
    public const int MaxPlaintextBytes = 65535;
    private const int ChaChaKeyBytes = 32;
    private const int ChaChaNonceBytes = 12;
    private const int MessageKeysBytes = ChaChaKeyBytes + ChaChaNonceBytes + MacBytes;
    private const int MinPaddedPayloadBytes = 1 + NonceBytes + 2 + 32 + MacBytes;
    private const int MaxPayloadBytes = 1 + NonceBytes + 2 + 65536 + MacBytes;
    private const int MinBase64Length = 132;
    private const int MaxBase64Length = 87472;
    private const int MinUnpadBufferLength = 2 + 32;

    private static readonly byte[] Nip44Salt = Encoding.UTF8.GetBytes("nip44-v2");
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static byte[] GetConversationKey(ReadOnlySpan<byte> senderPrivateKey32, ReadOnlySpan<byte> recipientPublicKey32)
    {
        var sharedX = NostrCrypto.ComputeEcdhSharedX(senderPrivateKey32, recipientPublicKey32);
        try
        {
            return HKDF.Extract(HashAlgorithmName.SHA256, sharedX, Nip44Salt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedX);
        }
    }

    public static string Encrypt(string plaintext, ReadOnlySpan<byte> conversationKey32, ReadOnlySpan<byte> nonce32 = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        if (conversationKey32.Length != ConversationKeyBytes)
            throw new ArgumentException("Conversation key must be 32 bytes.", nameof(conversationKey32));
        if (!nonce32.IsEmpty && nonce32.Length != NonceBytes)
            throw new ArgumentException("NIP-44 nonce must be 32 bytes when provided.", nameof(nonce32));

        var utf8 = Encoding.UTF8.GetBytes(plaintext);
        if (utf8.Length < MinPlaintextBytes || utf8.Length > MaxPlaintextBytes)
            throw new ArgumentOutOfRangeException(nameof(plaintext), $"NIP-44 plaintext must be between {MinPlaintextBytes} and {MaxPlaintextBytes} UTF-8 bytes.");

        var nonce = nonce32.Length == NonceBytes ? nonce32.ToArray() : RandomNumberGenerator.GetBytes(NonceBytes);
        var (chachaKey, chachaNonce, hmacKey) = DeriveMessageKeys(conversationKey32, nonce);
        var padded = Pad(utf8);
        var ciphertext = new byte[padded.Length];

        try
        {
            ApplyChaCha20(chachaKey, chachaNonce, padded, ciphertext);
            var mac = ComputeMac(hmacKey, nonce, ciphertext);
            var payload = new byte[1 + NonceBytes + ciphertext.Length + MacBytes];
            payload[0] = Version;
            nonce.CopyTo(payload, 1);
            ciphertext.CopyTo(payload, 1 + NonceBytes);
            mac.CopyTo(payload, 1 + NonceBytes + ciphertext.Length);
            return Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chachaKey);
            CryptographicOperations.ZeroMemory(chachaNonce);
            CryptographicOperations.ZeroMemory(hmacKey);
            CryptographicOperations.ZeroMemory(padded);
            CryptographicOperations.ZeroMemory(utf8);
        }
    }

    public static string Decrypt(string base64Payload, ReadOnlySpan<byte> conversationKey32)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(base64Payload);
        if (conversationKey32.Length != ConversationKeyBytes)
            throw new ArgumentException("Conversation key must be 32 bytes.", nameof(conversationKey32));
        if (base64Payload[0] == '#')
            throw new CryptographicException("Unsupported NIP-44 encrypted payload encoding.");
        if (base64Payload.Length < MinBase64Length || base64Payload.Length > MaxBase64Length)
            throw new CryptographicException("Invalid NIP-44 base64 payload length.");

        var raw = Convert.FromBase64String(base64Payload);
        if (raw.Length < MinPaddedPayloadBytes || raw.Length > MaxPayloadBytes)
            throw new CryptographicException("Invalid NIP-44 decoded payload length.");
        if (raw[0] != Version)
            throw new CryptographicException($"Unsupported NIP-44 version '{raw[0]}'.");

        var nonce = raw.AsSpan(1, NonceBytes);
        var ciphertextLength = raw.Length - 1 - NonceBytes - MacBytes;
        var ciphertext = raw.AsSpan(1 + NonceBytes, ciphertextLength);
        var mac = raw.AsSpan(raw.Length - MacBytes, MacBytes);

        var (chachaKey, chachaNonce, hmacKey) = DeriveMessageKeys(conversationKey32, nonce);
        var padded = new byte[ciphertextLength];
        try
        {
            var expectedMac = ComputeMac(hmacKey, nonce, ciphertext);
            if (!CryptographicOperations.FixedTimeEquals(mac, expectedMac))
                throw new CryptographicException("NIP-44 HMAC verification failed.");

            ApplyChaCha20(chachaKey, chachaNonce, ciphertext, padded);
            return Unpad(padded);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chachaKey);
            CryptographicOperations.ZeroMemory(chachaNonce);
            CryptographicOperations.ZeroMemory(hmacKey);
            CryptographicOperations.ZeroMemory(padded);
        }
    }

    internal static int CalculatePaddedLength(int unpaddedLen)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(unpaddedLen, MinPlaintextBytes);
        if (unpaddedLen <= 32)
            return 32;
        var nextPower = 1 << (BitOperations.Log2((uint)(unpaddedLen - 1)) + 1);
        var chunk = nextPower <= 256 ? 32 : nextPower / 8;
        return chunk * (((unpaddedLen - 1) / chunk) + 1);
    }

    private static (byte[] ChaChaKey, byte[] ChaChaNonce, byte[] HmacKey) DeriveMessageKeys(
        ReadOnlySpan<byte> conversationKey32,
        ReadOnlySpan<byte> nonce32)
    {
        var expanded = new byte[MessageKeysBytes];
        try
        {
            HKDF.Expand(HashAlgorithmName.SHA256, conversationKey32, expanded, nonce32);
            var chachaKey = expanded[..ChaChaKeyBytes];
            var chachaNonce = expanded[ChaChaKeyBytes..(ChaChaKeyBytes + ChaChaNonceBytes)];
            var hmacKey = expanded[(ChaChaKeyBytes + ChaChaNonceBytes)..];
            return (chachaKey, chachaNonce, hmacKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expanded);
        }
    }

    private static void ApplyChaCha20(byte[] key, byte[] nonce, ReadOnlySpan<byte> input, byte[] output)
    {
        var engine = new ChaCha7539Engine();
        engine.Init(forEncryption: true, new ParametersWithIV(new KeyParameter(key), nonce));
        var inputArray = input.ToArray();
        try
        {
            engine.ProcessBytes(inputArray, 0, inputArray.Length, output, 0);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(inputArray);
        }
    }

    private static byte[] ComputeMac(byte[] hmacKey, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext)
    {
        var message = new byte[nonce.Length + ciphertext.Length];
        nonce.CopyTo(message.AsSpan(0));
        ciphertext.CopyTo(message.AsSpan(nonce.Length));
        return HMACSHA256.HashData(hmacKey, message);
    }

    private static byte[] Pad(byte[] plaintext)
    {
        var paddedLen = CalculatePaddedLength(plaintext.Length);
        var result = new byte[2 + paddedLen];
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(0, 2), (ushort)plaintext.Length);
        plaintext.CopyTo(result, 2);
        return result;
    }

    private static string Unpad(byte[] padded)
    {
        if (padded.Length < MinUnpadBufferLength)
            throw new CryptographicException("Invalid NIP-44 padded length.");
        var unpaddedLen = BinaryPrimitives.ReadUInt16BigEndian(padded.AsSpan(0, 2));
        if (unpaddedLen < MinPlaintextBytes || unpaddedLen > MaxPlaintextBytes)
            throw new CryptographicException("Invalid NIP-44 unpadded plaintext length.");
        var expectedPaddedLen = 2 + CalculatePaddedLength(unpaddedLen);
        if (padded.Length != expectedPaddedLen)
            throw new CryptographicException("Invalid NIP-44 padding structure.");
        if (padded.AsSpan(2 + unpaddedLen).ContainsAnyExcept((byte)0))
            throw new CryptographicException("Invalid non-zero bytes in NIP-44 padding.");
        try
        {
            return StrictUtf8.GetString(padded, 2, unpaddedLen);
        }
        catch (DecoderFallbackException error)
        {
            throw new CryptographicException("Invalid UTF-8 plaintext in NIP-44 payload.", error);
        }
    }
}
