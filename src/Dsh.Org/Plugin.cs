using System.Collections.Concurrent;
using Dsh.Agent;
using Dsh.Federation.Core;
using Dsh.Org.Mesh;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-org")]

namespace Dsh.Org;

public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [ToolRuntime.ServiceName];

    public Type ConfigType => typeof(OrgOptions);

    public IDisposable Apply(Context ctx, object? config)
    {
        var options = config as OrgOptions ?? new OrgOptions();
        var home = FederationHome.Resolve(ctx);
        var orgsDir = Path.IsPathFullyQualified(options.OrgsDirectory)
            ? options.OrgsDirectory
            : Path.Combine(home.Root, options.OrgsDirectory);
        var leasePath = Path.Combine(orgsDir, "leases.json");

        var leases = new ClaimLeaseStore(persistencePath: leasePath);
        var squadRouter = new SquadRouter(ctx);
        var workflowEngine = new StageWorkflowEngine(options);
        var verificationMesh = new VerificationMeshService();
        var contractNet = new ContractNetService(leases, verificationMesh, options);
        var (signingKey, encryptionKey) = LoadOrCreateIdentity(orgsDir);
        var crossBoardBridge = new CrossBoardBridgeService(ctx, encryptionKey);
        var loadedOrgs = new ConcurrentDictionary<string, OrgPack>(StringComparer.Ordinal);

        ctx.Provide("orgLeases", leases);
        ctx.Provide("squadRouter", squadRouter);
        ctx.Provide("stageWorkflowEngine", workflowEngine);
        ctx.Provide("verificationMesh", verificationMesh);
        ctx.Provide("contractNet", contractNet);
        ctx.Provide("crossBoardBridge", crossBoardBridge);

        return OrgTools.Register(ctx, loadedOrgs, squadRouter, workflowEngine, contractNet, verificationMesh, signingKey);
    }

    private static (HybridSigningKeyPair Signing, HybridEncryptionKeyPair Encryption) LoadOrCreateIdentity(string orgsDir)
    {
        var path = Path.Combine(orgsDir, "identity.json");
        using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
        if (File.Exists(path))
        {
            var existing = OwnerOnlyAtomicFile.ReadJson(path, OrgJsonContext.Default.OrgIdentityDocument);
            if (existing is not null)
            {
                var signing = new HybridSigningKeyPair(
                    Convert.FromBase64String(existing.HybridSigningEd25519PrivateBase64),
                    Convert.FromBase64String(existing.HybridSigningEd25519PublicBase64),
                    Convert.FromBase64String(existing.HybridSigningMlDsaPrivateBase64),
                    Convert.FromBase64String(existing.HybridSigningMlDsaPublicBase64));
                var encryption = new HybridEncryptionKeyPair(
                    Convert.FromBase64String(existing.HybridEncryptionX25519PrivateBase64),
                    Convert.FromBase64String(existing.HybridEncryptionX25519PublicBase64),
                    Convert.FromBase64String(existing.HybridEncryptionMlKemPrivateBase64),
                    Convert.FromBase64String(existing.HybridEncryptionMlKemPublicBase64));
                return (signing, encryption);
            }
        }

        var generatedSigning = HybridPqCrypto.GenerateSigningKeyPair();
        var generatedEncryption = HybridPqCrypto.GenerateEncryptionKeyPair();
        var doc = new OrgIdentityDocument(
            Convert.ToBase64String(generatedSigning.Ed25519PrivateKey),
            Convert.ToBase64String(generatedSigning.Ed25519PublicKey),
            Convert.ToBase64String(generatedSigning.MlDsaPrivateKey),
            Convert.ToBase64String(generatedSigning.MlDsaPublicKey),
            Convert.ToBase64String(generatedEncryption.X25519PrivateKey),
            Convert.ToBase64String(generatedEncryption.X25519PublicKey),
            Convert.ToBase64String(generatedEncryption.MlKemPrivateKey),
            Convert.ToBase64String(generatedEncryption.MlKemPublicKey));
        OwnerOnlyAtomicFile.WriteJson(path, doc, OrgJsonContext.Default.OrgIdentityDocument);
        return (generatedSigning, generatedEncryption);
    }
}
