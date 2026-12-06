using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Dsh.Transport.Pqc;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Dsh.Tests;

public sealed class HybridPqCryptoTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HybridEncryption_RoundTripsAndInteroperatesBetweenNativeAndBouncyCastle(
        bool encryptWithFallback,
        bool decryptWithFallback)
    {
        var keyPair = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: decryptWithFallback);
        var plaintext = Encoding.UTF8.GetBytes("pqc-transport-confidential-payload");
        var aad = Encoding.UTF8.GetBytes("transport-handshake-v1");

        var envelope = HybridPqCrypto.Encrypt(keyPair.PublicKey, plaintext, aad, encryptWithFallback);
        Assert.Equal(HybridPqCrypto.EnvelopeVersion, envelope.Version);
        Assert.Equal(HybridPqCrypto.HybridEncryptionAlgorithm, envelope.Algorithm);
        Assert.Equal(HybridPqCrypto.X25519KeyBytes, envelope.EphemeralX25519PublicKey.Length);
        Assert.Equal(HybridPqCrypto.AesNonceBytes, envelope.Nonce.Length);
        Assert.Equal(HybridPqCrypto.AesTagBytes, envelope.Tag.Length);
        Assert.Equal(HybridPqCrypto.MlKem768CiphertextBytes, envelope.MlKemCiphertext.Length);

        var decrypted = HybridPqCrypto.Decrypt(keyPair, envelope, aad, decryptWithFallback);
        Assert.Equal(plaintext, decrypted);

        var emptyDecrypted = HybridPqCrypto.Decrypt(
            keyPair,
            HybridPqCrypto.Encrypt(keyPair.PublicKey, [], [], encryptWithFallback),
            [],
            decryptWithFallback);
        Assert.Empty(emptyDecrypted);

        var tamperedCipher = (byte[])envelope.Ciphertext.Clone();
        tamperedCipher[0] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Ciphertext = tamperedCipher }, aad, decryptWithFallback));

        var tamperedTag = (byte[])envelope.Tag.Clone();
        tamperedTag[0] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Tag = tamperedTag }, aad, decryptWithFallback));

        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope, Encoding.UTF8.GetBytes("wrong-aad"), decryptWithFallback));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HybridSignatures_VerifyAcrossNativeAndBouncyCastleAndRejectTampering(
        bool signWithFallback,
        bool verifyWithFallback)
    {
        var keyPair = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: signWithFallback);
        var payload = Encoding.UTF8.GetBytes("transport-channel-attestation-v1");

        var signature = HybridPqCrypto.Sign(keyPair, payload, forceBouncyCastleFallback: signWithFallback);
        Assert.Equal(HybridPqCrypto.SignatureVersion, signature.Version);
        Assert.Equal(HybridPqCrypto.HybridSignatureAlgorithm, signature.Algorithm);
        Assert.Equal(HybridPqCrypto.Ed25519SignatureBytes, signature.Ed25519Signature.Length);
        Assert.Equal(HybridPqCrypto.MlDsa65SignatureBytes, signature.MlDsaSignature.Length);
        Assert.True(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature, forceBouncyCastleFallback: verifyWithFallback));

        var emptySig = HybridPqCrypto.Sign(keyPair, [], forceBouncyCastleFallback: signWithFallback);
        Assert.True(HybridPqCrypto.Verify(keyPair.PublicKey, [], emptySig, forceBouncyCastleFallback: verifyWithFallback));

        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, Encoding.UTF8.GetBytes("tampered"), signature, verifyWithFallback));

        var badEd = (byte[])signature.Ed25519Signature.Clone();
        badEd[0] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Ed25519Signature = badEd }, verifyWithFallback));

        var badDsa = (byte[])signature.MlDsaSignature.Clone();
        badDsa[10] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { MlDsaSignature = badDsa }, verifyWithFallback));

        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Algorithm = "ed25519-only" }, verifyWithFallback));
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Version = 2 }, verifyWithFallback));
        Assert.False(HybridPqCrypto.Verify(null!, payload, signature, verifyWithFallback));
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, null!, verifyWithFallback));
    }

    [Fact]
    public void HybridEncryption_BindsEnvelopeMetadataIntoAadAndRejectsLowOrderX25519Keys()
    {
        var keyPair = HybridPqCrypto.GenerateEncryptionKeyPair();
        var plaintext = Encoding.UTF8.GetBytes("bound-envelope-payload");
        var aad = Encoding.UTF8.GetBytes("context-1");

        var envelope = HybridPqCrypto.Encrypt(keyPair.PublicKey, plaintext, aad);
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Version = 2 }, aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Algorithm = "x25519-only" }, aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { EphemeralX25519PublicKey = new byte[HybridPqCrypto.X25519KeyBytes] }, aad));

        var orderFourPoint = new byte[HybridPqCrypto.X25519KeyBytes];
        orderFourPoint[0] = 0x01;
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { EphemeralX25519PublicKey = orderFourPoint }, aad));

        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.Encrypt(keyPair.PublicKey with { X25519PublicKey = new byte[HybridPqCrypto.X25519KeyBytes] }, plaintext, aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.Encrypt(keyPair.PublicKey with { X25519PublicKey = orderFourPoint }, plaintext, aad));

        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { MlKemCiphertext = new byte[HybridPqCrypto.MlKem768CiphertextBytes] }, aad));
    }

    [Fact]
    public void HybridCrypto_CrossBackendPrivateKeyEncodingImport_Interoperates()
    {
        var plaintext = Encoding.UTF8.GetBytes("cross-backend-private-key-encoding-interop");
        var aad = Encoding.UTF8.GetBytes("interop-aad");

        var bcEnc = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: true);
        Assert.Equal(HybridPqCrypto.MlKem768PrivateKeyBytes, bcEnc.MlKemPrivateKey.Length);
        var nativeEnv = HybridPqCrypto.Encrypt(bcEnc.PublicKey, plaintext, aad, forceBouncyCastleFallback: false);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(bcEnc, nativeEnv, aad, forceBouncyCastleFallback: false));

        var nativeEnc = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: false);
        Assert.Equal(HybridPqCrypto.MlKem768PrivateKeyBytes, nativeEnc.MlKemPrivateKey.Length);
        var bcEnv = HybridPqCrypto.Encrypt(nativeEnc.PublicKey, plaintext, aad, forceBouncyCastleFallback: true);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(nativeEnc, bcEnv, aad, forceBouncyCastleFallback: true));

        var bcSign = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: true);
        Assert.Equal(HybridPqCrypto.MlDsa65PrivateKeyBytes, bcSign.MlDsaPrivateKey.Length);
        var sigFromNative = HybridPqCrypto.Sign(bcSign, plaintext, forceBouncyCastleFallback: false);
        Assert.Equal(HybridPqCrypto.MlDsa65SignatureBytes, sigFromNative.MlDsaSignature.Length);
        Assert.True(HybridPqCrypto.Verify(bcSign.PublicKey, plaintext, sigFromNative, forceBouncyCastleFallback: true));
        Assert.True(HybridPqCrypto.Verify(bcSign.PublicKey, plaintext, sigFromNative, forceBouncyCastleFallback: false));

        var nativeSign = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: false);
        Assert.Equal(HybridPqCrypto.MlDsa65PrivateKeyBytes, nativeSign.MlDsaPrivateKey.Length);
        var sigFromBc = HybridPqCrypto.Sign(nativeSign, plaintext, forceBouncyCastleFallback: true);
        Assert.Equal(HybridPqCrypto.MlDsa65SignatureBytes, sigFromBc.MlDsaSignature.Length);
        Assert.True(HybridPqCrypto.Verify(nativeSign.PublicKey, plaintext, sigFromBc, forceBouncyCastleFallback: false));
        Assert.True(HybridPqCrypto.Verify(nativeSign.PublicKey, plaintext, sigFromBc, forceBouncyCastleFallback: true));
    }

    [Fact]
    public void HybridCrypto_CrossBackendPrivateKeySeedImport_Interoperates()
    {
        var plaintext = Encoding.UTF8.GetBytes("cross-backend-private-key-seed-interop");
        var aad = Encoding.UTF8.GetBytes("seed-interop-aad");
        var random = new SecureRandom();

        var baseEnc = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: true);
        var kemGen = new MLKemKeyPairGenerator();
        kemGen.Init(new MLKemKeyGenerationParameters(random, MLKemParameters.ml_kem_768));
        var bcKemPair = kemGen.GenerateKeyPair();
        var bcKemSeed = ((MLKemPrivateKeyParameters)bcKemPair.Private).GetSeed()!;
        var bcKemPub = ((MLKemPublicKeyParameters)bcKemPair.Public).GetEncoded();
        Assert.Equal(HybridPqCrypto.MlKem768PrivateSeedBytes, bcKemSeed.Length);

        var bcSeedEnc = baseEnc with { MlKemPrivateKey = bcKemSeed, MlKemPublicKey = bcKemPub };
        var envFromNative = HybridPqCrypto.Encrypt(bcSeedEnc.PublicKey, plaintext, aad, forceBouncyCastleFallback: false);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(bcSeedEnc, envFromNative, aad, forceBouncyCastleFallback: false));
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(bcSeedEnc, envFromNative, aad, forceBouncyCastleFallback: true));

        var baseSign = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: true);
        var dsaGen = new MLDsaKeyPairGenerator();
        dsaGen.Init(new MLDsaKeyGenerationParameters(random, MLDsaParameters.ml_dsa_65));
        var bcDsaPair = dsaGen.GenerateKeyPair();
        var bcDsaSeed = ((MLDsaPrivateKeyParameters)bcDsaPair.Private).GetSeed()!;
        var bcDsaPub = ((MLDsaPublicKeyParameters)bcDsaPair.Public).GetEncoded();
        Assert.Equal(HybridPqCrypto.MlDsa65PrivateSeedBytes, bcDsaSeed.Length);

        var bcSeedSign = baseSign with { MlDsaPrivateKey = bcDsaSeed, MlDsaPublicKey = bcDsaPub };
        var sigNative = HybridPqCrypto.Sign(bcSeedSign, plaintext, forceBouncyCastleFallback: false);
        var sigBc = HybridPqCrypto.Sign(bcSeedSign, plaintext, forceBouncyCastleFallback: true);
        Assert.True(HybridPqCrypto.Verify(bcSeedSign.PublicKey, plaintext, sigNative, forceBouncyCastleFallback: true));
        Assert.True(HybridPqCrypto.Verify(bcSeedSign.PublicKey, plaintext, sigNative, forceBouncyCastleFallback: false));
        Assert.True(HybridPqCrypto.Verify(bcSeedSign.PublicKey, plaintext, sigBc, forceBouncyCastleFallback: false));
        Assert.True(HybridPqCrypto.Verify(bcSeedSign.PublicKey, plaintext, sigBc, forceBouncyCastleFallback: true));

        if (MLKem.IsSupported)
        {
            using var nativeKem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
            var nativeSeedEnc = baseEnc with
            {
                MlKemPrivateKey = nativeKem.ExportPrivateSeed(),
                MlKemPublicKey = nativeKem.ExportEncapsulationKey(),
            };
            var envFromBc = HybridPqCrypto.Encrypt(nativeSeedEnc.PublicKey, plaintext, aad, forceBouncyCastleFallback: true);
            Assert.Equal(plaintext, HybridPqCrypto.Decrypt(nativeSeedEnc, envFromBc, aad, forceBouncyCastleFallback: true));
            Assert.Equal(plaintext, HybridPqCrypto.Decrypt(nativeSeedEnc, envFromBc, aad, forceBouncyCastleFallback: false));
        }

        if (MLDsa.IsSupported)
        {
            using var nativeDsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
            var nativeSeedSign = baseSign with
            {
                MlDsaPrivateKey = nativeDsa.ExportMLDsaPrivateSeed(),
                MlDsaPublicKey = nativeDsa.ExportMLDsaPublicKey(),
            };
            var sigFromBc = HybridPqCrypto.Sign(nativeSeedSign, plaintext, forceBouncyCastleFallback: true);
            var sigFromNative = HybridPqCrypto.Sign(nativeSeedSign, plaintext, forceBouncyCastleFallback: false);
            Assert.True(HybridPqCrypto.Verify(nativeSeedSign.PublicKey, plaintext, sigFromBc, forceBouncyCastleFallback: false));
            Assert.True(HybridPqCrypto.Verify(nativeSeedSign.PublicKey, plaintext, sigFromBc, forceBouncyCastleFallback: true));
            Assert.True(HybridPqCrypto.Verify(nativeSeedSign.PublicKey, plaintext, sigFromNative, forceBouncyCastleFallback: true));
            Assert.True(HybridPqCrypto.Verify(nativeSeedSign.PublicKey, plaintext, sigFromNative, forceBouncyCastleFallback: false));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HybridEncryption_CompactJsonAndUtf8RoundTripAndRejectMalformedPayloads(
        bool encryptWithFallback,
        bool decryptWithFallback)
    {
        var keyPair = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: decryptWithFallback);
        var plaintext = Encoding.UTF8.GetBytes("compact-json-payload");
        var aad = Encoding.UTF8.GetBytes("compact-aad-v1");

        var compactJson = HybridPqCrypto.EncryptToCompactJson(
            keyPair.PublicKey,
            plaintext,
            aad,
            forceBouncyCastleFallback: encryptWithFallback);
        Assert.DoesNotContain("\n", compactJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u002B", compactJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"version\":1", compactJson, StringComparison.Ordinal);
        Assert.Contains($"\"algorithm\":\"{HybridPqCrypto.HybridEncryptionAlgorithm}\"", compactJson, StringComparison.Ordinal);

        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, compactJson, aad, decryptWithFallback));
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, Encoding.UTF8.GetBytes(compactJson), aad, decryptWithFallback));

        var compactUtf8 = HybridPqCrypto.EncryptToCompactUtf8(
            keyPair.PublicKey,
            plaintext,
            aad,
            forceBouncyCastleFallback: encryptWithFallback);
        var compactUtf8String = Encoding.UTF8.GetString(compactUtf8);
        Assert.DoesNotContain("\\u002B", compactUtf8String, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, compactUtf8, aad, decryptWithFallback));
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, compactUtf8String, aad, decryptWithFallback));

        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, compactJson, Encoding.UTF8.GetBytes("wrong-aad"), decryptWithFallback));
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, compactUtf8, Encoding.UTF8.GetBytes("wrong-aad"), decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{not-valid-json", aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{}", aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "null", aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, ReadOnlySpan<byte>.Empty, aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "null"u8, aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{}"u8, aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, [0xFF, 0xFE], aad, decryptWithFallback));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void HybridBinaryWire_RoundTripsAndRejectsMalformedOrTamperedPayloads(
        bool encryptWithFallback,
        bool decryptWithFallback)
    {
        var encKeyPair = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: decryptWithFallback);
        var plaintext = Encoding.UTF8.GetBytes("binary-wire-payload");
        var aad = Encoding.UTF8.GetBytes("binary-wire-aad");

        var wireBytes = HybridPqCrypto.EncryptToBytes(encKeyPair.PublicKey, plaintext, aad, encryptWithFallback);
        var expectedHeaderBytes = 1 + sizeof(ushort) + Encoding.UTF8.GetByteCount(HybridPqCrypto.HybridEncryptionAlgorithm);
        var expectedEnvelopeBytes = expectedHeaderBytes
            + HybridPqCrypto.X25519KeyBytes
            + HybridPqCrypto.MlKem768CiphertextBytes
            + HybridPqCrypto.AesNonceBytes
            + HybridPqCrypto.AesTagBytes
            + plaintext.Length;
        Assert.Equal(expectedEnvelopeBytes, wireBytes.Length);
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromBytes(encKeyPair, wireBytes, aad, decryptWithFallback));

        var parsedEnvelope = HybridPqCrypto.DeserializeEnvelope(wireBytes);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(encKeyPair, parsedEnvelope, aad, decryptWithFallback));
        Assert.Equal(wireBytes, HybridPqCrypto.SerializeEnvelope(parsedEnvelope));

        var emptyWire = HybridPqCrypto.EncryptToBytes(encKeyPair.PublicKey, [], [], encryptWithFallback);
        Assert.Empty(HybridPqCrypto.DecryptFromBytes(encKeyPair, emptyWire, [], decryptWithFallback));

        var classicEnvelope = HybridPqCrypto.Encrypt(encKeyPair.PublicKey, plaintext, aad, encryptWithFallback);
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromBytes(encKeyPair, HybridPqCrypto.SerializeEnvelope(classicEnvelope), aad, decryptWithFallback));

        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, [], aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, wireBytes.AsSpan(0, 2), aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, emptyWire.AsSpan(0, emptyWire.Length - 1), [], decryptWithFallback));

        var zeroAlgLen = (byte[])wireBytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(zeroAlgLen.AsSpan(1, sizeof(ushort)), 0);
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeEnvelope(zeroAlgLen));

        var badUtf8Alg = (byte[])wireBytes.Clone();
        badUtf8Alg[3] = 0xFF;
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeEnvelope(badUtf8Alg));

        var badVersion = (byte[])wireBytes.Clone();
        badVersion[0] = 2;
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, badVersion, aad, decryptWithFallback));

        var badAlgWire = HybridPqCrypto.SerializeEnvelope(parsedEnvelope with { Algorithm = "x25519-only" });
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, badAlgWire, aad, decryptWithFallback));

        var zeroEphemeral = (byte[])wireBytes.Clone();
        zeroEphemeral.AsSpan(expectedHeaderBytes, HybridPqCrypto.X25519KeyBytes).Clear();
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, zeroEphemeral, aad, decryptWithFallback));

        var tamperedWireCipher = (byte[])wireBytes.Clone();
        tamperedWireCipher[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, tamperedWireCipher, aad, decryptWithFallback));

        var signKeyPair = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: encryptWithFallback);
        var signature = HybridPqCrypto.Sign(signKeyPair, plaintext, encryptWithFallback);
        var sigWire = HybridPqCrypto.SerializeSignature(signature);
        var expectedSigBytes = 1
            + sizeof(ushort)
            + Encoding.UTF8.GetByteCount(HybridPqCrypto.HybridSignatureAlgorithm)
            + HybridPqCrypto.Ed25519SignatureBytes
            + HybridPqCrypto.MlDsa65SignatureBytes;
        Assert.Equal(expectedSigBytes, sigWire.Length);

        var parsedSig = HybridPqCrypto.DeserializeSignature(sigWire);
        Assert.Equal(sigWire, HybridPqCrypto.SerializeSignature(parsedSig));
        Assert.True(HybridPqCrypto.Verify(signKeyPair.PublicKey, plaintext, parsedSig, decryptWithFallback));

        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeSignature(sigWire.AsSpan(0, sigWire.Length - 1)));
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeSignature([.. sigWire, 0x00]));

        var badSigAlgUtf8 = (byte[])sigWire.Clone();
        badSigAlgUtf8[3] = 0xFF;
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeSignature(badSigAlgUtf8));

        var tamperedSigWire = (byte[])sigWire.Clone();
        tamperedSigWire[^1] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(signKeyPair.PublicKey, plaintext, HybridPqCrypto.DeserializeSignature(tamperedSigWire), decryptWithFallback));
    }

    [Fact]
    public void HybridKeyPairs_CachePublicKeyAndPreserveValueEqualityAcrossWithMutations()
    {
        var enc = HybridPqCrypto.GenerateEncryptionKeyPair();
        var encUncachedClone = enc with { };
        var encPub1 = enc.PublicKey;
        var encPub2 = enc.PublicKey;
        Assert.Same(encPub1, encPub2);
        Assert.Equal(enc, encUncachedClone);
        Assert.Equal(enc.GetHashCode(), encUncachedClone.GetHashCode());

        var encClone = enc with { };
        Assert.Equal(enc, encClone);
        Assert.Equal(enc.GetHashCode(), encClone.GetHashCode());
        _ = encClone.PublicKey;
        Assert.Equal(enc, encClone);

        var encPrivChanged = enc with { X25519PrivateKey = new byte[HybridPqCrypto.X25519KeyBytes] };
        Assert.Same(encPub1, encPrivChanged.PublicKey);
        Assert.NotEqual(enc, encPrivChanged);

        var newX25519Pub = (byte[])enc.X25519PublicKey.Clone();
        var encXUpdated = enc with { X25519PublicKey = newX25519Pub };
        Assert.NotSame(encPub1, encXUpdated.PublicKey);
        Assert.Same(newX25519Pub, encXUpdated.PublicKey.X25519PublicKey);
        Assert.NotEqual(enc, encXUpdated);

        var newKemPub = (byte[])enc.MlKemPublicKey.Clone();
        var encKemUpdated = enc with { MlKemPublicKey = newKemPub };
        Assert.NotSame(encPub1, encKemUpdated.PublicKey);
        Assert.Same(newKemPub, encKemUpdated.PublicKey.MlKemPublicKey);

        var sign = HybridPqCrypto.GenerateSigningKeyPair();
        var signPub1 = sign.PublicKey;
        var signPub2 = sign.PublicKey;
        Assert.Same(signPub1, signPub2);

        var signClone = sign with { };
        Assert.Equal(sign, signClone);
        Assert.Equal(sign.GetHashCode(), signClone.GetHashCode());
        _ = signClone.PublicKey;
        Assert.Equal(sign, signClone);

        var signPrivChanged = sign with { Ed25519PrivateKey = new byte[HybridPqCrypto.Ed25519KeyBytes] };
        Assert.Same(signPub1, signPrivChanged.PublicKey);
        Assert.NotEqual(sign, signPrivChanged);

        var newEdPub = (byte[])sign.Ed25519PublicKey.Clone();
        var signEdUpdated = sign with { Ed25519PublicKey = newEdPub };
        Assert.NotSame(signPub1, signEdUpdated.PublicKey);
        Assert.Same(newEdPub, signEdUpdated.PublicKey.Ed25519PublicKey);

        var newDsaPub = (byte[])sign.MlDsaPublicKey.Clone();
        var signDsaUpdated = sign with { MlDsaPublicKey = newDsaPub };
        Assert.NotSame(signPub1, signDsaUpdated.PublicKey);
        Assert.Same(newDsaPub, signDsaUpdated.PublicKey.MlDsaPublicKey);
    }

    [Fact]
    public void HybridDtoHelpers_RoundTripWireRepresentations()
    {
        var encKeyPair = HybridPqCrypto.GenerateEncryptionKeyPair();
        var signKeyPair = HybridPqCrypto.GenerateSigningKeyPair();
        var payload = Encoding.UTF8.GetBytes("dto-wire-roundtrip");

        var encPubDto = HybridEncryptionPublicKeyDto.FromKey(encKeyPair.PublicKey);
        var restoredEncPub = encPubDto.ToKey();
        Assert.Equal(encKeyPair.PublicKey.X25519PublicKey, restoredEncPub.X25519PublicKey);
        Assert.Equal(encKeyPair.PublicKey.MlKemPublicKey, restoredEncPub.MlKemPublicKey);

        var signPubDto = HybridSigningPublicKeyDto.FromKey(signKeyPair.PublicKey);
        var restoredSignPub = signPubDto.ToKey();
        Assert.Equal(signKeyPair.PublicKey.Ed25519PublicKey, restoredSignPub.Ed25519PublicKey);
        Assert.Equal(signKeyPair.PublicKey.MlDsaPublicKey, restoredSignPub.MlDsaPublicKey);

        var envelope = HybridPqCrypto.Encrypt(restoredEncPub, payload);
        var restoredEnvelope = HybridEncryptedEnvelopeDto.FromEnvelope(envelope).ToEnvelope();
        Assert.Equal(payload, HybridPqCrypto.Decrypt(encKeyPair, restoredEnvelope));

        var signature = HybridPqCrypto.Sign(signKeyPair, payload);
        var restoredSignature = HybridSignatureDto.FromSignature(signature).ToSignature();
        Assert.True(HybridPqCrypto.Verify(restoredSignPub, payload, restoredSignature));
    }
}
