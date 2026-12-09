using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Dsh.Transport;

namespace Dsh.RemoteHost.Share;

/** Pure-managed RFC 8032 Ed25519 signing and verification. */
public static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
    private static readonly BigInteger D = ModP(-121665 * ModInv(121666));
    private static readonly BigInteger TwoD = ModP(2 * D);
    private static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) >> 2, P);
    private static readonly Point Identity = new(0, 1, 1, 0);
    private static readonly Point BasePoint = CreateBasePoint();
    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    public static (byte[] PublicKey, byte[] PrivateKey) KeyPairFromSeed(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize) throw new ArgumentException($"Ed25519 seed must be {SeedSize} bytes.", nameof(seed));
        var digest = SHA512.HashData(seed);
        try
        {
            var publicKey = EncodePoint(ScalarMult(ClampToScalar(digest.AsSpan(0, 32)), BasePoint));
            var privateKey = new byte[SeedSize + PublicKeySize];
            seed.CopyTo(privateKey);
            publicKey.CopyTo(privateKey.AsSpan(SeedSize));
            return (publicKey, privateKey);
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    public static byte[] Sign(ReadOnlySpan<byte> privateKeyOrSeed, ReadOnlySpan<byte> message)
    {
        if (privateKeyOrSeed.Length is not (SeedSize or SeedSize + PublicKeySize))
            throw new ArgumentException($"Ed25519 key must be {SeedSize} or {SeedSize + PublicKeySize} bytes.", nameof(privateKeyOrSeed));
        var digest = SHA512.HashData(privateKeyOrSeed[..SeedSize]);
        try
        {
            var a = ClampToScalar(digest.AsSpan(0, 32));
            var pub = privateKeyOrSeed.Length == SeedSize + PublicKeySize ? privateKeyOrSeed[SeedSize..].ToArray() : EncodePoint(ScalarMult(a, BasePoint));
            var r = ModL(FromLittleEndian(HashParts(digest.AsSpan(32, 32), message)));
            var rBytes = EncodePoint(ScalarMult(r, BasePoint));
            var k = ModL(FromLittleEndian(HashParts(rBytes, pub, message)));
            var sig = new byte[SignatureSize];
            rBytes.CopyTo(sig, 0);
            WriteLittleEndian32(ModL(r + k * a), sig.AsSpan(32, 32));
            return sig;
        }
        finally { CryptographicOperations.ZeroMemory(digest); }
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize) return false;
        if (DecodePoint(publicKey) is not { } aPoint || DecodePoint(signature[..32]) is not { } rPoint) return false;
        var s = FromLittleEndian(signature[32..]);
        if (s >= L || ScalarMult(8, aPoint).X.IsZero) return false;
        var k = ModL(FromLittleEndian(HashParts(signature[..32], publicKey, message)));
        var lhs = ScalarMult(s, BasePoint);
        var rhs = Add(rPoint, ScalarMult(k, aPoint));
        return ModP(lhs.X * rhs.Z - rhs.X * lhs.Z).IsZero && ModP(lhs.Y * rhs.Z - rhs.Y * lhs.Z).IsZero;
    }

    private static Point CreateBasePoint() { var y = ModP(4 * ModInv(5)); var x = RecoverX(y, 0) ?? throw new InvalidOperationException("Failed to initialize Ed25519 base point."); return new(x, y, 1, ModP(x * y)); }
    private static BigInteger? RecoverX(BigInteger y, int sign)
    {
        var y2 = ModP(y * y); var u = ModP(y2 - 1); var v = ModP(D * y2 + 1); var v3 = ModP(v * v * v);
        var x = ModP(u * v3 * BigInteger.ModPow(ModP(u * ModP(v3 * v3 * v)), (P - 5) >> 3, P));
        var check = ModP(v * x * x);
        if (check != u) { if (check != ModP(-u)) return null; x = ModP(x * SqrtM1); }
        return x.IsZero && sign == 1 ? null : (x.IsEven ? 0 : 1) == sign ? x : P - x;
    }
    private static Point Add(Point p1, Point p2)
    {
        var (a, b, c, d) = (ModP((p1.Y - p1.X) * (p2.Y - p2.X)), ModP((p1.Y + p1.X) * (p2.Y + p2.X)), ModP(p1.T * TwoD * p2.T), ModP(p1.Z * 2 * p2.Z));
        var (e, f, g, h) = (ModP(b - a), ModP(d - c), ModP(d + c), ModP(b + a));
        return new(ModP(e * f), ModP(g * h), ModP(f * g), ModP(e * h));
    }
    private static Point ScalarMult(BigInteger scalar, Point point)
    {
        var (acc, addend) = (Identity, point);
        for (var s = scalar; s > 0; s >>= 1) { if (!s.IsEven) acc = Add(acc, addend); addend = Add(addend, addend); }
        return acc;
    }
    private static byte[] EncodePoint(Point point)
    {
        var zInv = ModInv(point.Z); var bytes = new byte[PublicKeySize]; WriteLittleEndian32(ModP(point.Y * zInv), bytes);
        if (!ModP(point.X * zInv).IsEven) bytes[31] |= 0x80; return bytes;
    }
    private static Point? DecodePoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != PublicKeySize) return null;
        Span<byte> copy = stackalloc byte[PublicKeySize]; bytes.CopyTo(copy);
        var sign = (copy[31] >> 7) & 1; copy[31] &= 0x7F;
        return FromLittleEndian(copy) is var y && y < P && RecoverX(y, sign) is { } x ? new(x, y, 1, ModP(x * y)) : null;
    }
    private static BigInteger ClampToScalar(Span<byte> s) { s[0] &= 248; s[31] &= 127; s[31] |= 64; return FromLittleEndian(s); }
    private static byte[] HashParts(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c = default) { using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA512); h.AppendData(a); h.AppendData(b); if (!c.IsEmpty) h.AppendData(c); return h.GetHashAndReset(); }
    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: false);
    private static void WriteLittleEndian32(BigInteger value, Span<byte> target) { target.Clear(); value.TryWriteBytes(target, out _, isUnsigned: true, isBigEndian: false); }
    private static BigInteger ModInv(BigInteger value) => BigInteger.ModPow(ModP(value), P - 2, P);
    private static BigInteger ModP(BigInteger value) { var r = value % P; return r.Sign < 0 ? r + P : r; }
    private static BigInteger ModL(BigInteger value) { var r = value % L; return r.Sign < 0 ? r + L : r; }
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
