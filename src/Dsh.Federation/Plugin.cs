using System.Security.Cryptography;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Runtime.Events;

[assembly: DshPlugin("@deepseek-ai/dsh-federation")]

namespace Dsh.Federation;

public sealed class Plugin : IDshPlugin
{
    private const string IdentityFileName = "identity.json";

    public string[] Inject => [ToolRuntime.ServiceName];

    public Type ConfigType => typeof(FederationOptions);

    public IDisposable Apply(Context ctx, object? config)
    {
        var options = config as FederationOptions ?? new FederationOptions();
        var home = FederationHome.Resolve(ctx);
        var trustEngine = ctx.Get<ProgressiveTrustEngine>(ProgressiveTrustEngine.ServiceName, true)
            ?? new ProgressiveTrustEngine(ctx, home);

        var handler = OutboundProxy.FromContext(ctx).CreateHandler();
        var httpClient = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = TimeSpan.FromMilliseconds(Math.Max(500, options.RequestTimeoutMs)),
        };

        var (signingKey, apPrivateKey) = LoadOrCreateIdentity(home);
        var didResolver = new DidWebResolver(options, httpClient, trustEngine);
        var directory = new AtProtoDirectoryClient(options, httpClient, didResolver, trustEngine, signingKey, home);
        var discovery = new AtProtoDiscoveryProvider(directory);
        var channel = new AtProtoChannelAdapter(ctx, options, directory, trustEngine);
        var activityPub = new ActivityPubS2sAdapter(ctx, options, httpClient, trustEngine, ed25519PrivateKey: apPrivateKey, home: home);

        var disposables = new List<IDisposable> { httpClient, handler };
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
        disposables.Add(FederationTools.Register(ctx, didResolver, directory, activityPub));

        ctx.Provide("federationDidResolver", didResolver);
        ctx.Provide("federationDirectory", directory);
        ctx.Provide("federationActivityPub", activityPub);

        return new CallbackDisposable(() =>
        {
            unsubscribeReady();
            foreach (var item in disposables)
                item.Dispose();
        });
    }

    private static (HybridSigningKeyPair Signing, byte[] ActivityPubEd25519Private) LoadOrCreateIdentity(HarnessHome home)
    {
        var path = Path.Combine(home.SubPath("federation"), IdentityFileName);
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
        if (File.Exists(path))
        {
            var existing = OwnerOnlyAtomicFile.ReadJson(path, FederationPluginJsonContext.Default.FederationIdentityDocument);
            if (existing is not null)
            {
                var signing = new HybridSigningKeyPair(
                    Convert.FromBase64String(existing.HybridSigningEd25519PrivateBase64),
                    Convert.FromBase64String(existing.HybridSigningEd25519PublicBase64),
                    Convert.FromBase64String(existing.HybridSigningMlDsaPrivateBase64),
                    Convert.FromBase64String(existing.HybridSigningMlDsaPublicBase64));
                var apPriv = Convert.FromBase64String(existing.ActivityPubEd25519PrivateBase64);
                return (signing, apPriv);
            }
        }

        var generatedSigning = HybridPqCrypto.GenerateSigningKeyPair();
        var generatedApPriv = RandomNumberGenerator.GetBytes(32);
        var doc = new FederationIdentityDocument(
            Convert.ToBase64String(generatedSigning.Ed25519PrivateKey),
            Convert.ToBase64String(generatedSigning.Ed25519PublicKey),
            Convert.ToBase64String(generatedSigning.MlDsaPrivateKey),
            Convert.ToBase64String(generatedSigning.MlDsaPublicKey),
            Convert.ToBase64String(generatedApPriv));
        OwnerOnlyAtomicFile.WriteJson(path, doc, FederationPluginJsonContext.Default.FederationIdentityDocument);
        return (generatedSigning, generatedApPriv);
    }

    private sealed class CallbackDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
