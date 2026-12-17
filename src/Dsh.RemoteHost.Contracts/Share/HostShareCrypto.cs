using System.Security.Cryptography;
using System.Text;
using Dsh.Transport;

namespace Dsh.RemoteHost.Share;

/** Pure-managed RFC 8032 Ed25519 signing and verification delegated to Dsh.Core.Ed25519. */
public static class Ed25519
{
    public const int SeedSize = Dsh.Core.Ed25519.SeedSize;
    public const int PublicKeySize = Dsh.Core.Ed25519.PublicKeySize;
    public const int SignatureSize = Dsh.Core.Ed25519.SignatureSize;

    public static (byte[] PublicKey, byte[] PrivateKey) KeyPairFromSeed(ReadOnlySpan<byte> seed)
        => Dsh.Core.Ed25519.KeyPairFromSeed(seed);

    public static byte[] Sign(ReadOnlySpan<byte> privateKeyOrSeed, ReadOnlySpan<byte> message)
        => Dsh.Core.Ed25519.Sign(privateKeyOrSeed, message);

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
        => Dsh.Core.Ed25519.Verify(publicKey, message, signature);
}

/** Node identity backed by a 32-byte Ed25519 seed persisted owner-only in identity.key, plus RPC hello proof signing. */
public sealed class HostShareIdentity : IDisposable
{
    public const string KeyFileName = "identity.key";
    private readonly byte[] _publicKey;
    private readonly byte[] _privateKey;
    private HostShareIdentity(byte[] publicKey, byte[] privateKey) { _publicKey = publicKey; _privateKey = privateKey; NodeId = Convert.ToHexStringLower(publicKey); }
    public string NodeId { get; }
    public ReadOnlySpan<byte> PublicKey => _publicKey;
    public static HostShareIdentity LoadOrCreate(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        RejectSymlink(stateDirectory); OwnerOnlyFiles.EnsureDirectory(stateDirectory);
        var keyPath = Path.Combine(stateDirectory, KeyFileName); RejectSymlink(keyPath);
        var seed = File.Exists(keyPath) ? ReadExistingSeed(keyPath) : CreateSeedFile(keyPath);
        try { var (pub, priv) = Ed25519.KeyPairFromSeed(seed); return new(pub, priv); } finally { CryptographicOperations.ZeroMemory(seed); }
    }
    public static string? TryReadNodeId(string stateDirectory)
    {
        var keyPath = Path.Combine(stateDirectory, KeyFileName); if (!File.Exists(keyPath)) return null;
        var seed = File.ReadAllBytes(keyPath);
        try { if (seed.Length != Ed25519.SeedSize) return null; var (pub, priv) = Ed25519.KeyPairFromSeed(seed); CryptographicOperations.ZeroMemory(priv); return Convert.ToHexStringLower(pub); }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }
    public static byte[]? TryDecodeNodeId(string? nodeId)
    {
        if (nodeId is not { Length: Ed25519.PublicKeySize * 2 }) return null;
        try { return Convert.FromHexString(nodeId); } catch (FormatException) { return null; }
    }
    public byte[] Sign(ReadOnlySpan<byte> message) => Ed25519.Sign(_privateKey, message);
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) => Ed25519.Verify(publicKey, message, signature);
    public void Dispose() => CryptographicOperations.ZeroMemory(_privateKey);
    public static HostShareHelloAuth SignHelloAuth(HostShareIdentity identity, string spaceId, string? inviteToken = null, string? nonce = null, DateTimeOffset? nowUtc = null)
    {
        var ts = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        var actualNonce = string.IsNullOrWhiteSpace(nonce) ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) : nonce.Trim();
        return new(identity.NodeId, spaceId, ts, actualNonce, Convert.ToHexStringLower(identity.Sign(CanonicalHelloAuthBytes(identity.NodeId, spaceId, ts, actualNonce, inviteToken))), inviteToken);
    }
    public static byte[]? VerifyHelloAuth(HostShareHelloAuth auth)
    {
        if (TryDecodeNodeId(auth.PeerNodeId) is not { } pub || string.IsNullOrWhiteSpace(auth.SpaceId) || string.IsNullOrWhiteSpace(auth.Nonce) || auth.SignatureHex.Length != Ed25519.SignatureSize * 2) return null;
        try { return Verify(pub, CanonicalHelloAuthBytes(auth.PeerNodeId, auth.SpaceId, auth.TimestampUnixMs, auth.Nonce, auth.InviteToken), Convert.FromHexString(auth.SignatureHex)) ? pub : null; }
        catch (FormatException) { return null; }
    }
    private static byte[] CanonicalHelloAuthBytes(string peerNodeId, string spaceId, long ts, string nonce, string? inviteToken)
        => Encoding.UTF8.GetBytes($"dsh-host-hello-v1:{peerNodeId}:{spaceId}:{ts}:{nonce}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(inviteToken ?? "")))}");
    private static byte[] ReadExistingSeed(string keyPath)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var seed = File.ReadAllBytes(keyPath);
        if (seed.Length != Ed25519.SeedSize) throw new InvalidDataException($"Corrupt identity seed in {keyPath}; expected {Ed25519.SeedSize} bytes.");
        return seed;
    }
    private static byte[] CreateSeedFile(string keyPath)
    {
        var seed = RandomNumberGenerator.GetBytes(Ed25519.SeedSize); var tempPath = $"{keyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = OwnerOnlyFiles.Create(tempPath)) stream.Write(seed);
            try { File.Move(tempPath, keyPath, overwrite: false); return seed; }
            catch (IOException) when (File.Exists(keyPath)) { CryptographicOperations.ZeroMemory(seed); return ReadExistingSeed(keyPath); }
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
    }
    private static void RejectSymlink(string path) { if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null) throw new IOException($"Host share state path must not be a symbolic link: {path}"); }
}
