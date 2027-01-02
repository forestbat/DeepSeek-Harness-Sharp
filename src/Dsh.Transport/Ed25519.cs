using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace Dsh.Transport;

/** Pure-managed RFC 8032 Ed25519 signing and verification. */
public static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    private const int Cofactor = 8;
    private const byte ClampLowMask = 248;
    private const byte ClampHighMask = 127;
    private const byte ClampHighBit = 64;
    private const byte SignBitMask = 0x80;
    private const byte UnsignedByteMask = 0x7F;
    private const int SignBitShift = 7;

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
        if (seed.Length != SeedSize)
            throw new ArgumentException($"Ed25519 seed must be {SeedSize} bytes.", nameof(seed));
        var digest = SHA512.HashData(seed);
        try
        {
            var publicKey = EncodePoint(ScalarMult(ClampToScalar(digest.AsSpan(0, SeedSize)), BasePoint));
            var privateKey = new byte[SeedSize + PublicKeySize];
            seed.CopyTo(privateKey);
            publicKey.CopyTo(privateKey.AsSpan(SeedSize));
            return (publicKey, privateKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public static byte[] Sign(ReadOnlySpan<byte> privateKeyOrSeed, ReadOnlySpan<byte> message)
    {
        if (privateKeyOrSeed.Length is not (SeedSize or SeedSize + PublicKeySize))
            throw new ArgumentException($"Ed25519 key must be {SeedSize} or {SeedSize + PublicKeySize} bytes.", nameof(privateKeyOrSeed));
        var digest = SHA512.HashData(privateKeyOrSeed[..SeedSize]);
        try
        {
            var a = ClampToScalar(digest.AsSpan(0, SeedSize));
            var pub = privateKeyOrSeed.Length == SeedSize + PublicKeySize
                ? privateKeyOrSeed[SeedSize..].ToArray()
                : EncodePoint(ScalarMult(a, BasePoint));
            var r = ModL(FromLittleEndian(HashParts(digest.AsSpan(SeedSize, SeedSize), message)));
            var rBytes = EncodePoint(ScalarMult(r, BasePoint));
            var k = ModL(FromLittleEndian(HashParts(rBytes, pub, message)));
            var sig = new byte[SignatureSize];
            rBytes.CopyTo(sig, 0);
            WriteLittleEndian32(ModL(r + k * a), sig.AsSpan(SeedSize, SeedSize));
            return sig;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize)
            return false;
        if (DecodePoint(publicKey) is not { } aPoint || DecodePoint(signature[..SeedSize]) is not { } rPoint)
            return false;
        var s = FromLittleEndian(signature[SeedSize..]);
        if (s >= L || ScalarMult(Cofactor, aPoint).X.IsZero)
            return false;
        var k = ModL(FromLittleEndian(HashParts(signature[..SeedSize], publicKey, message)));
        var lhs = ScalarMult(s, BasePoint);
        var rhs = Add(rPoint, ScalarMult(k, aPoint));
        return ModP(lhs.X * rhs.Z - rhs.X * lhs.Z).IsZero && ModP(lhs.Y * rhs.Z - rhs.Y * lhs.Z).IsZero;
    }

    private static Point CreateBasePoint()
    {
        var y = ModP(4 * ModInv(5));
        var x = RecoverX(y, 0) ?? throw new InvalidOperationException("Failed to initialize Ed25519 base point.");
        return new(x, y, 1, ModP(x * y));
    }

    private static BigInteger? RecoverX(BigInteger y, int sign)
    {
        var y2 = ModP(y * y);
        var u = ModP(y2 - 1);
        var v = ModP(D * y2 + 1);
        var v3 = ModP(v * v * v);
        var x = ModP(u * v3 * BigInteger.ModPow(ModP(u * ModP(v3 * v3 * v)), (P - 5) >> 3, P));
        var check = ModP(v * x * x);
        if (check != u)
        {
            if (check != ModP(-u))
                return null;
            x = ModP(x * SqrtM1);
        }
        return x.IsZero && sign == 1 ? null : (x.IsEven ? 0 : 1) == sign ? x : P - x;
    }

    private static Point Add(Point p1, Point p2)
    {
        var (a, b, c, d) = (
            ModP((p1.Y - p1.X) * (p2.Y - p2.X)),
            ModP((p1.Y + p1.X) * (p2.Y + p2.X)),
            ModP(p1.T * TwoD * p2.T),
            ModP(p1.Z * 2 * p2.Z));
        var (e, f, g, h) = (ModP(b - a), ModP(d - c), ModP(d + c), ModP(b + a));
        return new(ModP(e * f), ModP(g * h), ModP(f * g), ModP(e * h));
    }

    private static Point ScalarMult(BigInteger scalar, Point point)
    {
        var (acc, addend) = (Identity, point);
        for (var s = scalar; s > 0; s >>= 1)
        {
            if (!s.IsEven)
                acc = Add(acc, addend);
            addend = Add(addend, addend);
        }
        return acc;
    }

    private static byte[] EncodePoint(Point point)
    {
        var zInv = ModInv(point.Z);
        var bytes = new byte[PublicKeySize];
        WriteLittleEndian32(ModP(point.Y * zInv), bytes);
        if (!ModP(point.X * zInv).IsEven)
            bytes[PublicKeySize - 1] |= SignBitMask;
        return bytes;
    }

    private static Point? DecodePoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != PublicKeySize)
            return null;
        Span<byte> copy = stackalloc byte[PublicKeySize];
        bytes.CopyTo(copy);
        var sign = (copy[PublicKeySize - 1] >> SignBitShift) & 1;
        copy[PublicKeySize - 1] &= UnsignedByteMask;
        return FromLittleEndian(copy) is var y && y < P && RecoverX(y, sign) is { } x
            ? new(x, y, 1, ModP(x * y))
            : null;
    }

    private static BigInteger ClampToScalar(Span<byte> s)
    {
        s[0] &= ClampLowMask;
        s[SeedSize - 1] &= ClampHighMask;
        s[SeedSize - 1] |= ClampHighBit;
        return FromLittleEndian(s);
    }

    private static byte[] HashParts(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c = default)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        h.AppendData(a);
        h.AppendData(b);
        if (!c.IsEmpty)
            h.AppendData(c);
        return h.GetHashAndReset();
    }

    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: false);

    private static void WriteLittleEndian32(BigInteger value, Span<byte> target)
    {
        target.Clear();
        value.TryWriteBytes(target, out _, isUnsigned: true, isBigEndian: false);
    }

    private static BigInteger ModInv(BigInteger value) => BigInteger.ModPow(ModP(value), P - 2, P);

    private static BigInteger ModP(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    private static BigInteger ModL(BigInteger value)
    {
        var r = value % L;
        return r.Sign < 0 ? r + L : r;
    }
}
