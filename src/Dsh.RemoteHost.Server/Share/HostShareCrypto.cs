using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Channels;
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
            var prefix = digest.AsSpan(32, 32);
            var pub = privateKeyOrSeed.Length == SeedSize + PublicKeySize ? privateKeyOrSeed[SeedSize..].ToArray() : EncodePoint(ScalarMult(a, BasePoint));
            var r = ModL(FromLittleEndian(HashParts(prefix, message)));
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
            if (check != ModP(-u)) return null;
            x = ModP(x * SqrtM1);
        }
        if (x.IsZero && sign == 1) return null;
        return (x.IsEven ? 0 : 1) == sign ? x : P - x;
    }

    private static Point Add(Point p1, Point p2)
    {
        var a = ModP((p1.Y - p1.X) * (p2.Y - p2.X));
        var b = ModP((p1.Y + p1.X) * (p2.Y + p2.X));
        var c = ModP(p1.T * TwoD * p2.T);
        var d = ModP(p1.Z * 2 * p2.Z);
        var (e, f, g, h) = (ModP(b - a), ModP(d - c), ModP(d + c), ModP(b + a));
        return new(ModP(e * f), ModP(g * h), ModP(f * g), ModP(e * h));
    }

    private static Point ScalarMult(BigInteger scalar, Point point)
    {
        var (acc, addend) = (Identity, point);
        for (var s = scalar; s > 0; s >>= 1)
        {
            if (!s.IsEven) acc = Add(acc, addend);
            addend = Add(addend, addend);
        }
        return acc;
    }

    private static byte[] EncodePoint(Point point)
    {
        var zInv = ModInv(point.Z);
        var (x, y) = (ModP(point.X * zInv), ModP(point.Y * zInv));
        var bytes = new byte[PublicKeySize];
        WriteLittleEndian32(y, bytes);
        if (!x.IsEven) bytes[31] |= 0x80;
        return bytes;
    }

    private static Point? DecodePoint(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != PublicKeySize) return null;
        Span<byte> copy = stackalloc byte[PublicKeySize];
        bytes.CopyTo(copy);
        var sign = (copy[31] >> 7) & 1;
        copy[31] &= 0x7F;
        var y = FromLittleEndian(copy);
        return y < P && RecoverX(y, sign) is { } x ? new(x, y, 1, ModP(x * y)) : null;
    }

    private static BigInteger ClampToScalar(Span<byte> s)
    {
        s[0] &= 248; s[31] &= 127; s[31] |= 64;
        return FromLittleEndian(s);
    }

    private static byte[] HashParts(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c = default)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hasher.AppendData(a); hasher.AppendData(b);
        if (!c.IsEmpty) hasher.AppendData(c);
        return hasher.GetHashAndReset();
    }

    private static BigInteger FromLittleEndian(ReadOnlySpan<byte> bytes) => new(bytes, isUnsigned: true, isBigEndian: false);
    private static void WriteLittleEndian32(BigInteger value, Span<byte> target) { target.Clear(); value.TryWriteBytes(target, out _, isUnsigned: true, isBigEndian: false); }
    private static BigInteger ModInv(BigInteger value) => BigInteger.ModPow(ModP(value), P - 2, P);
    private static BigInteger ModP(BigInteger value) { var r = value % P; return r.Sign < 0 ? r + P : r; }
    private static BigInteger ModL(BigInteger value) { var r = value % L; return r.Sign < 0 ? r + L : r; }
}

/** Node identity backed by a 32-byte Ed25519 seed persisted owner-only in identity.key. */
public sealed class HostShareIdentity : IDisposable
{
    public const string KeyFileName = "identity.key";
    private readonly byte[] _publicKey;
    private readonly byte[] _privateKey;

    private HostShareIdentity(byte[] publicKey, byte[] privateKey)
    {
        _publicKey = publicKey; _privateKey = privateKey;
        NodeId = Convert.ToHexStringLower(publicKey);
    }

    public string NodeId { get; }
    public ReadOnlySpan<byte> PublicKey => _publicKey;

    public static HostShareIdentity LoadOrCreate(string stateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
        RejectSymlink(stateDirectory);
        OwnerOnlyFiles.EnsureDirectory(stateDirectory);
        var keyPath = Path.Combine(stateDirectory, KeyFileName);
        RejectSymlink(keyPath);
        var seed = File.Exists(keyPath) ? ReadExistingSeed(keyPath) : CreateSeedFile(keyPath);
        try
        {
            var (pub, priv) = Ed25519.KeyPairFromSeed(seed);
            return new(pub, priv);
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    public static string? TryReadNodeId(string stateDirectory)
    {
        var keyPath = Path.Combine(stateDirectory, KeyFileName);
        if (!File.Exists(keyPath)) return null;
        var seed = File.ReadAllBytes(keyPath);
        try
        {
            if (seed.Length != Ed25519.SeedSize) return null;
            var (pub, priv) = Ed25519.KeyPairFromSeed(seed);
            CryptographicOperations.ZeroMemory(priv);
            return Convert.ToHexStringLower(pub);
        }
        finally { CryptographicOperations.ZeroMemory(seed); }
    }

    public static byte[]? TryDecodeNodeId(string? nodeId)
    {
        if (nodeId is not { Length: Ed25519.PublicKeySize * 2 }) return null;
        try { return Convert.FromHexString(nodeId); }
        catch (FormatException) { return null; }
    }

    public byte[] Sign(ReadOnlySpan<byte> message) => Ed25519.Sign(_privateKey, message);
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) => Ed25519.Verify(publicKey, message, signature);
    public void Dispose() => CryptographicOperations.ZeroMemory(_privateKey);

    private static byte[] ReadExistingSeed(string keyPath)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var seed = File.ReadAllBytes(keyPath);
        if (seed.Length != Ed25519.SeedSize) throw new InvalidDataException($"Corrupt identity seed in {keyPath}; expected {Ed25519.SeedSize} bytes.");
        return seed;
    }

    private static byte[] CreateSeedFile(string keyPath)
    {
        var seed = RandomNumberGenerator.GetBytes(Ed25519.SeedSize);
        var tempPath = $"{keyPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = OwnerOnlyFiles.Create(tempPath)) stream.Write(seed);
            try { File.Move(tempPath, keyPath, overwrite: false); return seed; }
            catch (IOException) when (File.Exists(keyPath)) { CryptographicOperations.ZeroMemory(seed); return ReadExistingSeed(keyPath); }
        }
        finally { if (File.Exists(tempPath)) File.Delete(tempPath); }
    }

    private static void RejectSymlink(string path)
    {
        if (new FileInfo(path).LinkTarget is not null || new DirectoryInfo(path).LinkTarget is not null)
            throw new IOException($"Host share state path must not be a symbolic link: {path}");
    }
}

/** Encrypted P2P TCP listener and connector using ECDH P-256 + Ed25519 mutual auth and HKDF-SHA256 AesGcm framing. */
public sealed class HostShareTransport(HostShareIdentity identity, bool bindAllInterfaces = false, int port = 0) : IAsyncDisposable
{
    private static ReadOnlySpan<byte> HandshakeMagic => "DSHS1\0"u8;
    private static ReadOnlySpan<byte> TranscriptPrefix => "dsh-host-share-v1"u8;
    private const int NonceSize = 32;
    private const int MaxSpkiBytes = 1024;
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly HashSet<HostShareSession> _sessions = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _acceptCts;
    private Task? _acceptLoop;
    private bool _disposed;

    public bool BindAllInterfaces { get; } = bindAllInterfaces;
    public IPEndPoint? LocalEndPoint { get; private set; }
    public IReadOnlyList<string> ListenAddresses { get; private set; } = [];

    public void Start(Func<HostShareSession, CancellationToken, Task> onAccepted, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener is not null) throw new InvalidOperationException("HostShareTransport is already started.");
            _listener = new TcpListener(BindAllInterfaces ? IPAddress.Any : IPAddress.Loopback, port);
            _listener.Start();
            LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
            ListenAddresses = ResolveListenAddresses(LocalEndPoint, BindAllInterfaces);
            _acceptCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _acceptLoop = AcceptLoopAsync(_listener, onAccepted, _acceptCts.Token);
        }
    }

    public async Task<HostShareSession> ConnectAsync(
        IPEndPoint remoteEndPoint, string? expectedPeerNodeId = null,
        Func<HostShareSession, ReadOnlyMemory<byte>, CancellationToken, Task>? onControl = null,
        Func<HostShareSession, HostShareMuxStream, ReadOnlyMemory<byte>, CancellationToken, Task>? onStream = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(remoteEndPoint.Address, remoteEndPoint.Port, cancellationToken).ConfigureAwait(false);
            var session = await HandshakeAsClientAsync(client.GetStream(), client, remoteEndPoint, expectedPeerNodeId, onControl, onStream, cancellationToken).ConfigureAwait(false);
            TrackSession(session);
            return session;
        }
        catch { client.Dispose(); throw; }
    }

    public IReadOnlyList<string> ConnectedPeerIds()
    {
        lock (_gate) return [.. _sessions.Where(s => !s.IsClosed).Select(s => s.PeerNodeId).Distinct(StringComparer.Ordinal)];
    }

    public IReadOnlyList<HostShareSession> ActiveSessionsForPeer(string peerNodeId)
    {
        lock (_gate) return [.. _sessions.Where(s => !s.IsClosed && string.Equals(s.PeerNodeId, peerNodeId, StringComparison.Ordinal))];
    }

    public int DisconnectPeer(string peerNodeId)
    {
        List<HostShareSession> matching;
        lock (_gate) matching = [.. _sessions.Where(s => string.Equals(s.PeerNodeId, peerNodeId, StringComparison.Ordinal))];
        foreach (var session in matching) session.MarkClosed();
        return matching.Count;
    }

    public void DisconnectAll()
    {
        HostShareSession[] all;
        lock (_gate) all = [.. _sessions];
        foreach (var session in all) session.MarkClosed();
    }

    public async ValueTask DisposeAsync()
    {
        TcpListener? listener; CancellationTokenSource? acceptCts; Task? acceptLoop; HostShareSession[] sessions;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            (listener, _listener, acceptCts, _acceptCts, acceptLoop, _acceptLoop) = (_listener, null, _acceptCts, null, _acceptLoop, null);
            sessions = [.. _sessions]; _sessions.Clear();
        }
        if (acceptCts is not null) await acceptCts.CancelAsync().ConfigureAwait(false);
        listener?.Stop();
        if (acceptLoop is not null) try { await acceptLoop.ConfigureAwait(false); } catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException) { }
        acceptCts?.Dispose();
        foreach (var session in sessions) { session.MarkClosed(); await session.DisposeAsync().ConfigureAwait(false); }
    }

    private async Task AcceptLoopAsync(TcpListener listener, Func<HostShareSession, CancellationToken, Task> onAccepted, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (cancellationToken.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { break; }
            _ = AcceptClientAsync(client, onAccepted, cancellationToken);
        }
    }

    private async Task AcceptClientAsync(TcpClient client, Func<HostShareSession, CancellationToken, Task> onAccepted, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HandshakeTimeout);
            var remote = client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.Loopback, 0);
            var session = await HandshakeAsServerAsync(client.GetStream(), client, remote, timeout.Token).ConfigureAwait(false);
            TrackSession(session);
            await onAccepted(session, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or CryptographicException or SocketException or OperationCanceledException or ObjectDisposedException) { client.Dispose(); }
    }

    private void TrackSession(HostShareSession session)
    {
        lock (_gate) { if (_disposed) { session.MarkClosed(); return; } _sessions.Add(session); }
        session.Closed += EvictSession;
        if (session.IsClosed) EvictSession(session);
    }

    private void EvictSession(HostShareSession session) { lock (_gate) _sessions.Remove(session); }

    private async Task<HostShareSession> HandshakeAsClientAsync(
        Stream stream, IDisposable owner, IPEndPoint remoteEndPoint, string? expectedPeerNodeId,
        Func<HostShareSession, ReadOnlyMemory<byte>, CancellationToken, Task>? onControl,
        Func<HostShareSession, HostShareMuxStream, ReadOnlyMemory<byte>, CancellationToken, Task>? onStream,
        CancellationToken cancellationToken)
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var clientSpki = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        var clientNonce = RandomNumberGenerator.GetBytes(NonceSize);
        await WriteHelloAsync(stream, identity.PublicKey, clientSpki, clientNonce, default, cancellationToken).ConfigureAwait(false);
        var (serverPub, serverSpki, serverNonce, serverSig) = await ReadHelloAsync(stream, true, cancellationToken).ConfigureAwait(false);
        if (expectedPeerNodeId is not null)
        {
            var expectedPub = HostShareIdentity.TryDecodeNodeId(expectedPeerNodeId) ?? throw new CryptographicException("Expected peer NodeId is invalid.");
            if (!CryptographicOperations.FixedTimeEquals(serverPub, expectedPub)) throw new CryptographicException("Remote peer NodeId mismatch.");
        }
        var transcript = ComputeTranscript(identity.PublicKey, clientSpki, clientNonce, serverPub, serverSpki, serverNonce);
        if (!HostShareIdentity.Verify(serverPub, TaggedTranscript(transcript, "server"u8), serverSig))
            throw new CryptographicException("Remote peer Ed25519 handshake signature failed.");
        await stream.WriteAsync(identity.Sign(TaggedTranscript(transcript, "client"u8)), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        var (c2s, s2c) = DeriveSessionKeys(ecdh, serverSpki, transcript);
        return new(Convert.ToHexStringLower(serverPub), remoteEndPoint, stream, owner, true, c2s, s2c, onControl, onStream);
    }

    private async Task<HostShareSession> HandshakeAsServerAsync(Stream stream, IDisposable owner, IPEndPoint remoteEndPoint, CancellationToken cancellationToken)
    {
        var (clientPub, clientSpki, clientNonce, _) = await ReadHelloAsync(stream, false, cancellationToken).ConfigureAwait(false);
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var serverSpki = ecdh.PublicKey.ExportSubjectPublicKeyInfo();
        var serverNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var transcript = ComputeTranscript(clientPub, clientSpki, clientNonce, identity.PublicKey, serverSpki, serverNonce);
        var serverSig = identity.Sign(TaggedTranscript(transcript, "server"u8));
        await WriteHelloAsync(stream, identity.PublicKey, serverSpki, serverNonce, serverSig, cancellationToken).ConfigureAwait(false);
        var clientSig = new byte[Ed25519.SignatureSize];
        await stream.ReadExactlyAsync(clientSig, cancellationToken).ConfigureAwait(false);
        if (!HostShareIdentity.Verify(clientPub, TaggedTranscript(transcript, "client"u8), clientSig))
            throw new CryptographicException("Client Ed25519 handshake signature failed.");
        var (c2s, s2c) = DeriveSessionKeys(ecdh, clientSpki, transcript);
        return new(Convert.ToHexStringLower(clientPub), remoteEndPoint, stream, owner, false, s2c, c2s);
    }

    private static Task WriteHelloAsync(Stream stream, ReadOnlySpan<byte> edPub, byte[] ecdhSpki, byte[] nonce, ReadOnlySpan<byte> sig, CancellationToken ct)
    {
        var buf = new byte[HandshakeMagic.Length + Ed25519.PublicKeySize + 2 + ecdhSpki.Length + NonceSize + sig.Length];
        var offset = 0;
        HandshakeMagic.CopyTo(buf.AsSpan(offset)); offset += HandshakeMagic.Length;
        edPub.CopyTo(buf.AsSpan(offset)); offset += Ed25519.PublicKeySize;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(offset, 2), checked((ushort)ecdhSpki.Length)); offset += 2;
        ecdhSpki.CopyTo(buf.AsSpan(offset)); offset += ecdhSpki.Length;
        nonce.CopyTo(buf.AsSpan(offset)); offset += NonceSize;
        if (!sig.IsEmpty) sig.CopyTo(buf.AsSpan(offset));
        return WriteAndFlushAsync(stream, buf, ct);
    }

    private static async Task WriteAndFlushAsync(Stream stream, byte[] buf, CancellationToken ct)
    {
        await stream.WriteAsync(buf, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(byte[] EdPub, byte[] EcdhSpki, byte[] Nonce, byte[] Signature)> ReadHelloAsync(Stream stream, bool expectSig, CancellationToken ct)
    {
        var header = new byte[HandshakeMagic.Length + Ed25519.PublicKeySize + 2];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (!header.AsSpan(0, HandshakeMagic.Length).SequenceEqual(HandshakeMagic)) throw new IOException("Invalid HostShare handshake magic.");
        var edPub = header.AsSpan(HandshakeMagic.Length, Ed25519.PublicKeySize).ToArray();
        var spkiLen = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(HandshakeMagic.Length + Ed25519.PublicKeySize, 2));
        if (spkiLen is 0 or > MaxSpkiBytes) throw new IOException($"Invalid ECDH key length: {spkiLen}.");
        var ecdhSpki = new byte[spkiLen];
        await stream.ReadExactlyAsync(ecdhSpki, ct).ConfigureAwait(false);
        var nonce = new byte[NonceSize];
        await stream.ReadExactlyAsync(nonce, ct).ConfigureAwait(false);
        var sig = expectSig ? new byte[Ed25519.SignatureSize] : [];
        if (expectSig) await stream.ReadExactlyAsync(sig, ct).ConfigureAwait(false);
        return (edPub, ecdhSpki, nonce, sig);
    }

    private static byte[] ComputeTranscript(ReadOnlySpan<byte> cPub, ReadOnlySpan<byte> cSpki, ReadOnlySpan<byte> cNonce, ReadOnlySpan<byte> sPub, ReadOnlySpan<byte> sSpki, ReadOnlySpan<byte> sNonce)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(TranscriptPrefix); sha.AppendData(cPub); sha.AppendData(cSpki); sha.AppendData(cNonce);
        sha.AppendData(sPub); sha.AppendData(sSpki); sha.AppendData(sNonce);
        return sha.GetHashAndReset();
    }

    private static byte[] TaggedTranscript(ReadOnlySpan<byte> transcript, ReadOnlySpan<byte> label)
    {
        var tagged = new byte[transcript.Length + label.Length];
        transcript.CopyTo(tagged); label.CopyTo(tagged.AsSpan(transcript.Length));
        return tagged;
    }

    private static (byte[] C2s, byte[] S2c) DeriveSessionKeys(ECDiffieHellman localEcdh, ReadOnlySpan<byte> peerSpki, ReadOnlySpan<byte> transcript)
    {
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
        if (peer.KeySize != 256) throw new CryptographicException("Unexpected ECDH curve size.");
        var secret = localEcdh.DeriveRawSecretAgreement(peer.PublicKey);
        try
        {
            var c2s = new byte[32];
            var s2c = new byte[32];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, c2s, transcript, "dsh-share-c2s"u8);
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, s2c, transcript, "dsh-share-s2c"u8);
            return (c2s, s2c);
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static IReadOnlyList<string> ResolveListenAddresses(IPEndPoint bound, bool bindAll)
    {
        if (!bindAll) return [$"{bound.Address}:{bound.Port}"];
        List<string> addresses = [];
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
                addresses.AddRange(nic.GetIPProperties().UnicastAddresses.Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork).Select(u => $"{u.Address}:{bound.Port}"));
        }
        catch (NetworkInformationException) { }
        return addresses.Count > 0 ? addresses : [$"127.0.0.1:{bound.Port}"];
    }
}

/** Encrypted multiplexed P2P session with directional AesGcm channels and explicit disconnect eviction. */
public sealed class HostShareSession : IAsyncDisposable
{
    public const int MaxFramePlaintextBytes = 1024 * 1024;
    private const int MuxHeaderBytes = 5;
    private const int GcmTagBytes = 16;
    private const int GcmNonceBytes = 12;
    private const int MaxConcurrentStreams = 256;
    private const byte FrameControl = 0, FrameStreamOpen = 1, FrameStreamData = 2, FrameStreamClose = 3, FrameStreamReset = 4;

    private readonly Stream _stream;
    private readonly IDisposable _owner;
    private readonly bool _isInitiator;
    private readonly AesGcm _sendAes, _recvAes;
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<uint, HostShareMuxStream> _streams = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly TaskCompletionSource _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Func<HostShareSession, ReadOnlyMemory<byte>, CancellationToken, Task>? _onControl;
    private Func<HostShareSession, HostShareMuxStream, ReadOnlyMemory<byte>, CancellationToken, Task>? _onStream;
    private ulong _sendSeq, _recvSeq;
    private long _nextStreamId;
    private int _closed, _disposed;
    private Task? _receiveTask;

    internal HostShareSession(
        string peerNodeId, IPEndPoint remoteEndPoint, Stream stream, IDisposable owner, bool isInitiator, byte[] sendKey, byte[] recvKey,
        Func<HostShareSession, ReadOnlyMemory<byte>, CancellationToken, Task>? onControl = null,
        Func<HostShareSession, HostShareMuxStream, ReadOnlyMemory<byte>, CancellationToken, Task>? onStream = null)
    {
        PeerNodeId = peerNodeId; RemoteEndPoint = remoteEndPoint; _stream = stream; _owner = owner; _isInitiator = isInitiator;
        _sendAes = new AesGcm(sendKey, GcmTagBytes); _recvAes = new AesGcm(recvKey, GcmTagBytes);
        CryptographicOperations.ZeroMemory(sendKey); CryptographicOperations.ZeroMemory(recvKey);
        _onControl = onControl; _onStream = onStream;
        _nextStreamId = isInitiator ? -1 : 0;
    }

    public string PeerNodeId { get; }
    public IPEndPoint RemoteEndPoint { get; }
    public bool IsClosed => Volatile.Read(ref _closed) != 0;
    public CancellationToken LifetimeToken => _lifetimeCts.Token;
    public Task ClosedTask => _closedTcs.Task;
    public event Action<HostShareSession>? Closed;

    public void StartReceiving(
        Func<HostShareSession, ReadOnlyMemory<byte>, CancellationToken, Task>? onControl = null,
        Func<HostShareSession, HostShareMuxStream, ReadOnlyMemory<byte>, CancellationToken, Task>? onStream = null)
    {
        _onControl = onControl ?? _onControl; _onStream = onStream ?? _onStream;
        _receiveTask ??= Task.Run(ReceiveLoopAsync);
    }

    public Task SendControlAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        => SendFrameAsync(0, FrameControl, payload, cancellationToken);

    public async Task<HostShareMuxStream> OpenStreamAsync(ReadOnlyMemory<byte> metadata = default, CancellationToken cancellationToken = default)
    {
        if (IsClosed) throw new IOException("Host share session is closed.");
        if (_streams.Count >= MaxConcurrentStreams) throw new IOException("Maximum concurrent multiplexed streams reached.");
        var streamId = checked((uint)Interlocked.Add(ref _nextStreamId, 2));
        var muxStream = new HostShareMuxStream(this, streamId);
        if (!_streams.TryAdd(streamId, muxStream)) throw new IOException($"Duplicate multiplexed stream ID {streamId}.");
        try { await SendFrameAsync(streamId, FrameStreamOpen, metadata, cancellationToken).ConfigureAwait(false); return muxStream; }
        catch { _streams.TryRemove(streamId, out _); muxStream.Abort(new IOException("Failed to open stream.")); throw; }
    }

    internal Task SendStreamDataAsync(uint streamId, ReadOnlyMemory<byte> payload, CancellationToken ct) => SendFrameAsync(streamId, FrameStreamData, payload, ct);
    internal async Task SendStreamCloseAsync(uint streamId)
    {
        if (!IsClosed) try { await SendFrameAsync(streamId, FrameStreamClose, ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false); } catch (Exception error) when (error is IOException or ObjectDisposedException or SocketException or OperationCanceledException) { }
    }
    internal void RemoveStream(uint streamId) => _streams.TryRemove(streamId, out _);

    public void MarkClosed()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _stream.Dispose(); } catch (IOException) { }
        try { _owner.Dispose(); } catch (IOException) { }
        foreach (var key in _streams.Keys) if (_streams.TryRemove(key, out var stream)) stream.Abort(new IOException("Host share session closed."));
        Closed?.Invoke(this);
        _closedTcs.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        MarkClosed();
        if (_receiveTask is not null) try { await _receiveTask.ConfigureAwait(false); } catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        else { _sendAes.Dispose(); _recvAes.Dispose(); }
        _lifetimeCts.Dispose(); _sendGate.Dispose();
    }

    private async Task SendFrameAsync(uint streamId, byte frameType, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        if (payload.Length > MaxFramePlaintextBytes - MuxHeaderBytes) throw new ArgumentOutOfRangeException(nameof(payload), "Frame payload exceeds maximum size.");
        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsClosed) throw new IOException("Host share session is closed.");
            var plainLen = MuxHeaderBytes + payload.Length;
            var cipherLen = plainLen + GcmTagBytes;
            var plain = ArrayPool<byte>.Shared.Rent(plainLen);
            var wire = ArrayPool<byte>.Shared.Rent(4 + cipherLen);
            try
            {
                BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(0, 4), streamId);
                plain[4] = frameType;
                payload.Span.CopyTo(plain.AsSpan(MuxHeaderBytes));
                Span<byte> nonce = stackalloc byte[GcmNonceBytes];
                BuildNonce(_isInitiator ? (byte)1 : (byte)2, checked(_sendSeq++), nonce);
                BinaryPrimitives.WriteInt32BigEndian(wire.AsSpan(0, 4), cipherLen);
                _sendAes.Encrypt(nonce, plain.AsSpan(0, plainLen), wire.AsSpan(4, plainLen), wire.AsSpan(4 + plainLen, GcmTagBytes), nonce);
                await _stream.WriteAsync(wire.AsMemory(0, 4 + cipherLen), cancellationToken).ConfigureAwait(false);
                await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(plain, clearArray: true); ArrayPool<byte>.Shared.Return(wire, clearArray: false); }
        }
        finally { _sendGate.Release(); }
    }

    private async Task ReceiveLoopAsync()
    {
        var lenBuffer = new byte[4];
        var nonce = new byte[GcmNonceBytes];
        try
        {
            while (!IsClosed && !_lifetimeCts.IsCancellationRequested && await ReadHeaderAsync(lenBuffer).ConfigureAwait(false))
            {
                var cipherLen = BinaryPrimitives.ReadInt32BigEndian(lenBuffer);
                if (cipherLen < MuxHeaderBytes + GcmTagBytes || cipherLen > MaxFramePlaintextBytes + GcmTagBytes)
                    throw new IOException($"Invalid encrypted frame length: {cipherLen}.");
                var plainLen = cipherLen - GcmTagBytes;
                var wire = ArrayPool<byte>.Shared.Rent(cipherLen);
                var plain = new byte[plainLen];
                try
                {
                    await _stream.ReadExactlyAsync(wire.AsMemory(0, cipherLen), _lifetimeCts.Token).ConfigureAwait(false);
                    BuildNonce(_isInitiator ? (byte)2 : (byte)1, checked(_recvSeq++), nonce);
                    _recvAes.Decrypt(nonce, wire.AsSpan(0, plainLen), wire.AsSpan(plainLen, GcmTagBytes), plain, nonce);
                }
                finally { ArrayPool<byte>.Shared.Return(wire, clearArray: false); }
                await DispatchFrameAsync(BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(0, 4)), plain[4], plain.AsMemory(MuxHeaderBytes)).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or CryptographicException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        finally
        {
            MarkClosed();
            await _sendGate.WaitAsync().ConfigureAwait(false);
            try { _sendAes.Dispose(); _recvAes.Dispose(); } finally { _sendGate.Release(); }
        }
    }

    private async Task<bool> ReadHeaderAsync(byte[] lenBuffer)
    {
        for (var read = 0; read < 4;)
        {
            var n = await _stream.ReadAsync(lenBuffer.AsMemory(read, 4 - read), _lifetimeCts.Token).ConfigureAwait(false);
            if (n == 0) return read == 0 ? false : throw new EndOfStreamException("Truncated HostShare frame length.");
            read += n;
        }
        return true;
    }

    private async Task DispatchFrameAsync(uint streamId, byte frameType, ReadOnlyMemory<byte> payload)
    {
        switch (frameType)
        {
            case FrameControl when streamId == 0:
                if (_onControl is { } control) await control(this, payload, _lifetimeCts.Token).ConfigureAwait(false);
                return;
            case FrameStreamOpen when streamId != 0 && ((_isInitiator && streamId % 2 == 0) || (!_isInitiator && streamId % 2 == 1)):
                if (_streams.Count >= MaxConcurrentStreams) throw new IOException("Peer exceeded max concurrent streams.");
                var stream = new HostShareMuxStream(this, streamId);
                if (!_streams.TryAdd(streamId, stream)) throw new IOException($"Duplicate stream ID {streamId}.");
                if (_onStream is { } handler) _ = handler(this, stream, payload, _lifetimeCts.Token);
                else { _streams.TryRemove(streamId, out _); await stream.DisposeAsync().ConfigureAwait(false); }
                return;
            case FrameStreamData:
                if (_streams.TryGetValue(streamId, out var target)) target.EnqueueIncoming(payload.ToArray());
                return;
            case FrameStreamClose:
                if (_streams.TryGetValue(streamId, out var closing)) closing.CompleteIncoming();
                return;
            case FrameStreamReset:
                if (_streams.TryRemove(streamId, out var reset)) reset.Abort(new IOException("Stream reset by peer."));
                return;
            default:
                throw new IOException($"Invalid mux frame {frameType} for stream {streamId}.");
        }
    }

    private static void BuildNonce(byte direction, ulong sequence, Span<byte> destination)
    {
        destination.Clear(); destination[0] = direction;
        BinaryPrimitives.WriteUInt64BigEndian(destination[4..], sequence);
    }
}

/** Bidirectional multiplexed stream running over an encrypted HostShareSession. */
public sealed class HostShareMuxStream : Stream
{
    private const int ChunkSize = HostShareSession.MaxFramePlaintextBytes - 64;
    private readonly HostShareSession _session;
    private readonly uint _streamId;
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private byte[]? _current;
    private int _currentOffset, _writeClosed, _readClosed, _disposed;

    internal HostShareMuxStream(HostShareSession session, uint streamId) { _session = session; _streamId = streamId; }

    public uint StreamId => _streamId;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        while (_current is null || _currentOffset >= _current.Length)
        {
            if (!await _incoming.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
            if (_incoming.Reader.TryRead(out var next) && next.Length > 0) { _current = next; _currentOffset = 0; }
        }
        var copy = Math.Min(buffer.Length, _current.Length - _currentOffset);
        _current.AsSpan(_currentOffset, copy).CopyTo(buffer.Span);
        _currentOffset += copy;
        if (_currentOffset >= _current.Length) _current = null;
        return copy;
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _writeClosed) != 0, this);
        for (var offset = 0; offset < buffer.Length;)
        {
            var slice = Math.Min(ChunkSize, buffer.Length - offset);
            await _session.SendStreamDataAsync(_streamId, buffer.Slice(offset, slice), cancellationToken).ConfigureAwait(false);
            offset += slice;
        }
    }

    public async Task CloseWriteAsync() { if (Interlocked.Exchange(ref _writeClosed, 1) == 0) await _session.SendStreamCloseAsync(_streamId).ConfigureAwait(false); }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await CloseWriteAsync().ConfigureAwait(false); }
        finally { CompleteIncoming(); _session.RemoveStream(_streamId); GC.SuppressFinalize(this); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { CloseWriteAsync().GetAwaiter().GetResult(); }
            finally { CompleteIncoming(); _session.RemoveStream(_streamId); }
        }
        base.Dispose(disposing);
    }
    internal void EnqueueIncoming(byte[] data) => _incoming.Writer.TryWrite(data);
    internal void CompleteIncoming() { if (Interlocked.Exchange(ref _readClosed, 1) == 0) _incoming.Writer.TryComplete(); }
    internal void Abort(Exception error) { Interlocked.Exchange(ref _writeClosed, 1); if (Interlocked.Exchange(ref _readClosed, 1) == 0) _incoming.Writer.TryComplete(error); }
}
