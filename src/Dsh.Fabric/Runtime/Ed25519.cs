using System.Numerics;
using System.Security.Cryptography;

namespace Dsh.Fabric.Runtime;

/** Pure-managed RFC 8032 Ed25519 signature primitives backed by BigInteger and SHA-512. */
internal static class Ed25519
{
    public const int SeedSize = 32;
    public const int PublicKeySize = 32;
    public const int SignatureSize = 64;

    private static readonly BigInteger FieldPrime = (BigInteger.One << 255) - 19;
    private static readonly BigInteger Order = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger CurveD = Mod(-121665 * ModInverse(121666));
    private static readonly BigInteger DoubleCurveD = Mod(2 * CurveD);
    private static readonly BigInteger SqrtMinusOne = BigInteger.ModPow(2, (FieldPrime - 1) >> 2, FieldPrime);
    private static readonly BigInteger BaseX = BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202");
    private static readonly BigInteger BaseY = Mod(4 * ModInverse(5));
    private static readonly ExtendedPoint IdentityPoint = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
    private static readonly ExtendedPoint BasePoint = new(BaseX, BaseY, BigInteger.One, Mod(BaseX * BaseY));

    private readonly record struct ExtendedPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);

    public static byte[] GetPublicKey(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != SeedSize)
            throw new ArgumentException($"Ed25519 seed must be {SeedSize} bytes.", nameof(seed));
        var (scalar, _) = ExpandSeed(seed);
        return EncodePoint(ScalarMultiply(BasePoint, scalar));
    }

    public static byte[] Sign(ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, ReadOnlySpan<byte> publicKey = default)
    {
        if (seed.Length != SeedSize)
            throw new ArgumentException($"Ed25519 seed must be {SeedSize} bytes.", nameof(seed));
        var (scalar, prefix) = ExpandSeed(seed);
        var resolvedPublicKey = publicKey.Length == PublicKeySize
            ? publicKey.ToArray()
            : EncodePoint(ScalarMultiply(BasePoint, scalar));

        var r = ModOrder(DecodeLittleEndian(HashParts(prefix, message)));
        var encodedR = EncodePoint(ScalarMultiply(BasePoint, r));
        var k = ModOrder(DecodeLittleEndian(HashParts(encodedR, resolvedPublicKey, message)));
        var s = ModOrder(r + k * scalar);

        var signature = new byte[SignatureSize];
        encodedR.CopyTo(signature, 0);
        EncodeLittleEndian32(s).CopyTo(signature, 32);
        return signature;
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize)
            return false;

        var decodedPublicKey = TryDecodePoint(publicKey);
        if (decodedPublicKey is null)
            return false;

        var encodedR = signature[..32];
        var decodedR = TryDecodePoint(encodedR);
        if (decodedR is null)
            return false;

        var s = DecodeLittleEndian(signature[32..]);
        if (s >= Order)
            return false;

        var k = ModOrder(DecodeLittleEndian(HashParts(encodedR, publicKey, message)));
        var left = CofactorMultiply(ScalarMultiply(BasePoint, s));
        var right = CofactorMultiply(AddPoints(decodedR.Value, ScalarMultiply(decodedPublicKey.Value, k)));
        return PointsEqual(left, right);
    }

    private static (BigInteger Scalar, byte[] Prefix) ExpandSeed(ReadOnlySpan<byte> seed)
    {
        var digest = SHA512.HashData(seed);
        var clamped = digest[..32];
        clamped[0] &= 248;
        clamped[31] &= 127;
        clamped[31] |= 64;
        return (DecodeLittleEndian(clamped), digest[32..]);
    }

    private static byte[] HashParts(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData(first);
        hash.AppendData(second);
        return hash.GetHashAndReset();
    }

    private static byte[] HashParts(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second, ReadOnlySpan<byte> third)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData(first);
        hash.AppendData(second);
        hash.AppendData(third);
        return hash.GetHashAndReset();
    }

    private static BigInteger Mod(BigInteger value)
    {
        var remainder = value % FieldPrime;
        return remainder.Sign < 0 ? remainder + FieldPrime : remainder;
    }

    private static BigInteger ModOrder(BigInteger value)
    {
        var remainder = value % Order;
        return remainder.Sign < 0 ? remainder + Order : remainder;
    }

    private static BigInteger ModInverse(BigInteger value)
        => BigInteger.ModPow(Mod(value), FieldPrime - 2, FieldPrime);

    private static BigInteger DecodeLittleEndian(ReadOnlySpan<byte> bytes)
        => new(bytes, isUnsigned: true, isBigEndian: false);

    private static byte[] EncodeLittleEndian32(BigInteger value)
    {
        var encoded = new byte[32];
        value.TryWriteBytes(encoded, out _, isUnsigned: true, isBigEndian: false);
        return encoded;
    }

    private static ExtendedPoint AddPoints(ExtendedPoint left, ExtendedPoint right)
    {
        var a = Mod((left.Y - left.X) * (right.Y - right.X));
        var b = Mod((left.Y + left.X) * (right.Y + right.X));
        var c = Mod(left.T * DoubleCurveD * right.T);
        var d = Mod(2 * left.Z * right.Z);
        var e = b - a;
        var f = d - c;
        var g = d + c;
        var h = b + a;
        return new ExtendedPoint(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static ExtendedPoint DoublePoint(ExtendedPoint point)
    {
        var a = Mod(point.X * point.X);
        var b = Mod(point.Y * point.Y);
        var c = Mod(2 * point.Z * point.Z);
        var h = a + b;
        var sum = point.X + point.Y;
        var e = h - Mod(sum * sum);
        var g = a - b;
        var f = c + g;
        return new ExtendedPoint(Mod(e * f), Mod(g * h), Mod(f * g), Mod(e * h));
    }

    private static ExtendedPoint CofactorMultiply(ExtendedPoint point)
        => DoublePoint(DoublePoint(DoublePoint(point)));

    private static ExtendedPoint ScalarMultiply(ExtendedPoint point, BigInteger scalar)
    {
        var result = IdentityPoint;
        var current = point;
        var remaining = scalar;
        while (remaining > BigInteger.Zero)
        {
            if (!remaining.IsEven)
                result = AddPoints(result, current);
            current = DoublePoint(current);
            remaining >>= 1;
        }
        return result;
    }

    private static byte[] EncodePoint(ExtendedPoint point)
    {
        var zInverse = ModInverse(point.Z);
        var x = Mod(point.X * zInverse);
        var y = Mod(point.Y * zInverse);
        var encoded = EncodeLittleEndian32(y);
        if (!x.IsEven)
            encoded[31] |= 0x80;
        return encoded;
    }

    private static ExtendedPoint? TryDecodePoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != PublicKeySize)
            return null;
        var sign = (bytes[31] >> 7) & 1;
        Span<byte> yBytes = stackalloc byte[PublicKeySize];
        bytes.CopyTo(yBytes);
        yBytes[31] &= 0x7F;
        var y = DecodeLittleEndian(yBytes);
        if (y >= FieldPrime)
            return null;

        var y2 = Mod(y * y);
        var u = Mod(y2 - BigInteger.One);
        var v = Mod(CurveD * y2 + BigInteger.One);
        var v3 = Mod(v * v * v);
        var v7 = Mod(v3 * v3 * v);
        var x = Mod(u * v3 * BigInteger.ModPow(Mod(u * v7), (FieldPrime - 5) >> 3, FieldPrime));
        var vx2 = Mod(v * x * x);
        if (vx2 != u)
        {
            if (vx2 != Mod(-u))
                return null;
            x = Mod(x * SqrtMinusOne);
        }

        if (x.IsZero && sign != 0)
            return null;
        if ((x.IsEven ? 0 : 1) != sign)
            x = FieldPrime - x;
        return new ExtendedPoint(x, y, BigInteger.One, Mod(x * y));
    }

    private static bool PointsEqual(ExtendedPoint left, ExtendedPoint right)
        => Mod(left.X * right.Z) == Mod(right.X * left.Z)
           && Mod(left.Y * right.Z) == Mod(right.Y * left.Z);
}
