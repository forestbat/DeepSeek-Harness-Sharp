using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Dsh.Transport.Pqc;

public sealed record HybridEncryptionPublicKey(byte[] X25519PublicKey, byte[] MlKemPublicKey);

public sealed record HybridEncryptionKeyPair(
    byte[] X25519PrivateKey,
    byte[] X25519PublicKey,
    byte[] MlKemPrivateKey,
    byte[] MlKemPublicKey)
{
    private HybridEncryptionPublicKey? _cachedPublicKey;

    public HybridEncryptionPublicKey PublicKey
    {
        get
        {
            var cached = _cachedPublicKey;
            if (cached is not null
                && ReferenceEquals(cached.X25519PublicKey, X25519PublicKey)
                && ReferenceEquals(cached.MlKemPublicKey, MlKemPublicKey))
            {
                return cached;
            }

            var created = new HybridEncryptionPublicKey(X25519PublicKey, MlKemPublicKey);
            _cachedPublicKey = created;
            return created;
        }
    }

    public bool Equals(HybridEncryptionKeyPair? other)
        => other is not null
            && (ReferenceEquals(this, other)
                || (ReferenceEquals(X25519PrivateKey, other.X25519PrivateKey)
                    && ReferenceEquals(X25519PublicKey, other.X25519PublicKey)
                    && ReferenceEquals(MlKemPrivateKey, other.MlKemPrivateKey)
                    && ReferenceEquals(MlKemPublicKey, other.MlKemPublicKey)));

    public override int GetHashCode()
        => HashCode.Combine(X25519PrivateKey, X25519PublicKey, MlKemPrivateKey, MlKemPublicKey);
}

public sealed record HybridSigningPublicKey(byte[] Ed25519PublicKey, byte[] MlDsaPublicKey);

public sealed record HybridSigningKeyPair(
    byte[] Ed25519PrivateKey,
    byte[] Ed25519PublicKey,
    byte[] MlDsaPrivateKey,
    byte[] MlDsaPublicKey)
{
    private HybridSigningPublicKey? _cachedPublicKey;

    public HybridSigningPublicKey PublicKey
    {
        get
        {
            var cached = _cachedPublicKey;
            if (cached is not null
                && ReferenceEquals(cached.Ed25519PublicKey, Ed25519PublicKey)
                && ReferenceEquals(cached.MlDsaPublicKey, MlDsaPublicKey))
            {
                return cached;
            }

            var created = new HybridSigningPublicKey(Ed25519PublicKey, MlDsaPublicKey);
            _cachedPublicKey = created;
            return created;
        }
    }

    public bool Equals(HybridSigningKeyPair? other)
        => other is not null
            && (ReferenceEquals(this, other)
                || (ReferenceEquals(Ed25519PrivateKey, other.Ed25519PrivateKey)
                    && ReferenceEquals(Ed25519PublicKey, other.Ed25519PublicKey)
                    && ReferenceEquals(MlDsaPrivateKey, other.MlDsaPrivateKey)
                    && ReferenceEquals(MlDsaPublicKey, other.MlDsaPublicKey)));

    public override int GetHashCode()
        => HashCode.Combine(Ed25519PrivateKey, Ed25519PublicKey, MlDsaPrivateKey, MlDsaPublicKey);
}

public sealed record HybridEncryptedEnvelope(
    int Version,
    string Algorithm,
    byte[] EphemeralX25519PublicKey,
    byte[] MlKemCiphertext,
    byte[] Nonce,
    byte[] Tag,
    byte[] Ciphertext);

public sealed record HybridSignature(
    int Version,
    string Algorithm,
    byte[] Ed25519Signature,
    byte[] MlDsaSignature);

// Post-quantum hybrid cryptography combining X25519 + ML-KEM-768 + HKDF-SHA256 + AES-256-GCM and Ed25519 + ML-DSA-65 dual signatures.
public static class HybridPqCrypto
{
    public const int EnvelopeVersion = 1;
    public const string HybridEncryptionAlgorithm = "x25519+mlkem768-aes256gcm";
    public const int SignatureVersion = 1;
    public const string HybridSignatureAlgorithm = "ed25519+mldsa65";

    public const int X25519KeyBytes = 32;
    public const int Ed25519KeyBytes = 32;
    public const int Ed25519SignatureBytes = 64;
    public const int AesNonceBytes = 12;
    public const int AesTagBytes = 16;
    public const int AesKeyBytes = 32;
    public const int MlKem768PublicKeyBytes = 1184;
    public const int MlKem768PrivateKeyBytes = 2400;
    public const int MlKem768PrivateSeedBytes = 64;
    public const int MlKem768CiphertextBytes = 1088;
    public const int MlKem768SharedSecretBytes = 32;
    public const int MlDsa65PublicKeyBytes = 1952;
    public const int MlDsa65PrivateKeyBytes = 4032;
    public const int MlDsa65PrivateSeedBytes = 32;
    public const int MlDsa65SignatureBytes = 3309;

    private const int WireHeaderPrefixBytes = 1 + sizeof(ushort);
    private const int EnvelopeFixedBodyBytes = X25519KeyBytes + MlKem768CiphertextBytes + AesNonceBytes + AesTagBytes;
    private const int SignatureFixedBodyBytes = Ed25519SignatureBytes + MlDsa65SignatureBytes;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] HybridEncryptionAlgorithmBytes = Encoding.UTF8.GetBytes(HybridEncryptionAlgorithm);
    private static readonly byte[] HybridSignatureAlgorithmBytes = Encoding.UTF8.GetBytes(HybridSignatureAlgorithm);
    private static readonly byte[] EncryptionKdfInfo = Encoding.UTF8.GetBytes("dsh-hybrid-x25519-mlkem768-aes256gcm-v1");
    private static readonly byte[] AadDomainPrefix = Encoding.UTF8.GetBytes("dsh-hybrid-aes256gcm-v1:");
    private static readonly byte[] DefaultEffectiveAadPrefix = BuildEffectiveAadPrefix(EnvelopeVersion, HybridEncryptionAlgorithmBytes);
    private static readonly byte[] SignatureDomainPrefix = Encoding.UTF8.GetBytes("dsh-hybrid-sig-v1:");
    private static readonly ThreadLocal<SecureRandom> BcRandom = new(() => new SecureRandom());

    public static HybridEncryptionKeyPair GenerateEncryptionKeyPair(bool forceBouncyCastleFallback = false)
    {
        var xPriv = new byte[X25519KeyBytes];
        var xPub = new byte[X25519KeyBytes];
        byte[]? uncommittedXPriv = xPriv;
        try
        {
            GenerateX25519KeyPair(xPriv, xPub);
            var (kemPriv, kemPub) = GenerateMlKem768KeyPair(forceBouncyCastleFallback);
            var keyPair = new HybridEncryptionKeyPair(xPriv, xPub, kemPriv, kemPub);
            uncommittedXPriv = null;
            return keyPair;
        }
        finally
        {
            ZeroIfAllocated(uncommittedXPriv);
        }
    }

    public static HybridSigningKeyPair GenerateSigningKeyPair(bool forceBouncyCastleFallback = false)
    {
        byte[]? edPriv = null;
        try
        {
            var edGen = new Ed25519KeyPairGenerator();
            edGen.Init(new Ed25519KeyGenerationParameters(BcRandom.Value!));
            var edPair = edGen.GenerateKeyPair();
            edPriv = ((Ed25519PrivateKeyParameters)edPair.Private).GetEncoded();
            var edPub = ((Ed25519PublicKeyParameters)edPair.Public).GetEncoded();
            var (dsaPriv, dsaPub) = GenerateMlDsa65KeyPair(forceBouncyCastleFallback);
            var keyPair = new HybridSigningKeyPair(edPriv, edPub, dsaPriv, dsaPub);
            edPriv = null;
            return keyPair;
        }
        finally
        {
            ZeroIfAllocated(edPriv);
        }
    }

    public static HybridEncryptedEnvelope Encrypt(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ValidateEncryptionPublicKey(recipient);

        var ephemeralPub = new byte[X25519KeyBytes];
        var kemCiphertext = new byte[MlKem768CiphertextBytes];
        var nonce = new byte[AesNonceBytes];
        var tag = new byte[AesTagBytes];
        var ciphertext = new byte[plaintext.Length];
        EncryptCore(
            recipient,
            plaintext,
            associatedData,
            forceBouncyCastleFallback,
            ephemeralPub,
            kemCiphertext,
            nonce,
            tag,
            ciphertext);
        return new HybridEncryptedEnvelope(
            EnvelopeVersion,
            HybridEncryptionAlgorithm,
            ephemeralPub,
            kemCiphertext,
            nonce,
            tag,
            ciphertext);
    }

    public static byte[] Decrypt(
        HybridEncryptionKeyPair recipient,
        HybridEncryptedEnvelope envelope,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Ciphertext is null)
        {
            throw new CryptographicException("Invalid hybrid ciphertext.");
        }

        return DecryptCore(
            recipient,
            envelope.Version,
            envelope.Algorithm,
            envelope.EphemeralX25519PublicKey,
            envelope.MlKemCiphertext,
            envelope.Nonce,
            envelope.Tag,
            envelope.Ciphertext,
            associatedData,
            forceBouncyCastleFallback);
    }

    // Encrypts directly into a compact binary wire frame (1B version + LE16 alg len + UTF-8 alg + fixed keys/nonce/tag + ciphertext).
    public static byte[] EncryptToBytes(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ValidateEncryptionPublicKey(recipient);

        var algBytes = HybridEncryptionAlgorithmBytes;
        var totalLength = checked(WireHeaderPrefixBytes + algBytes.Length + EnvelopeFixedBodyBytes + plaintext.Length);
        var wireBytes = new byte[totalLength];
        var offset = WriteWireHeader(wireBytes, EnvelopeVersion, algBytes);
        var ephemeralPub = wireBytes.AsSpan(offset, X25519KeyBytes);
        offset += X25519KeyBytes;
        var kemCiphertext = wireBytes.AsSpan(offset, MlKem768CiphertextBytes);
        offset += MlKem768CiphertextBytes;
        var nonce = wireBytes.AsSpan(offset, AesNonceBytes);
        offset += AesNonceBytes;
        var tag = wireBytes.AsSpan(offset, AesTagBytes);
        offset += AesTagBytes;
        var ciphertext = wireBytes.AsSpan(offset, plaintext.Length);

        EncryptCore(
            recipient,
            plaintext,
            associatedData,
            forceBouncyCastleFallback,
            ephemeralPub,
            kemCiphertext,
            nonce,
            tag,
            ciphertext);
        return wireBytes;
    }

    // Decrypts directly from a compact binary wire frame without allocating intermediate envelope arrays.
    public static byte[] DecryptFromBytes(
        HybridEncryptionKeyPair recipient,
        ReadOnlySpan<byte> wireBytes,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        var (version, algorithm, offset) = ReadWireHeader(
            wireBytes,
            EnvelopeFixedBodyBytes,
            exactBodyLength: false,
            "hybrid encrypted envelope");
        var ephemeralPub = wireBytes.Slice(offset, X25519KeyBytes);
        offset += X25519KeyBytes;
        var kemCiphertext = wireBytes.Slice(offset, MlKem768CiphertextBytes);
        offset += MlKem768CiphertextBytes;
        var nonce = wireBytes.Slice(offset, AesNonceBytes);
        offset += AesNonceBytes;
        var tag = wireBytes.Slice(offset, AesTagBytes);
        offset += AesTagBytes;
        var ciphertext = wireBytes[offset..];

        return DecryptCore(
            recipient,
            version,
            algorithm,
            ephemeralPub,
            kemCiphertext,
            nonce,
            tag,
            ciphertext,
            associatedData,
            forceBouncyCastleFallback);
    }

    public static byte[] SerializeEnvelope(HybridEncryptedEnvelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var (version, algBytes) = ValidateWireMetadata(envelope.Version, envelope.Algorithm, "hybrid encrypted envelope");
        ValidateEnvelopeSlices(
            envelope.EphemeralX25519PublicKey,
            envelope.MlKemCiphertext,
            envelope.Nonce,
            envelope.Tag);
        if (envelope.Ciphertext is null)
        {
            throw new CryptographicException("Invalid hybrid ciphertext.");
        }

        var totalLength = checked(WireHeaderPrefixBytes + algBytes.Length + EnvelopeFixedBodyBytes + envelope.Ciphertext.Length);
        var wireBytes = new byte[totalLength];
        var offset = WriteWireHeader(wireBytes, version, algBytes);
        offset = CopyToWire(wireBytes, offset, envelope.EphemeralX25519PublicKey);
        offset = CopyToWire(wireBytes, offset, envelope.MlKemCiphertext);
        offset = CopyToWire(wireBytes, offset, envelope.Nonce);
        offset = CopyToWire(wireBytes, offset, envelope.Tag);
        envelope.Ciphertext.CopyTo(wireBytes.AsSpan(offset));
        return wireBytes;
    }

    public static HybridEncryptedEnvelope DeserializeEnvelope(ReadOnlySpan<byte> wireBytes)
    {
        var (version, algorithm, offset) = ReadWireHeader(
            wireBytes,
            EnvelopeFixedBodyBytes,
            exactBodyLength: false,
            "hybrid encrypted envelope");
        var ephemeralPub = wireBytes.Slice(offset, X25519KeyBytes).ToArray();
        offset += X25519KeyBytes;
        var kemCiphertext = wireBytes.Slice(offset, MlKem768CiphertextBytes).ToArray();
        offset += MlKem768CiphertextBytes;
        var nonce = wireBytes.Slice(offset, AesNonceBytes).ToArray();
        offset += AesNonceBytes;
        var tag = wireBytes.Slice(offset, AesTagBytes).ToArray();
        offset += AesTagBytes;
        var ciphertext = wireBytes[offset..].ToArray();
        return new HybridEncryptedEnvelope(version, algorithm, ephemeralPub, kemCiphertext, nonce, tag, ciphertext);
    }

    public static byte[] SerializeSignature(HybridSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var (version, algBytes) = ValidateWireMetadata(signature.Version, signature.Algorithm, "hybrid signature");
        if (signature.Ed25519Signature is not { Length: Ed25519SignatureBytes })
        {
            throw new CryptographicException("Invalid Ed25519 signature length.");
        }
        if (signature.MlDsaSignature is not { Length: MlDsa65SignatureBytes })
        {
            throw new CryptographicException("Invalid ML-DSA-65 signature length.");
        }

        var wireBytes = new byte[WireHeaderPrefixBytes + algBytes.Length + SignatureFixedBodyBytes];
        var offset = WriteWireHeader(wireBytes, version, algBytes);
        offset = CopyToWire(wireBytes, offset, signature.Ed25519Signature);
        signature.MlDsaSignature.CopyTo(wireBytes.AsSpan(offset));
        return wireBytes;
    }

    public static HybridSignature DeserializeSignature(ReadOnlySpan<byte> wireBytes)
    {
        var (version, algorithm, offset) = ReadWireHeader(
            wireBytes,
            SignatureFixedBodyBytes,
            exactBodyLength: true,
            "hybrid signature");
        var edSig = wireBytes.Slice(offset, Ed25519SignatureBytes).ToArray();
        var dsaSig = wireBytes.Slice(offset + Ed25519SignatureBytes, MlDsa65SignatureBytes).ToArray();
        return new HybridSignature(version, algorithm, edSig, dsaSig);
    }

    // Serializes an encrypted payload to compact JSON for handshake, persistence, and logs (use EncryptToBytes for per-message wire traffic).
    public static string EncryptToCompactJson(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        var envelope = Encrypt(recipient, plaintext, associatedData, forceBouncyCastleFallback);
        var dto = HybridEncryptedEnvelopeDto.FromEnvelope(envelope);
        return JsonSerializer.Serialize(dto, HybridPqJsonContext.Compact.HybridEncryptedEnvelopeDto);
    }

    // Serializes an encrypted payload directly to compact UTF-8 JSON bytes for handshake, persistence, and logs without UTF-16 allocation.
    public static byte[] EncryptToCompactUtf8(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        var envelope = Encrypt(recipient, plaintext, associatedData, forceBouncyCastleFallback);
        var dto = HybridEncryptedEnvelopeDto.FromEnvelope(envelope);
        return JsonSerializer.SerializeToUtf8Bytes(dto, HybridPqJsonContext.Compact.HybridEncryptedEnvelopeDto);
    }

    // Decrypts a compact JSON envelope produced for handshake, persistence, or logs.
    public static byte[] DecryptFromCompactJson(
        HybridEncryptionKeyPair recipient,
        string compactJson,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentException.ThrowIfNullOrWhiteSpace(compactJson);

        HybridEncryptedEnvelope envelope;
        try
        {
            var dto = JsonSerializer.Deserialize(compactJson, HybridPqJsonContext.Compact.HybridEncryptedEnvelopeDto);
            envelope = DecodeEnvelopeDto(dto);
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentNullException)
        {
            throw new CryptographicException("Malformed hybrid encrypted envelope JSON.", error);
        }

        return Decrypt(recipient, envelope, associatedData, forceBouncyCastleFallback);
    }

    // Decrypts a compact UTF-8 JSON envelope directly from UTF-8 bytes without allocating a UTF-16 string.
    public static byte[] DecryptFromCompactJson(
        HybridEncryptionKeyPair recipient,
        ReadOnlySpan<byte> compactUtf8Json,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        if (compactUtf8Json.IsEmpty)
        {
            throw new CryptographicException("Malformed hybrid encrypted envelope JSON.");
        }

        HybridEncryptedEnvelope envelope;
        try
        {
            var dto = JsonSerializer.Deserialize(compactUtf8Json, HybridPqJsonContext.Compact.HybridEncryptedEnvelopeDto);
            envelope = DecodeEnvelopeDto(dto);
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentNullException)
        {
            throw new CryptographicException("Malformed hybrid encrypted envelope JSON.", error);
        }

        return Decrypt(recipient, envelope, associatedData, forceBouncyCastleFallback);
    }

    public static HybridSignature Sign(
        HybridSigningKeyPair signer,
        ReadOnlySpan<byte> message,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(signer);
        if (signer.Ed25519PrivateKey is not { Length: Ed25519KeyBytes })
        {
            throw new CryptographicException("Invalid Ed25519 private key length.");
        }
        if (signer.MlDsaPrivateKey is not ({ Length: MlDsa65PrivateKeyBytes } or { Length: MlDsa65PrivateSeedBytes }))
        {
            throw new CryptographicException("Invalid ML-DSA-65 private key length.");
        }

        var edSigner = new Ed25519Signer();
        edSigner.Init(forSigning: true, new Ed25519PrivateKeyParameters(signer.Ed25519PrivateKey));
        edSigner.BlockUpdate(SignatureDomainPrefix);
        edSigner.BlockUpdate(message);
        var edSig = edSigner.GenerateSignature();
        var dsaSig = SignMlDsa65(signer.MlDsaPrivateKey, message, forceBouncyCastleFallback);
        return new HybridSignature(SignatureVersion, HybridSignatureAlgorithm, edSig, dsaSig);
    }

    public static bool Verify(
        HybridSigningPublicKey signer,
        ReadOnlySpan<byte> message,
        HybridSignature signature,
        bool forceBouncyCastleFallback = false)
    {
        if (signer is null || signature is null)
        {
            return false;
        }
        if (signature.Version != SignatureVersion)
        {
            return false;
        }
        if (!string.Equals(signature.Algorithm, HybridSignatureAlgorithm, StringComparison.Ordinal))
        {
            return false;
        }
        if (signer.Ed25519PublicKey is not { Length: Ed25519KeyBytes } || signature.Ed25519Signature is not { Length: Ed25519SignatureBytes })
        {
            return false;
        }
        if (signer.MlDsaPublicKey is not { Length: MlDsa65PublicKeyBytes } || signature.MlDsaSignature is not { Length: MlDsa65SignatureBytes })
        {
            return false;
        }

        var edVerified = VerifyEd25519(signer.Ed25519PublicKey, message, signature.Ed25519Signature);
        var dsaVerified = VerifyMlDsa65(signer.MlDsaPublicKey, message, signature.MlDsaSignature, forceBouncyCastleFallback);
        return edVerified & dsaVerified;
    }

    private static void EncryptCore(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData,
        bool forceBouncyCastleFallback,
        Span<byte> ephemeralPublicOut,
        Span<byte> kemCiphertextOut,
        Span<byte> nonceOut,
        Span<byte> tagOut,
        Span<byte> ciphertextOut)
    {
        Span<byte> ephemeralPriv = stackalloc byte[X25519KeyBytes];
        Span<byte> x25519Secret = stackalloc byte[X25519KeyBytes];
        Span<byte> kemSecret = stackalloc byte[MlKem768SharedSecretBytes];
        Span<byte> aesKey = stackalloc byte[AesKeyBytes];
        Span<byte> nonce = stackalloc byte[AesNonceBytes];

        try
        {
            GenerateX25519KeyPair(ephemeralPriv, ephemeralPublicOut);
            CalculateX25519Agreement(ephemeralPriv, recipient.X25519PublicKey, x25519Secret);
            EncapsulateMlKem768(recipient.MlKemPublicKey, forceBouncyCastleFallback, kemCiphertextOut, kemSecret);
            DeriveHybridAesKey(x25519Secret, kemSecret, ephemeralPublicOut, recipient.X25519PublicKey, kemCiphertextOut, aesKey);

            RandomNumberGenerator.Fill(nonce);
            var effectiveAad = BuildEffectiveAad(EnvelopeVersion, HybridEncryptionAlgorithm, associatedData);
            using var aes = new AesGcm(aesKey, AesTagBytes);
            aes.Encrypt(nonce, plaintext, ciphertextOut, tagOut, effectiveAad);
            nonce.CopyTo(nonceOut);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(kemSecret);
            CryptographicOperations.ZeroMemory(x25519Secret);
            CryptographicOperations.ZeroMemory(ephemeralPriv);
        }
    }

    private static byte[] DecryptCore(
        HybridEncryptionKeyPair recipient,
        int version,
        string? algorithm,
        ReadOnlySpan<byte> ephemeralX25519PublicKey,
        ReadOnlySpan<byte> mlKemCiphertext,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag,
        ReadOnlySpan<byte> ciphertext,
        ReadOnlySpan<byte> associatedData,
        bool forceBouncyCastleFallback)
    {
        ValidateDecryptInputs(recipient, version, algorithm, ephemeralX25519PublicKey, mlKemCiphertext, nonce, tag);

        Span<byte> x25519Secret = stackalloc byte[X25519KeyBytes];
        Span<byte> kemSecret = stackalloc byte[MlKem768SharedSecretBytes];
        Span<byte> aesKey = stackalloc byte[AesKeyBytes];
        byte[]? uncommittedPlaintext = null;

        try
        {
            CalculateX25519Agreement(recipient.X25519PrivateKey, ephemeralX25519PublicKey, x25519Secret);
            DecapsulateMlKem768(recipient.MlKemPrivateKey, mlKemCiphertext, forceBouncyCastleFallback, kemSecret);
            DeriveHybridAesKey(x25519Secret, kemSecret, ephemeralX25519PublicKey, recipient.X25519PublicKey, mlKemCiphertext, aesKey);
            var effectiveAad = BuildEffectiveAad(version, algorithm!, associatedData);
            var plaintext = new byte[ciphertext.Length];
            uncommittedPlaintext = plaintext;

            using var aes = new AesGcm(aesKey, AesTagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, effectiveAad);
            uncommittedPlaintext = null;
            return plaintext;
        }
        finally
        {
            ZeroIfAllocated(uncommittedPlaintext);
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(kemSecret);
            CryptographicOperations.ZeroMemory(x25519Secret);
        }
    }

    private static HybridEncryptedEnvelope DecodeEnvelopeDto(HybridEncryptedEnvelopeDto? dto)
        => (dto ?? throw new CryptographicException("Malformed hybrid encrypted envelope JSON.")).ToEnvelope();

    private static bool VerifyEd25519(byte[] publicKey, ReadOnlySpan<byte> message, byte[] signature)
    {
        try
        {
            var edVerifier = new Ed25519Signer();
            edVerifier.Init(forSigning: false, new Ed25519PublicKeyParameters(publicKey));
            edVerifier.BlockUpdate(SignatureDomainPrefix);
            edVerifier.BlockUpdate(message);
            return edVerifier.VerifySignature(signature);
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException or Org.BouncyCastle.Crypto.CryptoException)
        {
            return false;
        }
    }

    private static byte[] BuildSignatureInput(ReadOnlySpan<byte> message)
    {
        var buffer = new byte[SignatureDomainPrefix.Length + message.Length];
        SignatureDomainPrefix.CopyTo(buffer, 0);
        message.CopyTo(buffer.AsSpan(SignatureDomainPrefix.Length));
        return buffer;
    }

    private static byte[] BuildEffectiveAadPrefix(int version, ReadOnlySpan<byte> algBytes)
    {
        var prefix = new byte[AadDomainPrefix.Length + sizeof(int) + sizeof(int) + algBytes.Length];
        var offset = 0;
        AadDomainPrefix.CopyTo(prefix, offset);
        offset += AadDomainPrefix.Length;
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(offset, sizeof(int)), version);
        offset += sizeof(int);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(offset, sizeof(int)), algBytes.Length);
        offset += sizeof(int);
        algBytes.CopyTo(prefix.AsSpan(offset));
        return prefix;
    }

    private static byte[] BuildEffectiveAad(int version, string algorithm, ReadOnlySpan<byte> associatedData)
    {
        var prefix = version == EnvelopeVersion && string.Equals(algorithm, HybridEncryptionAlgorithm, StringComparison.Ordinal)
            ? DefaultEffectiveAadPrefix
            : BuildEffectiveAadPrefix(version, Encoding.UTF8.GetBytes(algorithm));
        if (associatedData.IsEmpty)
        {
            return prefix;
        }

        var aad = new byte[prefix.Length + associatedData.Length];
        prefix.CopyTo(aad, 0);
        associatedData.CopyTo(aad.AsSpan(prefix.Length));
        return aad;
    }

    private static void GenerateX25519KeyPair(Span<byte> privateKeyOut, Span<byte> publicKeyOut)
    {
        var privateKey = new X25519PrivateKeyParameters(BcRandom.Value!);
        privateKey.Encode(privateKeyOut);
        privateKey.GeneratePublicKey().Encode(publicKeyOut);
    }

    private static void CalculateX25519Agreement(
        ReadOnlySpan<byte> privateKeyBytes,
        ReadOnlySpan<byte> peerPublicKeyBytes,
        Span<byte> secretOut)
    {
        if (privateKeyBytes.Length != X25519KeyBytes
            || peerPublicKeyBytes.Length != X25519KeyBytes
            || secretOut.Length != X25519KeyBytes)
        {
            throw new CryptographicException("Invalid X25519 key length.");
        }

        var agreement = new X25519Agreement();
        agreement.Init(new X25519PrivateKeyParameters(privateKeyBytes));
        try
        {
            agreement.CalculateAgreement(new X25519PublicKeyParameters(peerPublicKeyBytes), secretOut);
            Span<byte> zero = stackalloc byte[X25519KeyBytes];
            if (CryptographicOperations.FixedTimeEquals(secretOut, zero))
            {
                CryptographicOperations.ZeroMemory(secretOut);
                throw new CryptographicException("X25519 agreement produced an all-zero shared secret.");
            }
        }
        catch (InvalidOperationException error)
        {
            CryptographicOperations.ZeroMemory(secretOut);
            throw new CryptographicException("X25519 agreement rejected an invalid or low-order public key.", error);
        }
    }

    private static (byte[] PrivateKey, byte[] PublicKey) GenerateMlKem768KeyPair(bool forceBouncyCastleFallback)
    {
        if (!forceBouncyCastleFallback && MLKem.IsSupported)
        {
            using var kem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
            return (kem.ExportDecapsulationKey(), kem.ExportEncapsulationKey());
        }

        var gen = new MLKemKeyPairGenerator();
        gen.Init(new MLKemKeyGenerationParameters(BcRandom.Value!, MLKemParameters.ml_kem_768));
        var pair = gen.GenerateKeyPair();
        var priv = ((MLKemPrivateKeyParameters)pair.Private).WithPreferredFormat(MLKemPrivateKeyParameters.Format.EncodingOnly);
        var pub = (MLKemPublicKeyParameters)pair.Public;
        return (priv.GetEncoded(), pub.GetEncoded());
    }

    private static void EncapsulateMlKem768(
        byte[] publicKey,
        bool forceBouncyCastleFallback,
        Span<byte> ciphertextOut,
        Span<byte> sharedSecretOut)
    {
        if (!forceBouncyCastleFallback && MLKem.IsSupported)
        {
            using var kem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, publicKey.AsSpan());
            kem.Encapsulate(ciphertextOut, sharedSecretOut);
            return;
        }

        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(new ParametersWithRandom(
            MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, publicKey),
            BcRandom.Value!));
        var bcCiphertext = new byte[encapsulator.EncapsulationLength];
        var bcSecret = new byte[encapsulator.SecretLength];
        try
        {
            encapsulator.Encapsulate(bcCiphertext, bcSecret);
            bcCiphertext.CopyTo(ciphertextOut);
            bcSecret.CopyTo(sharedSecretOut);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bcSecret);
        }
    }

    private static void DecapsulateMlKem768(
        byte[] privateKey,
        ReadOnlySpan<byte> ciphertext,
        bool forceBouncyCastleFallback,
        Span<byte> sharedSecretOut)
    {
        if (!forceBouncyCastleFallback && MLKem.IsSupported)
        {
            using var kem = privateKey.Length == MlKem768PrivateSeedBytes
                ? MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, privateKey.AsSpan())
                : MLKem.ImportDecapsulationKey(MLKemAlgorithm.MLKem768, privateKey.AsSpan());
            kem.Decapsulate(ciphertext, sharedSecretOut);
            return;
        }

        var bcPriv = privateKey.Length == MlKem768PrivateSeedBytes
            ? MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, privateKey)
            : MLKemPrivateKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, privateKey);
        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(bcPriv);
        var bcSecret = new byte[decapsulator.SecretLength];
        try
        {
            decapsulator.Decapsulate(ciphertext.ToArray(), bcSecret);
            bcSecret.CopyTo(sharedSecretOut);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bcSecret);
        }
    }

    private static (byte[] PrivateKey, byte[] PublicKey) GenerateMlDsa65KeyPair(bool forceBouncyCastleFallback)
    {
        if (!forceBouncyCastleFallback && MLDsa.IsSupported)
        {
            using var dsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
            return (dsa.ExportMLDsaPrivateKey(), dsa.ExportMLDsaPublicKey());
        }

        var gen = new MLDsaKeyPairGenerator();
        gen.Init(new MLDsaKeyGenerationParameters(BcRandom.Value!, MLDsaParameters.ml_dsa_65));
        var pair = gen.GenerateKeyPair();
        var priv = ((MLDsaPrivateKeyParameters)pair.Private).WithPreferredFormat(MLDsaPrivateKeyParameters.Format.EncodingOnly);
        var pub = (MLDsaPublicKeyParameters)pair.Public;
        return (priv.GetEncoded(), pub.GetEncoded());
    }

    private static byte[] SignMlDsa65(byte[] privateKey, ReadOnlySpan<byte> message, bool forceBouncyCastleFallback)
    {
        if (!forceBouncyCastleFallback && MLDsa.IsSupported)
        {
            // Native MLDsa.SignData requires a contiguous data span, matching BC BlockUpdate without FIPS 204 context divergence.
            var prefixed = BuildSignatureInput(message);
            using var dsa = privateKey.Length == MlDsa65PrivateSeedBytes
                ? MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, privateKey.AsSpan())
                : MLDsa.ImportMLDsaPrivateKey(MLDsaAlgorithm.MLDsa65, privateKey.AsSpan());
            var sig = new byte[MLDsaAlgorithm.MLDsa65.SignatureSizeInBytes];
            // Pass explicit Span views so SignData never binds to the byte[] context overload.
            dsa.SignData(prefixed.AsSpan(), sig.AsSpan());
            if (sig.Length != MlDsa65SignatureBytes)
            {
                throw new CryptographicException($"Unexpected ML-DSA-65 signature length: {sig.Length}.");
            }
            return sig;
        }

        var bcPriv = privateKey.Length == MlDsa65PrivateSeedBytes
            ? MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, privateKey)
            : MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, privateKey);
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
        signer.Init(forSigning: true, bcPriv);
        signer.BlockUpdate(SignatureDomainPrefix);
        signer.BlockUpdate(message);
        return signer.GenerateSignature();
    }

    private static bool VerifyMlDsa65(byte[] publicKey, ReadOnlySpan<byte> message, byte[] signature, bool forceBouncyCastleFallback)
    {
        try
        {
            if (!forceBouncyCastleFallback && MLDsa.IsSupported)
            {
                // Native MLDsa.VerifyData requires a contiguous data span, matching BC BlockUpdate without FIPS 204 context divergence.
                var prefixed = BuildSignatureInput(message);
                using var dsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, publicKey.AsSpan());
                return dsa.VerifyData(prefixed.AsSpan(), signature.AsSpan());
            }

            var bcPub = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, publicKey);
            var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            verifier.Init(forSigning: false, bcPub);
            verifier.BlockUpdate(SignatureDomainPrefix);
            verifier.BlockUpdate(message);
            return verifier.VerifySignature(signature);
        }
        catch (Exception error) when (error is ArgumentException or CryptographicException or Org.BouncyCastle.Crypto.CryptoException)
        {
            return false;
        }
    }

    private static void ZeroIfAllocated(byte[]? buffer)
    {
        if (buffer is not null)
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static void DeriveHybridAesKey(
        ReadOnlySpan<byte> x25519Secret,
        ReadOnlySpan<byte> kemSecret,
        ReadOnlySpan<byte> ephemeralX25519Public,
        ReadOnlySpan<byte> recipientX25519Public,
        ReadOnlySpan<byte> kemCiphertext,
        Span<byte> aesKeyOut)
    {
        Span<byte> ikm = stackalloc byte[X25519KeyBytes + MlKem768SharedSecretBytes];
        x25519Secret.CopyTo(ikm);
        kemSecret.CopyTo(ikm[X25519KeyBytes..]);

        Span<byte> transcript = stackalloc byte[X25519KeyBytes + X25519KeyBytes + MlKem768CiphertextBytes];
        ephemeralX25519Public.CopyTo(transcript);
        recipientX25519Public.CopyTo(transcript[X25519KeyBytes..]);
        kemCiphertext.CopyTo(transcript[(X25519KeyBytes * 2)..]);
        Span<byte> salt = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(transcript, salt);

        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, aesKeyOut, salt, EncryptionKdfInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    private static void ValidateEncryptionPublicKey(HybridEncryptionPublicKey recipient)
    {
        if (recipient.X25519PublicKey is not { Length: X25519KeyBytes })
        {
            throw new CryptographicException("Invalid X25519 public key length.");
        }
        if (recipient.MlKemPublicKey is not { Length: MlKem768PublicKeyBytes })
        {
            throw new CryptographicException("Invalid ML-KEM-768 public key length.");
        }
    }

    private static void ValidateEnvelopeSlices(
        ReadOnlySpan<byte> ephemeralX25519PublicKey,
        ReadOnlySpan<byte> mlKemCiphertext,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag)
    {
        if (ephemeralX25519PublicKey.Length != X25519KeyBytes)
        {
            throw new CryptographicException("Invalid ephemeral X25519 public key length.");
        }
        if (mlKemCiphertext.Length != MlKem768CiphertextBytes)
        {
            throw new CryptographicException("Invalid ML-KEM-768 ciphertext length.");
        }
        if (nonce.Length != AesNonceBytes || tag.Length != AesTagBytes)
        {
            throw new CryptographicException("Invalid AES-GCM nonce or tag length.");
        }
    }

    private static void ValidateDecryptInputs(
        HybridEncryptionKeyPair recipient,
        int version,
        string? algorithm,
        ReadOnlySpan<byte> ephemeralX25519PublicKey,
        ReadOnlySpan<byte> mlKemCiphertext,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> tag)
    {
        if (version != EnvelopeVersion)
        {
            throw new CryptographicException($"Unsupported hybrid envelope version '{version}'.");
        }
        if (!string.Equals(algorithm, HybridEncryptionAlgorithm, StringComparison.Ordinal))
        {
            throw new CryptographicException($"Unsupported hybrid encryption algorithm '{algorithm}'.");
        }
        if (recipient.X25519PrivateKey is not { Length: X25519KeyBytes } || recipient.X25519PublicKey is not { Length: X25519KeyBytes })
        {
            throw new CryptographicException("Invalid recipient X25519 key length.");
        }
        if (recipient.MlKemPrivateKey is not ({ Length: MlKem768PrivateKeyBytes } or { Length: MlKem768PrivateSeedBytes }))
        {
            throw new CryptographicException("Invalid recipient ML-KEM-768 private key length.");
        }

        ValidateEnvelopeSlices(ephemeralX25519PublicKey, mlKemCiphertext, nonce, tag);
    }

    private static (byte Version, byte[] AlgorithmBytes) ValidateWireMetadata(int version, string? algorithm, string kind)
    {
        if (version is < byte.MinValue or > byte.MaxValue)
        {
            throw new CryptographicException($"Out-of-range {kind} version '{version}'.");
        }
        if (string.IsNullOrEmpty(algorithm))
        {
            throw new CryptographicException($"Invalid {kind} algorithm.");
        }

        var algBytes = string.Equals(algorithm, HybridEncryptionAlgorithm, StringComparison.Ordinal)
            ? HybridEncryptionAlgorithmBytes
            : string.Equals(algorithm, HybridSignatureAlgorithm, StringComparison.Ordinal)
                ? HybridSignatureAlgorithmBytes
                : Encoding.UTF8.GetBytes(algorithm);
        if (algBytes.Length > ushort.MaxValue)
        {
            throw new CryptographicException($"Oversized {kind} algorithm identifier.");
        }

        return ((byte)version, algBytes);
    }

    private static int WriteWireHeader(Span<byte> destination, byte version, ReadOnlySpan<byte> algBytes)
    {
        destination[0] = version;
        BinaryPrimitives.WriteUInt16LittleEndian(destination.Slice(1, sizeof(ushort)), (ushort)algBytes.Length);
        algBytes.CopyTo(destination[WireHeaderPrefixBytes..]);
        return WireHeaderPrefixBytes + algBytes.Length;
    }

    private static int CopyToWire(Span<byte> destination, int offset, ReadOnlySpan<byte> source)
    {
        source.CopyTo(destination[offset..]);
        return offset + source.Length;
    }

    private static (byte Version, string Algorithm, int BodyOffset) ReadWireHeader(
        ReadOnlySpan<byte> wireBytes,
        int fixedBodyBytes,
        bool exactBodyLength,
        string kind)
    {
        if (wireBytes.Length < WireHeaderPrefixBytes + fixedBodyBytes)
        {
            throw new CryptographicException($"Truncated {kind} payload.");
        }

        var version = wireBytes[0];
        var algLength = BinaryPrimitives.ReadUInt16LittleEndian(wireBytes.Slice(1, sizeof(ushort)));
        if (algLength == 0)
        {
            throw new CryptographicException($"Invalid {kind} algorithm length.");
        }

        var bodyOffset = WireHeaderPrefixBytes + algLength;
        var minimumTotalLength = bodyOffset + fixedBodyBytes;
        if (wireBytes.Length < minimumTotalLength)
        {
            throw new CryptographicException($"Truncated {kind} payload.");
        }
        if (exactBodyLength && wireBytes.Length != minimumTotalLength)
        {
            throw new CryptographicException($"Invalid {kind} length.");
        }

        try
        {
            var algorithm = StrictUtf8.GetString(wireBytes.Slice(WireHeaderPrefixBytes, algLength));
            return (version, algorithm, bodyOffset);
        }
        catch (DecoderFallbackException error)
        {
            throw new CryptographicException($"Invalid {kind} algorithm encoding.", error);
        }
    }
}
