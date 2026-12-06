using System.Security.Cryptography;
using System.Text;
using Dsh.Transport;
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
    public void HybridEncryption_CompactJsonRoundTripsAndRejectsMalformedPayloads(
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

        var decrypted = HybridPqCrypto.DecryptFromCompactJson(
            keyPair,
            compactJson,
            aad,
            forceBouncyCastleFallback: decryptWithFallback);
        Assert.Equal(plaintext, decrypted);

        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, compactJson, Encoding.UTF8.GetBytes("wrong-aad"), decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{not-valid-json", aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{}", aad, decryptWithFallback));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "null", aad, decryptWithFallback));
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
