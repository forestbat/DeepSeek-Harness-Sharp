using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Runtime.Events;

[assembly: DshPlugin("@deepseek-ai/dsh-decentralized")]

namespace Dsh.Decentralized;

public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [ToolRuntime.ServiceName];

    public Type ConfigType => typeof(DecentralizedOptions);

    public IDisposable Apply(Context ctx, object? config)
    {
        var options = config as DecentralizedOptions ?? new DecentralizedOptions();
        var home = FederationHome.Resolve(ctx);
        var (nostrKeys, signingKeys, encryptionKeys) = LoadOrCreateIdentity(home, options);

        var trustEngine = ctx.Get<ProgressiveTrustEngine>(ProgressiveTrustEngine.ServiceName, true)
            ?? new ProgressiveTrustEngine(
                ctx,
                home,
                maxAgeMs: Math.Max(1, options.ReplayWindowSeconds) * 1000L,
                maxRequestsPerWindow: Math.Max(1, options.RateLimitPerMinute));

        var relayClient = new NostrRelayClient(options, home);
        var discovery = new NostrDiscoveryProvider(nostrKeys, signingKeys, encryptionKeys, relayClient, trustEngine);
        var channel = new NostrChannelAdapter(ctx, nostrKeys, encryptionKeys, relayClient, trustEngine, options);

        var disposables = new List<IDisposable>();
        IDisposable? discoveryRegistration = null;
        IDisposable? channelRegistration = null;

        void TryRegisterLateContracts()
        {
            if (discoveryRegistration is null
                && ctx.Get<IAgentDiscoveryService>(IAgentDiscoveryService.ServiceName, false) is { } discoveryService)
            {
                discoveryRegistration = discoveryService.RegisterProvider(discovery);
                disposables.Add(discoveryRegistration);
            }
            if (channelRegistration is null
                && ctx.Get<IExternalChannelRouter>(IExternalChannelRouter.ServiceName, false) is { } channelRouter)
            {
                channelRegistration = channelRouter.RegisterAdapter(channel);
                disposables.Add(channelRegistration);
            }
        }

        TryRegisterLateContracts();
        var unsubscribeReady = ctx.On<CompositionReadyNotification>(_ => TryRegisterLateContracts(), new EventOptions { Global = true });
        disposables.Add(DecentralizedTools.Register(ctx, nostrKeys, relayClient, discovery, channel, trustEngine));

        ctx.Provide("decentralizedDiscovery", discovery);
        ctx.Provide("decentralizedChannel", channel);

        return new CallbackDisposable(() =>
        {
            unsubscribeReady();
            foreach (var item in disposables)
                item.Dispose();
        });
    }

    private static (NostrKeyPair Nostr, HybridSigningKeyPair Signing, HybridEncryptionKeyPair Encryption) LoadOrCreateIdentity(
        HarnessHome home,
        DecentralizedOptions options)
    {
        var path = Path.IsPathFullyQualified(options.KeypairFile)
            ? options.KeypairFile
            : Path.Combine(home.Root, options.KeypairFile);
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
        if (File.Exists(path))
        {
            var doc = OwnerOnlyAtomicFile.ReadJson(path, DecentralizedJsonContext.Default.DecentralizedIdentityDocument);
            if (doc is not null)
            {
                var nostr = NostrCrypto.FromPrivateKey(Convert.FromHexString(doc.NostrPrivateKeyHex));
                var signing = new HybridSigningKeyPair(
                    Convert.FromBase64String(doc.HybridSigningEd25519PrivateBase64),
                    Convert.FromBase64String(doc.HybridSigningEd25519PublicBase64),
                    Convert.FromBase64String(doc.HybridSigningMlDsaPrivateBase64),
                    Convert.FromBase64String(doc.HybridSigningMlDsaPublicBase64));
                var encryption = new HybridEncryptionKeyPair(
                    Convert.FromBase64String(doc.HybridEncryptionX25519PrivateBase64),
                    Convert.FromBase64String(doc.HybridEncryptionX25519PublicBase64),
                    Convert.FromBase64String(doc.HybridEncryptionMlKemPrivateBase64),
                    Convert.FromBase64String(doc.HybridEncryptionMlKemPublicBase64));
                return (nostr, signing, encryption);
            }
        }

        var generatedNostr = NostrCrypto.GenerateKeyPair();
        var generatedSigning = HybridPqCrypto.GenerateSigningKeyPair();
        var generatedEncryption = HybridPqCrypto.GenerateEncryptionKeyPair();
        var newDoc = new DecentralizedIdentityDocument(
            Convert.ToHexStringLower(generatedNostr.PrivateKey),
            generatedNostr.PublicKeyHex,
            Convert.ToBase64String(generatedSigning.Ed25519PrivateKey),
            Convert.ToBase64String(generatedSigning.Ed25519PublicKey),
            Convert.ToBase64String(generatedSigning.MlDsaPrivateKey),
            Convert.ToBase64String(generatedSigning.MlDsaPublicKey),
            Convert.ToBase64String(generatedEncryption.X25519PrivateKey),
            Convert.ToBase64String(generatedEncryption.X25519PublicKey),
            Convert.ToBase64String(generatedEncryption.MlKemPrivateKey),
            Convert.ToBase64String(generatedEncryption.MlKemPublicKey));
        OwnerOnlyAtomicFile.WriteJson(path, newDoc, DecentralizedJsonContext.Default.DecentralizedIdentityDocument);
        return (generatedNostr, generatedSigning, generatedEncryption);
    }

    private sealed class CallbackDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
