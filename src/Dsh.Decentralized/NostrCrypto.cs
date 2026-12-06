using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Asn1.X9;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Math.EC;

namespace Dsh.Decentralized;

public sealed record NostrKeyPair(byte[] PrivateKey, byte[] PublicKey)
{
    public string PublicKeyHex => Convert.ToHexStringLower(PublicKey);
    public string Npub => NostrCrypto.EncodeNpub(PublicKey);
    public string Nsec => NostrCrypto.EncodeNsec(PrivateKey);
}

public sealed record Bech32Payload(string Prefix, byte[] Data);

/** Real secp256k1 BIP-340 Schnorr signing, verification, ECDH, and NIP-19 Bech32 key encoding. */
public static class NostrCrypto
{
    public const int KeyBytes = 32;
    public const int SignatureBytes = 64;

    private const string Bech32Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private static readonly X9ECParameters Secp256k1 = SecNamedCurves.GetByName("secp256k1");
    private static readonly ECDomainParameters Domain = new(Secp256k1.Curve, Secp256k1.G, Secp256k1.N, Secp256k1.H);
    private static readonly BigInteger PrimeP = Secp256k1.Curve.Field.Characteristic;
    private static readonly BigInteger OrderN = Secp256k1.N;
    private static readonly BigInteger SqrtExponent = PrimeP.Add(BigInteger.One).ShiftRight(2);
    private static readonly BigInteger Seven = BigInteger.ValueOf(7);

    public static NostrKeyPair GenerateKeyPair()
    {
        while (true)
        {
            var raw = RandomNumberGenerator.GetBytes(KeyBytes);
            var scalar = new BigInteger(1, raw);
            if (scalar.SignValue > 0 && scalar.CompareTo(OrderN) < 0)
                return FromPrivateKey(raw);
        }
    }

    public static NostrKeyPair FromPrivateKey(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != KeyBytes)
            throw new ArgumentException("Nostr secp256k1 private key must be 32 bytes.", nameof(privateKey));
        var rawPriv = privateKey.ToArray();
        var scalar = new BigInteger(1, rawPriv);
        if (scalar.SignValue <= 0 || scalar.CompareTo(OrderN) >= 0)
            throw new ArgumentOutOfRangeException(nameof(privateKey), "Invalid secp256k1 scalar.");

        var point = Domain.G.Multiply(scalar).Normalize();
        var pubX = ToFixed32(point.AffineXCoord.ToBigInteger());
        return new NostrKeyPair(rawPriv, pubX);
    }

    public static byte[] SignBip340(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> message32, ReadOnlySpan<byte> auxRand32 = default)
    {
        if (privateKey.Length != KeyBytes)
            throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey));
        if (message32.Length != KeyBytes)
            throw new ArgumentException("Message hash must be 32 bytes.", nameof(message32));
        if (!auxRand32.IsEmpty && auxRand32.Length != KeyBytes)
            throw new ArgumentException("Auxiliary randomness must be 32 bytes when provided.", nameof(auxRand32));

        var d0 = new BigInteger(1, privateKey.ToArray());
        if (d0.SignValue <= 0 || d0.CompareTo(OrderN) >= 0)
            throw new ArgumentOutOfRangeException(nameof(privateKey), "Invalid secp256k1 private key scalar.");

        var p = Domain.G.Multiply(d0).Normalize();
        var d = HasOddY(p) ? OrderN.Subtract(d0) : d0;
        var dBytes = ToFixed32(d);
        var pBytes = ToFixed32(p.AffineXCoord.ToBigInteger());

        var aux = auxRand32.Length == KeyBytes ? auxRand32.ToArray() : RandomNumberGenerator.GetBytes(KeyBytes);
        var auxHash = TaggedHash("BIP0340/aux", aux);
        var t = new byte[KeyBytes];
        var nonceInput = new byte[KeyBytes * 3];

        try
        {
            for (var i = 0; i < KeyBytes; i++)
                t[i] = (byte)(dBytes[i] ^ auxHash[i]);

            t.CopyTo(nonceInput, 0);
            pBytes.CopyTo(nonceInput, KeyBytes);
            message32.CopyTo(nonceInput.AsSpan(KeyBytes * 2));

            var rand = TaggedHash("BIP0340/nonce", nonceInput);
            var k0 = new BigInteger(1, rand).Mod(OrderN);
            if (k0.SignValue == 0)
                throw new CryptographicException("BIP-340 nonce derivation produced zero scalar.");

            var rPoint = Domain.G.Multiply(k0).Normalize();
            var k = HasOddY(rPoint) ? OrderN.Subtract(k0) : k0;
            var rBytes = ToFixed32(rPoint.AffineXCoord.ToBigInteger());

            var challengeInput = new byte[KeyBytes * 3];
            rBytes.CopyTo(challengeInput, 0);
            pBytes.CopyTo(challengeInput, KeyBytes);
            message32.CopyTo(challengeInput.AsSpan(KeyBytes * 2));

            var e = new BigInteger(1, TaggedHash("BIP0340/challenge", challengeInput)).Mod(OrderN);
            var s = k.Add(e.Multiply(d)).Mod(OrderN);
            var sBytes = ToFixed32(s);

            var sig = new byte[SignatureBytes];
            rBytes.CopyTo(sig, 0);
            sBytes.CopyTo(sig, KeyBytes);
            return sig;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dBytes);
            CryptographicOperations.ZeroMemory(aux);
            CryptographicOperations.ZeroMemory(t);
            CryptographicOperations.ZeroMemory(nonceInput);
        }
    }

    public static bool VerifyBip340(ReadOnlySpan<byte> publicKey32, ReadOnlySpan<byte> message32, ReadOnlySpan<byte> signature64)
    {
        if (publicKey32.Length != KeyBytes || message32.Length != KeyBytes || signature64.Length != SignatureBytes)
            return false;

        var p = LiftX(publicKey32);
        if (p is null)
            return false;

        var rBytes = signature64[..KeyBytes];
        var sBytes = signature64[KeyBytes..];
        var r = new BigInteger(1, rBytes.ToArray());
        var s = new BigInteger(1, sBytes.ToArray());
        if (r.CompareTo(PrimeP) >= 0 || s.CompareTo(OrderN) >= 0)
            return false;

        var challengeInput = new byte[KeyBytes * 3];
        rBytes.CopyTo(challengeInput.AsSpan(0));
        publicKey32.CopyTo(challengeInput.AsSpan(KeyBytes));
        message32.CopyTo(challengeInput.AsSpan(KeyBytes * 2));

        var e = new BigInteger(1, TaggedHash("BIP0340/challenge", challengeInput)).Mod(OrderN);
        var sG = Domain.G.Multiply(s);
        var rPoint = e.SignValue == 0
            ? sG.Normalize()
            : sG.Add(p.Multiply(OrderN.Subtract(e))).Normalize();
        if (rPoint.IsInfinity || HasOddY(rPoint))
            return false;
        return rPoint.AffineXCoord.ToBigInteger().Equals(r);
    }

    public static byte[] ComputeEcdhSharedX(ReadOnlySpan<byte> privateKey32, ReadOnlySpan<byte> peerPublicKey32)
    {
        if (privateKey32.Length != KeyBytes)
            throw new ArgumentException("Private key must be 32 bytes.", nameof(privateKey32));
        var peerPoint = LiftX(peerPublicKey32)
            ?? throw new CryptographicException("Invalid secp256k1 peer public key.");
        var scalar = new BigInteger(1, privateKey32.ToArray());
        if (scalar.SignValue <= 0 || scalar.CompareTo(OrderN) >= 0)
            throw new CryptographicException("Invalid secp256k1 private key scalar.");
        var shared = peerPoint.Multiply(scalar).Normalize();
        if (shared.IsInfinity)
            throw new CryptographicException("ECDH shared point is at infinity.");
        return ToFixed32(shared.AffineXCoord.ToBigInteger());
    }

    public static string EncodeNpub(ReadOnlySpan<byte> publicKey32) => EncodeBech32("npub", publicKey32);

    public static string EncodeNsec(ReadOnlySpan<byte> privateKey32) => EncodeBech32("nsec", privateKey32);

    public static string ResolveHexPubKey(string pubKeyOrNpub)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pubKeyOrNpub);
        var trimmed = pubKeyOrNpub.Trim();
        if (trimmed.StartsWith("npub1", StringComparison.OrdinalIgnoreCase))
        {
            var decoded = DecodeBech32(trimmed);
            if (decoded is null || !string.Equals(decoded.Prefix, "npub", StringComparison.OrdinalIgnoreCase) || decoded.Data.Length != KeyBytes)
                throw new FormatException("Invalid NIP-19 npub string.");
            return Convert.ToHexStringLower(decoded.Data);
        }
        var bytes = Convert.FromHexString(trimmed);
        if (bytes.Length != KeyBytes)
            throw new FormatException("Nostr hex public key must be 32 bytes.");
        return Convert.ToHexStringLower(bytes);
    }

    public static Bech32Payload? DecodeBech32(string bech32)
    {
        if (string.IsNullOrWhiteSpace(bech32))
            return null;
        var trimmed = bech32.Trim();
        var hasLower = false;
        var hasUpper = false;
        foreach (var ch in trimmed)
        {
            if (ch is < (char)33 or > (char)126)
                return null;
            if (ch is >= 'a' and <= 'z')
                hasLower = true;
            else if (ch is >= 'A' and <= 'Z')
                hasUpper = true;
        }
        if (hasLower && hasUpper)
            return null;

        var lower = hasUpper ? trimmed.ToLowerInvariant() : trimmed;
        var sep = lower.LastIndexOf('1');
        if (sep <= 0 || sep + 7 > lower.Length)
            return null;
        var hrp = lower[..sep];
        var dataPart = lower[(sep + 1)..];
        var values = new byte[dataPart.Length];
        for (var i = 0; i < dataPart.Length; i++)
        {
            var idx = Bech32Charset.IndexOf(dataPart[i]);
            if (idx < 0)
                return null;
            values[i] = (byte)idx;
        }
        if (!VerifyBech32Checksum(hrp, values))
            return null;
        var converted = ConvertBits(values[..^6], 5, 8, pad: false);
        return converted is null ? null : new Bech32Payload(hrp, converted);
    }

    public static string EncodeBech32(string hrp, ReadOnlySpan<byte> data)
    {
        var fiveBit = ConvertBits(data, 8, 5, pad: true)
            ?? throw new ArgumentException("Failed to convert data bits for Bech32 encoding.", nameof(data));
        var checksum = CreateBech32Checksum(hrp, fiveBit);
        var builder = new StringBuilder(hrp.Length + 1 + fiveBit.Length + checksum.Length);
        builder.Append(hrp).Append('1');
        foreach (var value in fiveBit)
            builder.Append(Bech32Charset[value]);
        foreach (var value in checksum)
            builder.Append(Bech32Charset[value]);
        return builder.ToString();
    }

    private static Org.BouncyCastle.Math.EC.ECPoint? LiftX(ReadOnlySpan<byte> xBytes)
    {
        if (xBytes.Length != KeyBytes)
            return null;
        var x = new BigInteger(1, xBytes.ToArray());
        if (x.CompareTo(PrimeP) >= 0)
            return null;
        var ySquared = x.ModPow(BigInteger.Three, PrimeP).Add(Seven).Mod(PrimeP);
        var y = ySquared.ModPow(SqrtExponent, PrimeP);
        if (!y.ModPow(BigInteger.Two, PrimeP).Equals(ySquared))
            return null;
        if (y.TestBit(0))
            y = PrimeP.Subtract(y);
        return Secp256k1.Curve.CreatePoint(x, y);
    }

    private static bool HasOddY(Org.BouncyCastle.Math.EC.ECPoint point)
        => point.AffineYCoord.ToBigInteger().TestBit(0);

    private static byte[] TaggedHash(string tag, ReadOnlySpan<byte> message)
    {
        var tagHash = SHA256.HashData(Encoding.UTF8.GetBytes(tag));
        var buffer = new byte[tagHash.Length * 2 + message.Length];
        tagHash.CopyTo(buffer, 0);
        tagHash.CopyTo(buffer, tagHash.Length);
        message.CopyTo(buffer.AsSpan(tagHash.Length * 2));
        return SHA256.HashData(buffer);
    }

    private static byte[] ToFixed32(BigInteger value)
    {
        var raw = value.ToByteArrayUnsigned();
        if (raw.Length == KeyBytes)
            return raw;
        var result = new byte[KeyBytes];
        if (raw.Length > KeyBytes)
            Array.Copy(raw, raw.Length - KeyBytes, result, 0, KeyBytes);
        else
            Array.Copy(raw, 0, result, KeyBytes - raw.Length, raw.Length);
        return result;
    }

    private static uint Bech32Polymod(byte[] values)
    {
        uint[] generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];
        uint chk = 1;
        foreach (var value in values)
        {
            var top = chk >> 25;
            chk = ((chk & 0x1ffffff) << 5) ^ value;
            for (var i = 0; i < 5; i++)
            {
                if (((top >> i) & 1) != 0)
                    chk ^= generator[i];
            }
        }
        return chk;
    }

    private static byte[] ExpandHrp(string hrp)
    {
        var expanded = new byte[hrp.Length * 2 + 1];
        for (var i = 0; i < hrp.Length; i++)
        {
            expanded[i] = (byte)(hrp[i] >> 5);
            expanded[i + hrp.Length + 1] = (byte)(hrp[i] & 31);
        }
        expanded[hrp.Length] = 0;
        return expanded;
    }

    private static bool VerifyBech32Checksum(string hrp, byte[] values)
    {
        var expanded = ExpandHrp(hrp);
        var combined = new byte[expanded.Length + values.Length];
        expanded.CopyTo(combined, 0);
        values.CopyTo(combined, expanded.Length);
        return Bech32Polymod(combined) == 1;
    }

    private static byte[] CreateBech32Checksum(string hrp, byte[] data)
    {
        var expanded = ExpandHrp(hrp);
        var combined = new byte[expanded.Length + data.Length + 6];
        expanded.CopyTo(combined, 0);
        data.CopyTo(combined, expanded.Length);
        var polymod = Bech32Polymod(combined) ^ 1;
        var checksum = new byte[6];
        for (var i = 0; i < 6; i++)
            checksum[i] = (byte)((polymod >> (5 * (5 - i))) & 31);
        return checksum;
    }

    private static byte[]? ConvertBits(ReadOnlySpan<byte> data, int fromBits, int toBits, bool pad)
    {
        var acc = 0;
        var bits = 0;
        var maxv = (1 << toBits) - 1;
        var output = new List<byte>();
        foreach (var value in data)
        {
            if ((value >> fromBits) != 0)
                return null;
            acc = (acc << fromBits) | value;
            bits += fromBits;
            while (bits >= toBits)
            {
                bits -= toBits;
                output.Add((byte)((acc >> bits) & maxv));
            }
        }
        if (pad)
        {
            if (bits > 0)
                output.Add((byte)((acc << (toBits - bits)) & maxv));
        }
        else if (bits >= fromBits || ((acc << (toBits - bits)) & maxv) != 0)
        {
            return null;
        }
        return [.. output];
    }
}
