using System.Security.Cryptography;
using Dsh.Transport;

namespace Dsh.Fabric.Runtime;

/** Persistent 32-byte Ed25519 node identity and EndpointId. */
internal sealed class FabricIdentity
{
    private const int SeedBytes = Ed25519.SeedSize;
    private readonly byte[] _seed;

    private FabricIdentity(byte[] seed)
    {
        _seed = seed;
        PublicKeyBytes = Ed25519.GetPublicKey(seed);
        EndpointId = Convert.ToHexStringLower(PublicKeyBytes);
    }

    public ReadOnlyMemory<byte> Seed => _seed;
    public byte[] PublicKeyBytes { get; }
    public string EndpointId { get; }

    public byte[] Sign(ReadOnlySpan<byte> message)
        => Ed25519.Sign(_seed, message, PublicKeyBytes);

    public static bool Verify(string endpointId, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (!FabricJson.IsHex(endpointId, SeedBytes) || signature.Length != Ed25519.SignatureSize)
            return false;
        return Verify(Convert.FromHexString(endpointId), message, signature);
    }

    public static bool Verify(ReadOnlySpan<byte> publicKeyBytes, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        => Ed25519.Verify(publicKeyBytes, message, signature);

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
