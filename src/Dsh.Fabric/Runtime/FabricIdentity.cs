using System.Security.Cryptography;
using Dsh.Transport;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Dsh.Fabric.Runtime;

/** Persistent Ed25519 node identity matching Iroh's 32-byte public key / EndpointId. */
internal sealed class FabricIdentity
{
    private const int SeedBytes = 32;
    private readonly byte[] _seed;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly Ed25519PublicKeyParameters _publicKey;

    private FabricIdentity(byte[] seed)
    {
        _seed = seed;
        _privateKey = new Ed25519PrivateKeyParameters(seed);
        _publicKey = _privateKey.GeneratePublicKey();
        PublicKeyBytes = _publicKey.GetEncoded();
        EndpointId = Convert.ToHexStringLower(PublicKeyBytes);
    }

    public ReadOnlyMemory<byte> Seed => _seed;
    public byte[] PublicKeyBytes { get; }
    public string EndpointId { get; }

    public byte[] Sign(ReadOnlySpan<byte> message)
    {
        var signer = new Ed25519Signer();
        signer.Init(forSigning: true, _privateKey);
        var payload = message.ToArray();
        signer.BlockUpdate(payload, 0, payload.Length);
        return signer.GenerateSignature();
    }

    public static bool Verify(string endpointId, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (!FabricJson.IsHex(endpointId, SeedBytes) || signature.Length != 64)
            return false;
        return Verify(Convert.FromHexString(endpointId), message, signature);
    }

    public static bool Verify(ReadOnlySpan<byte> publicKeyBytes, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKeyBytes.Length != SeedBytes || signature.Length != 64)
            return false;
        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(forSigning: false, new Ed25519PublicKeyParameters(publicKeyBytes.ToArray()));
            var payload = message.ToArray();
            verifier.BlockUpdate(payload, 0, payload.Length);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static FabricIdentity LoadOrCreate(string stateDirectory)
    {
        Directory.CreateDirectory(stateDirectory);
        var keyPath = Path.Combine(stateDirectory, "identity.key");
        if (File.Exists(keyPath))
        {
            var existing = Convert.FromHexString(File.ReadAllText(keyPath).Trim());
            if (existing.Length != SeedBytes)
                throw new InvalidDataException($"Invalid Fabric identity key length in '{keyPath}'.");
            return new FabricIdentity(existing);
        }
        var generated = RandomNumberGenerator.GetBytes(SeedBytes);
        OwnerOnlyFiles.Write(keyPath, Convert.ToHexStringLower(generated));
        return new FabricIdentity(generated);
    }

    public static FabricIdentity FromSeed(byte[] seed)
        => seed.Length == SeedBytes
            ? new FabricIdentity([.. seed])
            : throw new ArgumentException("Ed25519 seed must be 32 bytes.", nameof(seed));
}
