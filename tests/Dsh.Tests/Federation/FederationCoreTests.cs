using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace Dsh.Tests.Federation;

public sealed class FederationCoreTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("federation-core");

    public void Dispose() => TempTree.Delete(_root);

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
        var plaintext = Encoding.UTF8.GetBytes("fabric-inv1.confidential-payload-ticket");
        var aad = Encoding.UTF8.GetBytes("node-handshake-v1");

        var compactJson = HybridPqCrypto.EncryptToCompactJson(
            keyPair.PublicKey,
            plaintext,
            aad,
            forceBouncyCastleFallback: encryptWithFallback);
        var decrypted = HybridPqCrypto.DecryptFromCompactJson(
            keyPair,
            compactJson,
            aad,
            forceBouncyCastleFallback: decryptWithFallback);

        Assert.Equal(plaintext, decrypted);

        var envelope = HybridPqCrypto.Encrypt(keyPair.PublicKey, plaintext, aad, encryptWithFallback);
        Assert.Equal(HybridPqCrypto.EnvelopeVersion, envelope.Version);
        Assert.Equal(HybridPqCrypto.HybridEncryptionAlgorithm, envelope.Algorithm);
        Assert.Equal(HybridPqCrypto.AesNonceBytes, envelope.Nonce.Length);
        Assert.Equal(HybridPqCrypto.AesTagBytes, envelope.Tag.Length);
        Assert.Equal(HybridPqCrypto.MlKem768CiphertextBytes, envelope.MlKemCiphertext.Length);

        var tamperedCipher = (byte[])envelope.Ciphertext.Clone();
        tamperedCipher[0] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(() =>
            HybridPqCrypto.Decrypt(keyPair, envelope with { Ciphertext = tamperedCipher }, aad, decryptWithFallback));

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
        var payload = Encoding.UTF8.GetBytes("dsh-capability-card-v1");

        var signature = HybridPqCrypto.Sign(keyPair, payload, forceBouncyCastleFallback: signWithFallback);
        Assert.Equal(HybridPqCrypto.SignatureVersion, signature.Version);
        Assert.Equal(HybridPqCrypto.HybridSignatureAlgorithm, signature.Algorithm);
        Assert.True(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature, forceBouncyCastleFallback: verifyWithFallback));

        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, Encoding.UTF8.GetBytes("tampered"), signature, verifyWithFallback));

        var badEd = (byte[])signature.Ed25519Signature.Clone();
        badEd[0] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { Ed25519Signature = badEd }, verifyWithFallback));

        var badDsa = (byte[])signature.MlDsaSignature.Clone();
        badDsa[10] ^= 0x01;
        Assert.False(HybridPqCrypto.Verify(keyPair.PublicKey, payload, signature with { MlDsaSignature = badDsa }, verifyWithFallback));
    }

    [Fact]
    public void ProgressiveTrustEngine_EnforcesStagesWotAdmissionRevocationAndPersistence()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var home = new Dsh.Boot.HarnessHome(_root);
        var ctx = new Context();

        var rootKey = HybridPqCrypto.GenerateSigningKeyPair();
        var peerAKey = HybridPqCrypto.GenerateSigningKeyPair();
        var peerBKey = HybridPqCrypto.GenerateSigningKeyPair();

        var engine = new ProgressiveTrustEngine(ctx, home, clock);
        var peerA = engine.RegisterDiscovery("pk-a", "card-a", "Peer A", AgentId.Create("agent-a"), ["search"], peerAKey.PublicKey);
        Assert.Equal(TrustStage.Untrusted, peerA.Stage);
        Assert.False(peerA.Permissions.AllowMessaging);

        var probed1 = engine.RecordProbeResult("pk-a", success: true, autoPromoteAfterThreshold: true, requiredSuccessfulProbes: 2);
        Assert.Equal(TrustStage.Probing, probed1.Stage);
        Assert.True(probed1.Permissions.AllowMessaging);
        Assert.False(probed1.Permissions.AllowTaskDelegation);

        var probed2 = engine.RecordProbeResult("pk-a", success: true, autoPromoteAfterThreshold: true, requiredSuccessfulProbes: 2);
        Assert.Equal(TrustStage.Trusted, probed2.Stage);
        Assert.True(probed2.Permissions.AllowTaskDelegation);

        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        var expires = now + 86_400_000;
        var endorseSig = HybridPqCrypto.Sign(peerAKey, ProgressiveTrustEngine.CanonicalEndorsementBytes("pk-a", "pk-b", "delegation", now, expires));
        Assert.True(engine.AddEndorsement(
            new TrustEndorsement("end-ab", "pk-a", "pk-b", 1, "delegation", now, expires, HybridSignatureDto.FromSignature(endorseSig)),
            peerAKey.PublicKey));

        var caRejected = engine.EvaluateAdmission("pk-b", TrustAdmissionMode.CaOnly, new HashSet<string> { "pk-root" });
        Assert.False(caRejected.Admitted);

        var wotAdmitted = engine.EvaluateAdmission("pk-b", TrustAdmissionMode.DirectOrCommonTrustWot, new HashSet<string> { "pk-root" });
        Assert.True(wotAdmitted.Admitted);
        Assert.Equal(1, wotAdmitted.Hops);

        var rootEndorseA = HybridPqCrypto.Sign(rootKey, ProgressiveTrustEngine.CanonicalEndorsementBytes("pk-root", "pk-a", "root", now, expires));
        Assert.True(engine.AddEndorsement(
            new TrustEndorsement("end-root-a", "pk-root", "pk-a", 2, "root", now, expires, HybridSignatureDto.FromSignature(rootEndorseA)),
            rootKey.PublicKey));
        Assert.True(engine.EvaluateAdmission("pk-a", TrustAdmissionMode.CaOnly, new HashSet<string> { "pk-root" }).Admitted);

        engine.BindPrincipal(ProtocolKind.Nostr, "npub1example", AgentId.Create("agent-a"), "card-a");
        engine.BindPrincipal(ProtocolKind.DidWeb, "did:web:example.org", AgentId.Create("agent-a"), "card-a");
        Assert.Equal(AgentId.Create("agent-a"), engine.ResolveAgentId(ProtocolKind.Nostr, "npub1example"));
        Assert.Equal(2, engine.GetBindingsForAgent(AgentId.Create("agent-a")).Count);

        var revSig = HybridPqCrypto.Sign(rootKey, ProgressiveTrustEngine.CanonicalRevocationBytes("pk-root", "pk-b", "compromised"));
        engine.Revoke("pk-b", "pk-root", "compromised", revSig, rootKey.PublicKey);

        var afterRevoke = engine.EvaluateAdmission("pk-b", TrustAdmissionMode.DirectOrCommonTrustWot, new HashSet<string> { "pk-root" });
        Assert.False(afterRevoke.Admitted);
        Assert.Equal(TrustStage.Revoked, afterRevoke.Stage);
        Assert.False(engine.CheckInbound("pk-b", "msg-after-revoke", now).Accepted);

        // Reload from disk in a fresh engine instance to verify source-generated persistence.
        var reloaded = new ProgressiveTrustEngine(new Context(), home, clock);
        Assert.Equal(TrustStage.Trusted, reloaded.GetPeer("pk-a")?.Stage);
        Assert.Equal(TrustStage.Revoked, reloaded.GetPeer("pk-b")?.Stage);
        Assert.Equal(AgentId.Create("agent-a"), reloaded.ResolveAgentId(ProtocolKind.DidWeb, "did:web:example.org"));
    }

    [Fact]
    public void ReplayProtectionWindow_RejectsDuplicatesStaleTimestampsAndRateOverruns()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var window = new ReplayProtectionWindow(maxTrackedIds: 2, maxAgeMs: 60_000, maxRequestsPerWindow: 2, rateWindowMs: 10_000, clock: clock);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();

        Assert.True(window.TryAccept("peer-1", "id-1", now).Accepted);
        Assert.False(window.TryAccept("peer-1", "id-1", now).Accepted);
        Assert.True(window.TryAccept("peer-1", "id-2", now).Accepted);
        Assert.False(window.TryAccept("peer-1", "id-3", now).Accepted);

        clock.Advance(TimeSpan.FromSeconds(15));
        var later = clock.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.True(window.TryAccept("peer-1", "id-3", later).Accepted);
        Assert.False(window.TryAccept("peer-1", "id-stale", later - 120_000).Accepted);
    }

    [Fact]
    public void VerifiableCredentialService_ValidatesIssuerDidDocumentAndJsonRoundTrip()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var issuerKey = HybridPqCrypto.GenerateSigningKeyPair();
        var issuerDid = "did:web:issuer.example";
        var subjectDid = "did:web:agent.example";
        var didDoc = new DidDocument(
            issuerDid,
            VerificationMethod:
            [
                new DidVerificationMethod(
                    $"{issuerDid}#pq-1",
                    "HybridEd25519MLDsa65VerificationKey2026",
                    issuerDid,
                    HybridSigningKey: HybridSigningPublicKeyDto.FromKey(issuerKey.PublicKey)),
            ]);

        var vc = VerifiableCredentialService.Issue(
            issuerDid,
            subjectDid,
            ["VerifiableCredential", "AgentCapabilityCredential"],
            new Dictionary<string, string> { ["role"] = "verifier" },
            issuerKey,
            TimeSpan.FromMinutes(30),
            clock);

        var json = JsonSerializer.Serialize(vc, FederationJsonContext.Default.VerifiableCredential);
        var roundTripped = JsonSerializer.Deserialize(json, FederationJsonContext.Default.VerifiableCredential);
        Assert.NotNull(roundTripped);
        Assert.True(VerifiableCredentialService.Verify(roundTripped, didDoc, clock).Valid);

        var tampered = roundTripped with { SubjectDid = "did:web:attacker.example" };
        Assert.False(VerifiableCredentialService.Verify(tampered, didDoc, clock).Valid);

        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.False(VerifiableCredentialService.Verify(roundTripped, didDoc, clock).Valid);

        var badProofVc = roundTripped with
        {
            Proof = roundTripped.Proof with { Ed25519SignatureBase64 = "not-valid-base64!!!" },
        };
        var badResult = VerifiableCredentialService.Verify(badProofVc, didDoc, clock);
        Assert.False(badResult.Valid);
    }

    [Fact]
    public void HybridPqCrypto_BindsEnvelopeMetadataIntoAadAndRejectsLowOrderX25519Key()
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
            HybridPqCrypto.Decrypt(keyPair, envelope with { EphemeralX25519PublicKey = new byte[32] }, aad));
    }

    [Fact]
    public void OutboundPrivacyGuard_BlocksHomePathsTokensAndFabricTickets()
    {
        var home = new Dsh.Boot.HarnessHome(_root);

        Assert.Throws<InvalidOperationException>(() => OutboundPrivacyGuard.ValidateText($"root={_root}/id", home));
        Assert.Throws<InvalidOperationException>(() => OutboundPrivacyGuard.ValidateText("nsec1qqqqqqqqqqqqqqqqqq", home));
        Assert.Throws<InvalidOperationException>(() => OutboundPrivacyGuard.ValidateText("sk-ant-api03-abcdefghijklmnop1234", home));
        Assert.Throws<InvalidOperationException>(() => OutboundPrivacyGuard.ValidateText("github_pat_1234567890abcdefghij", home));
        Assert.Throws<InvalidOperationException>(() => OutboundPrivacyGuard.ValidateText("""{"path":"C:\\Users\\alice\\secret.txt"}""", home));
        Assert.Throws<InvalidOperationException>(() => OutboundPrivacyGuard.ValidateText("fabric-inv1.secret-ticket", home));

        OutboundPrivacyGuard.ValidateText("fabric-inv1.secret-ticket", home, allowFabricInvite: true);
        OutboundPrivacyGuard.ValidateText("public agent capability summary", home);
    }

    [Fact]
    public void ReplayWindowAndTrustEngine_RejectInvalidTimestampsAndResetOnKeyRotation()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var window = new ReplayProtectionWindow(maxTrackedIds: 100, maxAgeMs: 60_000, maxRequestsPerWindow: 20, rateWindowMs: 60_000, clock: clock);
        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();

        Assert.False(window.TryAccept("peer-1", "zero-ts", 0).Accepted);
        Assert.False(window.TryAccept("peer-1", "neg-ts", -100).Accepted);
        Assert.True(window.TryAccept("did:web:a:b", "c", now).Accepted);
        Assert.True(window.TryAccept("did:web:a", "b:c", now).Accepted);

        var home = new Dsh.Boot.HarnessHome(Path.Combine(_root, "nested-home"));
        var engine = new ProgressiveTrustEngine(new Context(), home, clock);
        var k1 = HybridPqCrypto.GenerateSigningKeyPair();
        var k2 = HybridPqCrypto.GenerateSigningKeyPair();

        engine.RegisterDiscovery("peer-rot", "card-1", "Peer", signingPublicKey: k1.PublicKey);
        engine.RecordProbeResult("peer-rot", success: true, autoPromoteAfterThreshold: true, requiredSuccessfulProbes: 1);
        Assert.Equal(TrustStage.Trusted, engine.GetPeer("peer-rot")?.Stage);

        var rotated = engine.RegisterDiscovery("peer-rot", "card-1", "Peer", signingPublicKey: k2.PublicKey);
        Assert.Equal(TrustStage.Untrusted, rotated.Stage);
        Assert.Equal(0, rotated.ProbeCount);
        Assert.Equal(0, rotated.SuccessfulProbes);
        Assert.False(rotated.Permissions.AllowMessaging);
    }

    [Fact]
    public void HybridCrypto_CrossBackendPrivateKeyImport_Interoperates()
    {
        var plaintext = Encoding.UTF8.GetBytes("cross-backend-private-key-interop");
        var aad = Encoding.UTF8.GetBytes("interop-aad");

        var bcEnc = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: true);
        var nativeEnv = HybridPqCrypto.Encrypt(bcEnc.PublicKey, plaintext, aad, forceBouncyCastleFallback: false);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(bcEnc, nativeEnv, aad, forceBouncyCastleFallback: false));

        var nativeEnc = HybridPqCrypto.GenerateEncryptionKeyPair(forceBouncyCastleFallback: false);
        var bcEnv = HybridPqCrypto.Encrypt(nativeEnc.PublicKey, plaintext, aad, forceBouncyCastleFallback: true);
        Assert.Equal(plaintext, HybridPqCrypto.Decrypt(nativeEnc, bcEnv, aad, forceBouncyCastleFallback: true));

        var bcSign = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: true);
        var sigFromNative = HybridPqCrypto.Sign(bcSign, plaintext, forceBouncyCastleFallback: false);
        Assert.Equal(HybridPqCrypto.MlDsa65SignatureBytes, sigFromNative.MlDsaSignature.Length);
        Assert.True(HybridPqCrypto.Verify(bcSign.PublicKey, plaintext, sigFromNative, forceBouncyCastleFallback: true));
        Assert.True(HybridPqCrypto.Verify(bcSign.PublicKey, plaintext, sigFromNative, forceBouncyCastleFallback: false));

        var nativeSign = HybridPqCrypto.GenerateSigningKeyPair(forceBouncyCastleFallback: false);
        var sigFromBc = HybridPqCrypto.Sign(nativeSign, plaintext, forceBouncyCastleFallback: true);
        Assert.Equal(HybridPqCrypto.MlDsa65SignatureBytes, sigFromBc.MlDsaSignature.Length);
        Assert.True(HybridPqCrypto.Verify(nativeSign.PublicKey, plaintext, sigFromBc, forceBouncyCastleFallback: false));
        Assert.True(HybridPqCrypto.Verify(nativeSign.PublicKey, plaintext, sigFromBc, forceBouncyCastleFallback: true));
    }
}
