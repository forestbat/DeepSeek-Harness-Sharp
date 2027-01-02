using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Dsh.Transport;

namespace Dsh.Tests;

public sealed class HybridPqCryptoTests
{
    [Fact]
    public void HybridEncryption_RoundTripsAndRejectsTampering()
    {
        RequirePlatformSupport();
        var keyPair = HybridPqCrypto.GenerateEncryptionKeyPair();
        var plaintext = Encoding.UTF8.GetBytes("pqc-transport-confidential-payload");
        var aad = Encoding.UTF8.GetBytes("transport-handshake-v1");

        var envelope = HybridPqCrypto.Encrypt(keyPair.PublicKey, plaintext, aad);
        Assert.Equal(HybridPqCrypto.EnvelopeVersion, envelope.Version);
        Assert.Equal(HybridPqCrypto.HybridEncryptionAlgorithm, envelope.Algorithm);
        Assert.Equal(HybridPqCrypto.X25519KeyBytes, envelope.EphemeralX25519PublicKey.Length);
        Assert.Equal(HybridPqCrypto.AesNonceBytes, envelope.Nonce.Length);
        Assert.Equal(HybridPqCrypto.AesTagBytes, envelope.Tag.Length);
        Assert.Equal(HybridPqCrypto.MlKem768CiphertextBytes, envelope.MlKemCiphertext.Length);

        var decrypted = HybridPqCrypto.Decrypt(keyPair, envelope, aad);
        Assert.Equal(plaintext, decrypted);

        var emptyDecrypted = HybridPqCrypto.Decrypt(keyPair, HybridPqCrypto.Encrypt(keyPair.PublicKey, [], []), []);
        Assert.Empty(emptyDecrypted);

        var tamperedCipher = (byte[])envelope.Ciphertext.Clone();
        tamperedCipher[0] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Ciphertext = tamperedCipher }, aad));

        var tamperedTag = (byte[])envelope.Tag.Clone();
        tamperedTag[0] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Tag = tamperedTag }, aad));

        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope, Encoding.UTF8.GetBytes("wrong-aad")));
    }

    [Fact]
    public void HybridSignatures_VerifyAndRejectTampering()
    {
        RequirePlatformSupport();
        var keyPair = HybridPqCrypto.GenerateSigningKeyPair();
        var payload = Encoding.UTF8.GetBytes("transport-channel-attestation-v1");

        var signature = HybridPqCrypto.Sign(keyPair, payload);
        Assert.Equal(HybridPqCrypto.SignatureVersion, signature.Version);
        Assert.Equal(HybridPqCrypto.HybridSignatureAlgorithm, signature.Algorithm);
        Assert.Equal(HybridPqCrypto.Ed25519SignatureBytes, signature.Ed25519Signature.Length);
        Assert.Equal(HybridPqCrypto.MlDsa65SignatureBytes, signature.MlDsaSignature.Length);
        Assert.True(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature));

        var emptySig = HybridPqCrypto.Sign(keyPair, []);
        Assert.True(HybridPqCrypto.Verify(keyPair.PublicKey, [], emptySig));

        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, Encoding.UTF8.GetBytes("tampered"), signature));

        var badEd = (byte[])signature.Ed25519Signature.Clone();
        badEd[0] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Ed25519Signature = badEd }));

        var badDsa = (byte[])signature.MlDsaSignature.Clone();
        badDsa[10] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { MlDsaSignature = badDsa }));

        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Algorithm = "ed25519-only" }));
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Version = 2 }));
        Assert.False(HybridPqCrypto.Verify(null!, payload, signature));
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, null!));
    }

    [Fact]
    public void HybridEncryption_BindsEnvelopeMetadataIntoAadAndRejectsLowOrderX25519Keys()
    {
        RequirePlatformSupport();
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
    public void HybridCrypto_AcceptsSeedAndExpandedPrivateKeyEncodings()
    {
        RequirePlatformSupport();
        var plaintext = Encoding.UTF8.GetBytes("private-key-encoding-variants");
        var aad = Encoding.UTF8.GetBytes("encoding-aad");

        using var kem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
        var baseEnc = HybridPqCrypto.GenerateEncryptionKeyPair();
        var seedEnc = baseEnc with
        {
            MlKemPrivateKey = kem.ExportPrivateSeed(),
            MlKemPublicKey = kem.ExportEncapsulationKey(),
        };
        var expandedEnc = baseEnc with
        {
            MlKemPrivateKey = kem.ExportDecapsulationKey(),
            MlKemPublicKey = kem.ExportEncapsulationKey(),
        };
        Assert.Equal(HybridPqCrypto.MlKem768PrivateSeedBytes, seedEnc.MlKemPrivateKey.Length);
        Assert.Equal(HybridPqCrypto.MlKem768PrivateKeyBytes, expandedEnc.MlKemPrivateKey.Length);
        var envelope = HybridPqCrypto.Encrypt(seedEnc.PublicKey, plaintext, aad);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(seedEnc, envelope, aad));
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(expandedEnc, envelope, aad));

        using var dsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa65);
        var baseSign = HybridPqCrypto.GenerateSigningKeyPair();
        var seedSign = baseSign with
        {
            MlDsaPrivateKey = dsa.ExportMLDsaPrivateSeed(),
            MlDsaPublicKey = dsa.ExportMLDsaPublicKey(),
        };
        var expandedSign = baseSign with
        {
            MlDsaPrivateKey = dsa.ExportMLDsaPrivateKey(),
            MlDsaPublicKey = dsa.ExportMLDsaPublicKey(),
        };
        Assert.Equal(HybridPqCrypto.MlDsa65PrivateSeedBytes, seedSign.MlDsaPrivateKey.Length);
        Assert.Equal(HybridPqCrypto.MlDsa65PrivateKeyBytes, expandedSign.MlDsaPrivateKey.Length);
        var seedSig = HybridPqCrypto.Sign(seedSign, plaintext);
        var expandedSig = HybridPqCrypto.Sign(expandedSign, plaintext);
        Assert.True(HybridPqCrypto.Verify(seedSign.PublicKey, plaintext, seedSig));
        Assert.True(HybridPqCrypto.Verify(expandedSign.PublicKey, plaintext, expandedSig));
        Assert.True(HybridPqCrypto.Verify(expandedSign.PublicKey, plaintext, seedSig));
        Assert.True(HybridPqCrypto.Verify(seedSign.PublicKey, plaintext, expandedSig));
    }

    [Fact]
    public void HybridEncryption_CompactJsonAndUtf8RoundTripAndRejectMalformedPayloads()
    {
        RequirePlatformSupport();
        var keyPair = HybridPqCrypto.GenerateEncryptionKeyPair();
        var plaintext = Encoding.UTF8.GetBytes("compact-json-payload");
        var aad = Encoding.UTF8.GetBytes("compact-aad-v1");

        var compactJson = HybridPqCrypto.EncryptToCompactJson(keyPair.PublicKey, plaintext, aad);
        Assert.DoesNotContain("\n", compactJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u002B", compactJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"version\":1", compactJson, StringComparison.Ordinal);
        Assert.Contains($"\"algorithm\":\"{HybridPqCrypto.HybridEncryptionAlgorithm}\"", compactJson, StringComparison.Ordinal);

        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, compactJson, aad));
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, Encoding.UTF8.GetBytes(compactJson), aad));

        var compactUtf8 = HybridPqCrypto.EncryptToCompactUtf8(keyPair.PublicKey, plaintext, aad);
        var compactUtf8String = Encoding.UTF8.GetString(compactUtf8);
        Assert.DoesNotContain("\\u002B", compactUtf8String, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, compactUtf8, aad));
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromCompactJson(keyPair, compactUtf8String, aad));

        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, compactJson, Encoding.UTF8.GetBytes("wrong-aad")));
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, compactUtf8, Encoding.UTF8.GetBytes("wrong-aad")));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{not-valid-json", aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{}", aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "null", aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, ReadOnlySpan<byte>.Empty, aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "null"u8, aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, "{}"u8, aad));
        Assert.Throws<CryptographicException>(() =>
            HybridPqCrypto.DecryptFromCompactJson(keyPair, [0xFF, 0xFE], aad));
    }

    [Fact]
    public void HybridBinaryWire_RoundTripsAndRejectsMalformedOrTamperedPayloads()
    {
        RequirePlatformSupport();
        var encKeyPair = HybridPqCrypto.GenerateEncryptionKeyPair();
        var plaintext = Encoding.UTF8.GetBytes("binary-wire-payload");
        var aad = Encoding.UTF8.GetBytes("binary-wire-aad");

        var wireBytes = HybridPqCrypto.EncryptToBytes(encKeyPair.PublicKey, plaintext, aad);
        var expectedHeaderBytes = 1 + sizeof(ushort) + Encoding.UTF8.GetByteCount(HybridPqCrypto.HybridEncryptionAlgorithm);
        var expectedEnvelopeBytes = expectedHeaderBytes
            + HybridPqCrypto.X25519KeyBytes
            + HybridPqCrypto.MlKem768CiphertextBytes
            + HybridPqCrypto.AesNonceBytes
            + HybridPqCrypto.AesTagBytes
            + plaintext.Length;
        Assert.Equal(expectedEnvelopeBytes, wireBytes.Length);
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromBytes(encKeyPair, wireBytes, aad));

        var parsedEnvelope = HybridPqCrypto.DeserializeEnvelope(wireBytes);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(encKeyPair, parsedEnvelope, aad));
        Assert.Equal(wireBytes, HybridPqCrypto.SerializeEnvelope(parsedEnvelope));

        var emptyWire = HybridPqCrypto.EncryptToBytes(encKeyPair.PublicKey, [], []);
        Assert.Empty(HybridPqCrypto.DecryptFromBytes(encKeyPair, emptyWire, []));

        var classicEnvelope = HybridPqCrypto.Encrypt(encKeyPair.PublicKey, plaintext, aad);
        Assert.Equal(plaintext, HybridPqCrypto.DecryptFromBytes(encKeyPair, HybridPqCrypto.SerializeEnvelope(classicEnvelope), aad));

        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, [], aad));
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, wireBytes.AsSpan(0, 2), aad));
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, emptyWire.AsSpan(0, emptyWire.Length - 1), []));

        var zeroAlgLen = (byte[])wireBytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(zeroAlgLen.AsSpan(1, sizeof(ushort)), 0);
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeEnvelope(zeroAlgLen));

        var badUtf8Alg = (byte[])wireBytes.Clone();
        badUtf8Alg[3] = 0xFF;
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeEnvelope(badUtf8Alg));

        var badVersion = (byte[])wireBytes.Clone();
        badVersion[0] = 2;
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, badVersion, aad));

        var badAlgWire = HybridPqCrypto.SerializeEnvelope(parsedEnvelope with { Algorithm = "x25519-only" });
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, badAlgWire, aad));

        var zeroEphemeral = (byte[])wireBytes.Clone();
        zeroEphemeral.AsSpan(expectedHeaderBytes, HybridPqCrypto.X25519KeyBytes).Clear();
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, zeroEphemeral, aad));

        var tamperedWireCipher = (byte[])wireBytes.Clone();
        tamperedWireCipher[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() => HybridPqCrypto.DecryptFromBytes(encKeyPair, tamperedWireCipher, aad));

        var signKeyPair = HybridPqCrypto.GenerateSigningKeyPair();
        var signature = HybridPqCrypto.Sign(signKeyPair, plaintext);
        var sigWire = HybridPqCrypto.SerializeSignature(signature);
        var expectedSigBytes = 1
            + sizeof(ushort)
            + Encoding.UTF8.GetByteCount(HybridPqCrypto.HybridSignatureAlgorithm)
            + HybridPqCrypto.Ed25519SignatureBytes
            + HybridPqCrypto.MlDsa65SignatureBytes;
        Assert.Equal(expectedSigBytes, sigWire.Length);

        var parsedSig = HybridPqCrypto.DeserializeSignature(sigWire);
        Assert.Equal(sigWire, HybridPqCrypto.SerializeSignature(parsedSig));
        Assert.True(HybridPqCrypto.Verify(signKeyPair.PublicKey, plaintext, parsedSig));

        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeSignature(sigWire.AsSpan(0, sigWire.Length - 1)));
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeSignature([.. sigWire, 0x00]));

        var badSigAlgUtf8 = (byte[])sigWire.Clone();
        badSigAlgUtf8[3] = 0xFF;
        Assert.Throws<CryptographicException>(() => HybridPqCrypto.DeserializeSignature(badSigAlgUtf8));

        var tamperedSigWire = (byte[])sigWire.Clone();
        tamperedSigWire[^1] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(signKeyPair.PublicKey, plaintext, HybridPqCrypto.DeserializeSignature(tamperedSigWire)));
    }

    [Fact]
    public void HybridKeyPairs_CachePublicKeyAndPreserveValueEqualityAcrossWithMutations()
    {
        RequirePlatformSupport();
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
        RequirePlatformSupport();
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

    private static void RequirePlatformSupport()
    {
        if (!MLKem.IsSupported || !MLDsa.IsSupported)
            Assert.Skip("System.Security.Cryptography ML-KEM and ML-DSA are not supported on this platform.");
    }
}