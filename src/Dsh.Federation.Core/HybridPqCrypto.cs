using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Dsh.Federation.Core;

public sealed record HybridEncryptionPublicKey(byte[] X25519PublicKey, byte[] MlKemPublicKey);

public sealed record HybridEncryptionKeyPair(
    byte[] X25519PrivateKey,
    byte[] X25519PublicKey,
    byte[] MlKemPrivateKey,
    byte[] MlKemPublicKey)
{
    public HybridEncryptionPublicKey PublicKey => new(X25519PublicKey, MlKemPublicKey);
}

public sealed record HybridSigningPublicKey(byte[] Ed25519PublicKey, byte[] MlDsaPublicKey);

public sealed record HybridSigningKeyPair(
    byte[] Ed25519PrivateKey,
    byte[] Ed25519PublicKey,
    byte[] MlDsaPrivateKey,
    byte[] MlDsaPublicKey)
{
    public HybridSigningPublicKey PublicKey => new(Ed25519PublicKey, MlDsaPublicKey);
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

/** Post-quantum hybrid cryptography combining X25519 + ML-KEM-768 + HKDF-SHA256 + AES-256-GCM for confidentiality and Ed25519 + ML-DSA-65 dual signatures for authentication. */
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

    private static readonly byte[] EncryptionKdfInfo = Encoding.UTF8.GetBytes("dsh-hybrid-x25519-mlkem768-aes256gcm-v1");
    private static readonly byte[] AadDomainPrefix = Encoding.UTF8.GetBytes("dsh-hybrid-aes256gcm-v1:");
    private static readonly byte[] SignatureDomainPrefix = Encoding.UTF8.GetBytes("dsh-hybrid-sig-v1:");
    private static readonly ThreadLocal<SecureRandom> BcRandom = new(() => new SecureRandom());

    public static HybridEncryptionKeyPair GenerateEncryptionKeyPair(bool forceBouncyCastleFallback = false)
    {
        var (xPriv, xPub) = GenerateX25519KeyPair();
        var (kemPriv, kemPub) = GenerateMlKem768KeyPair(forceBouncyCastleFallback);
        return new HybridEncryptionKeyPair(xPriv, xPub, kemPriv, kemPub);
    }

    public static HybridSigningKeyPair GenerateSigningKeyPair(bool forceBouncyCastleFallback = false)
    {
        var edGen = new Ed25519KeyPairGenerator();
        edGen.Init(new Ed25519KeyGenerationParameters(BcRandom.Value!));
        var edPair = edGen.GenerateKeyPair();
        var edPriv = ((Ed25519PrivateKeyParameters)edPair.Private).GetEncoded();
        var edPub = ((Ed25519PublicKeyParameters)edPair.Public).GetEncoded();
        var (dsaPriv, dsaPub) = GenerateMlDsa65KeyPair(forceBouncyCastleFallback);
        return new HybridSigningKeyPair(edPriv, edPub, dsaPriv, dsaPub);
    }

    public static HybridEncryptedEnvelope Encrypt(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ValidateEncryptionPublicKey(recipient);

        byte[]? ephemeralPriv = null;
        byte[]? x25519Secret = null;
        byte[]? kemSecret = null;
        byte[]? aesKey = null;

        try
        {
            (ephemeralPriv, var ephemeralPub) = GenerateX25519KeyPair();
            x25519Secret = CalculateX25519Agreement(ephemeralPriv, recipient.X25519PublicKey);
            (var kemCiphertext, kemSecret) = EncapsulateMlKem768(recipient.MlKemPublicKey, forceBouncyCastleFallback);

            aesKey = DeriveHybridAesKey(x25519Secret, kemSecret, ephemeralPub, recipient.X25519PublicKey, kemCiphertext);
            var nonce = RandomNumberGenerator.GetBytes(AesNonceBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[AesTagBytes];
            var effectiveAad = BuildEffectiveAad(EnvelopeVersion, HybridEncryptionAlgorithm, associatedData);

            using var aes = new AesGcm(aesKey, AesTagBytes);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, effectiveAad);
            return new HybridEncryptedEnvelope(
                EnvelopeVersion,
                HybridEncryptionAlgorithm,
                ephemeralPub,
                kemCiphertext,
                nonce,
                tag,
                ciphertext);
        }
        finally
        {
            ZeroIfAllocated(x25519Secret);
            ZeroIfAllocated(kemSecret);
            ZeroIfAllocated(aesKey);
            ZeroIfAllocated(ephemeralPriv);
        }
    }

    public static byte[] Decrypt(
        HybridEncryptionKeyPair recipient,
        HybridEncryptedEnvelope envelope,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(recipient);
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Version != EnvelopeVersion)
            throw new CryptographicException($"Unsupported hybrid envelope version '{envelope.Version}'.");
        if (!string.Equals(envelope.Algorithm, HybridEncryptionAlgorithm, StringComparison.Ordinal))
            throw new CryptographicException($"Unsupported hybrid encryption algorithm '{envelope.Algorithm}'.");
        if (recipient.X25519PrivateKey.Length != X25519KeyBytes || recipient.X25519PublicKey.Length != X25519KeyBytes)
            throw new CryptographicException("Invalid recipient X25519 key length.");
        if (recipient.MlKemPrivateKey.Length is not (MlKem768PrivateKeyBytes or MlKem768PrivateSeedBytes))
            throw new CryptographicException("Invalid recipient ML-KEM-768 private key length.");
        if (envelope.EphemeralX25519PublicKey.Length != X25519KeyBytes)
            throw new CryptographicException("Invalid ephemeral X25519 public key length.");
        if (envelope.MlKemCiphertext.Length != MlKem768CiphertextBytes)
            throw new CryptographicException("Invalid ML-KEM-768 ciphertext length.");
        if (envelope.Nonce.Length != AesNonceBytes || envelope.Tag.Length != AesTagBytes)
            throw new CryptographicException("Invalid AES-GCM nonce or tag length.");

        byte[]? x25519Secret = null;
        byte[]? kemSecret = null;
        byte[]? aesKey = null;
        var plaintext = new byte[envelope.Ciphertext.Length];

        try
        {
            x25519Secret = CalculateX25519Agreement(recipient.X25519PrivateKey, envelope.EphemeralX25519PublicKey);
            kemSecret = DecapsulateMlKem768(recipient.MlKemPrivateKey, envelope.MlKemCiphertext, forceBouncyCastleFallback);
            aesKey = DeriveHybridAesKey(x25519Secret, kemSecret, envelope.EphemeralX25519PublicKey, recipient.X25519PublicKey, envelope.MlKemCiphertext);
            var effectiveAad = BuildEffectiveAad(envelope.Version, envelope.Algorithm, associatedData);

            using var aes = new AesGcm(aesKey, AesTagBytes);
            aes.Decrypt(envelope.Nonce, envelope.Ciphertext, envelope.Tag, plaintext, effectiveAad);
            return plaintext;
        }
        finally
        {
            ZeroIfAllocated(x25519Secret);
            ZeroIfAllocated(kemSecret);
            ZeroIfAllocated(aesKey);
        }
    }

    public static string EncryptToCompactJson(
        HybridEncryptionPublicKey recipient,
        ReadOnlySpan<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        var envelope = Encrypt(recipient, plaintext, associatedData, forceBouncyCastleFallback);
        var dto = HybridEncryptedEnvelopeDto.FromEnvelope(envelope);
        return JsonSerializer.Serialize(dto, FederationJsonContext.Default.HybridEncryptedEnvelopeDto);
    }

    public static byte[] DecryptFromCompactJson(
        HybridEncryptionKeyPair recipient,
        string compactJson,
        ReadOnlySpan<byte> associatedData = default,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(compactJson);
        var dto = JsonSerializer.Deserialize(compactJson, FederationJsonContext.Default.HybridEncryptedEnvelopeDto)
            ?? throw new CryptographicException("Malformed hybrid encrypted envelope JSON.");
        return Decrypt(recipient, dto.ToEnvelope(), associatedData, forceBouncyCastleFallback);
    }

    public static HybridSignature Sign(
        HybridSigningKeyPair signer,
        ReadOnlySpan<byte> message,
        bool forceBouncyCastleFallback = false)
    {
        ArgumentNullException.ThrowIfNull(signer);
        if (signer.Ed25519PrivateKey.Length != Ed25519KeyBytes)
            throw new CryptographicException("Invalid Ed25519 private key length.");
        if (signer.MlDsaPrivateKey.Length is not (MlDsa65PrivateKeyBytes or MlDsa65PrivateSeedBytes))
            throw new CryptographicException("Invalid ML-DSA-65 private key length.");

        var prefixed = BuildSignatureInput(message);
        var edSigner = new Ed25519Signer();
        edSigner.Init(forSigning: true, new Ed25519PrivateKeyParameters(signer.Ed25519PrivateKey));
        edSigner.BlockUpdate(prefixed, 0, prefixed.Length);
        var edSig = edSigner.GenerateSignature();
        var dsaSig = SignMlDsa65(signer.MlDsaPrivateKey, prefixed, forceBouncyCastleFallback);
        return new HybridSignature(SignatureVersion, HybridSignatureAlgorithm, edSig, dsaSig);
    }

    public static bool Verify(
        HybridSigningPublicKey signer,
        ReadOnlySpan<byte> message,
        HybridSignature signature,
        bool forceBouncyCastleFallback = false)
    {
        if (signer is null || signature is null)
            return false;
        if (signature.Version != SignatureVersion)
            return false;
        if (!string.Equals(signature.Algorithm, HybridSignatureAlgorithm, StringComparison.Ordinal))
            return false;
        if (signer.Ed25519PublicKey.Length != Ed25519KeyBytes || signature.Ed25519Signature.Length != Ed25519SignatureBytes)
            return false;
        if (signer.MlDsaPublicKey.Length != MlDsa65PublicKeyBytes || signature.MlDsaSignature.Length != MlDsa65SignatureBytes)
            return false;

        var prefixed = BuildSignatureInput(message);
        var edVerified = VerifyEd25519(signer.Ed25519PublicKey, prefixed, signature.Ed25519Signature);
        var dsaVerified = VerifyMlDsa65(signer.MlDsaPublicKey, prefixed, signature.MlDsaSignature, forceBouncyCastleFallback);
        return edVerified & dsaVerified;
    }

    private static bool VerifyEd25519(byte[] publicKey, byte[] prefixed, byte[] signature)
    {
        try
        {
            var edVerifier = new Ed25519Signer();
            edVerifier.Init(forSigning: false, new Ed25519PublicKeyParameters(publicKey));
            edVerifier.BlockUpdate(prefixed, 0, prefixed.Length);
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

    private static byte[] BuildEffectiveAad(int version, string algorithm, ReadOnlySpan<byte> associatedData)
    {
        var algBytes = Encoding.UTF8.GetBytes(algorithm);
        var aad = new byte[AadDomainPrefix.Length + sizeof(int) + sizeof(int) + algBytes.Length + associatedData.Length];
        var offset = 0;
        AadDomainPrefix.CopyTo(aad, offset);
        offset += AadDomainPrefix.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(aad.AsSpan(offset, sizeof(int)), version);
        offset += sizeof(int);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(aad.AsSpan(offset, sizeof(int)), algBytes.Length);
        offset += sizeof(int);
        algBytes.CopyTo(aad, offset);
        offset += algBytes.Length;
        associatedData.CopyTo(aad.AsSpan(offset));
        return aad;
    }

    private static (byte[] PrivateKey, byte[] PublicKey) GenerateX25519KeyPair()
    {
        var gen = new X25519KeyPairGenerator();
        gen.Init(new X25519KeyGenerationParameters(BcRandom.Value!));
        var pair = gen.GenerateKeyPair();
        return (
            ((X25519PrivateKeyParameters)pair.Private).GetEncoded(),
            ((X25519PublicKeyParameters)pair.Public).GetEncoded());
    }

    private static byte[] CalculateX25519Agreement(byte[] privateKeyBytes, byte[] peerPublicKeyBytes)
    {
        if (privateKeyBytes.Length != X25519KeyBytes || peerPublicKeyBytes.Length != X25519KeyBytes)
            throw new CryptographicException("Invalid X25519 key length.");
        var agreement = new X25519Agreement();
        agreement.Init(new X25519PrivateKeyParameters(privateKeyBytes));
        var secret = new byte[agreement.AgreementSize];
        try
        {
            agreement.CalculateAgreement(new X25519PublicKeyParameters(peerPublicKeyBytes), secret);
        }
        catch (InvalidOperationException error)
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new CryptographicException("X25519 agreement rejected an invalid or low-order public key.", error);
        }
        Span<byte> zero = stackalloc byte[X25519KeyBytes];
        if (CryptographicOperations.FixedTimeEquals(secret, zero))
        {
            CryptographicOperations.ZeroMemory(secret);
            throw new CryptographicException("X25519 agreement produced an all-zero shared secret.");
        }
        return secret;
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

    private static (byte[] Ciphertext, byte[] SharedSecret) EncapsulateMlKem768(byte[] publicKey, bool forceBouncyCastleFallback)
    {
        if (!forceBouncyCastleFallback && MLKem.IsSupported)
        {
            using var kem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, publicKey.AsSpan());
            var ciphertext = new byte[MLKemAlgorithm.MLKem768.CiphertextSizeInBytes];
            var sharedSecret = new byte[MLKemAlgorithm.MLKem768.SharedSecretSizeInBytes];
            try
            {
                kem.Encapsulate(ciphertext.AsSpan(), sharedSecret.AsSpan());
                return (ciphertext, sharedSecret);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
                throw;
            }
        }
        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(new ParametersWithRandom(MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, publicKey), BcRandom.Value!));
        var bcCiphertext = new byte[encapsulator.EncapsulationLength];
        var bcSecret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(bcCiphertext, bcSecret);
        return (bcCiphertext, bcSecret);
    }

    private static byte[] DecapsulateMlKem768(byte[] privateKey, byte[] ciphertext, bool forceBouncyCastleFallback)
    {
        if (!forceBouncyCastleFallback && MLKem.IsSupported)
        {
            using var kem = privateKey.Length == MlKem768PrivateSeedBytes
                ? MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, privateKey.AsSpan())
                : MLKem.ImportDecapsulationKey(MLKemAlgorithm.MLKem768, privateKey.AsSpan());
            var sharedSecret = new byte[MLKemAlgorithm.MLKem768.SharedSecretSizeInBytes];
            try
            {
                kem.Decapsulate(ciphertext.AsSpan(), sharedSecret.AsSpan());
                return sharedSecret;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(sharedSecret);
                throw;
            }
        }
        var bcPriv = privateKey.Length == MlKem768PrivateSeedBytes
            ? MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, privateKey)
            : MLKemPrivateKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, privateKey);
        var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
        decapsulator.Init(bcPriv);
        var bcSecret = new byte[decapsulator.SecretLength];
        decapsulator.Decapsulate(ciphertext, bcSecret);
        return bcSecret;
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

    private static byte[] SignMlDsa65(byte[] privateKey, byte[] message, bool forceBouncyCastleFallback)
    {
        if (!forceBouncyCastleFallback && MLDsa.IsSupported)
        {
            using var dsa = privateKey.Length == MlDsa65PrivateSeedBytes
                ? MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa65, privateKey.AsSpan())
                : MLDsa.ImportMLDsaPrivateKey(MLDsaAlgorithm.MLDsa65, privateKey.AsSpan());
            var sig = new byte[MLDsaAlgorithm.MLDsa65.SignatureSizeInBytes];
            dsa.SignData(message.AsSpan(), sig.AsSpan());
            if (sig.Length != MlDsa65SignatureBytes)
                throw new CryptographicException($"Unexpected ML-DSA-65 signature length: {sig.Length}.");
            return sig;
        }
        var bcPriv = privateKey.Length == MlDsa65PrivateSeedBytes
            ? MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, privateKey)
            : MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, privateKey);
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
        signer.Init(forSigning: true, bcPriv);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static bool VerifyMlDsa65(byte[] publicKey, byte[] message, byte[] signature, bool forceBouncyCastleFallback)
    {
        try
        {
            if (!forceBouncyCastleFallback && MLDsa.IsSupported)
            {
                using var dsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, publicKey.AsSpan());
                return dsa.VerifyData(message.AsSpan(), signature.AsSpan());
            }
            var bcPub = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, publicKey);
            var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
            verifier.Init(forSigning: false, bcPub);
            verifier.BlockUpdate(message, 0, message.Length);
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
            CryptographicOperations.ZeroMemory(buffer);
    }

    private static byte[] DeriveHybridAesKey(
        byte[] x25519Secret,
        byte[] kemSecret,
        byte[] ephemeralX25519Public,
        byte[] recipientX25519Public,
        byte[] kemCiphertext)
    {
        var ikm = new byte[x25519Secret.Length + kemSecret.Length];
        x25519Secret.CopyTo(ikm, 0);
        kemSecret.CopyTo(ikm, x25519Secret.Length);

        var transcript = new byte[ephemeralX25519Public.Length + recipientX25519Public.Length + kemCiphertext.Length];
        ephemeralX25519Public.CopyTo(transcript, 0);
        recipientX25519Public.CopyTo(transcript, ephemeralX25519Public.Length);
        kemCiphertext.CopyTo(transcript, ephemeralX25519Public.Length + recipientX25519Public.Length);
        var salt = SHA256.HashData(transcript);

        try
        {
            return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, AesKeyBytes, salt, EncryptionKdfInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    private static void ValidateEncryptionPublicKey(HybridEncryptionPublicKey recipient)
    {
        if (recipient.X25519PublicKey.Length != X25519KeyBytes)
            throw new CryptographicException("Invalid X25519 public key length.");
        if (recipient.MlKemPublicKey.Length != MlKem768PublicKeyBytes)
            throw new CryptographicException("Invalid ML-KEM-768 public key length.");
    }
}
