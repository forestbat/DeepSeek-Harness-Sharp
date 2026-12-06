using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Dsh.Fabric.Runtime.Direct;

/** Pure-C# TCP + ECDH P-256 + Ed25519 + AES-GCM peer transport provider requiring no native binaries. */
internal sealed class DirectTcpFabricTransportProvider : IFabricPeerTransportProvider
{
    internal const string TicketPrefix = "fabric-direct-v1:";
    internal static readonly ConcurrentDictionary<string, (Guid Token, IReadOnlyList<IPEndPoint> Endpoints)> EndpointRegistry = new(StringComparer.Ordinal);

    public static DirectTcpFabricTransportProvider Instance { get; } = new();

    public bool IsAvailable => true;

    public Task<IFabricPeerEndpoint> BindAsync(
        byte[] secretKeySeed,
        IReadOnlyList<string> alpnProtocols,
        bool enableRelay = true,
        FabricPeerDiscoveryMode discovery = FabricPeerDiscoveryMode.All,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secretKeySeed);
        ArgumentNullException.ThrowIfNull(alpnProtocols);
        cancellationToken.ThrowIfCancellationRequested();

        var identity = FabricIdentity.FromSeed(secretKeySeed);
        var endpoint = new DirectTcpFabricEndpoint(identity, alpnProtocols);
        return Task.FromResult<IFabricPeerEndpoint>(endpoint);
    }
}

internal sealed class DirectTcpFabricEndpoint : IFabricPeerEndpoint
{
    private const int HandshakeMaxBytes = 64 * 1024;
    private readonly FabricIdentity _identity;
    private readonly HashSet<string> _allowedAlpns;
    private readonly TcpListener _listener;
    private readonly int _listenPort;
    private readonly Guid _registryToken = Guid.NewGuid();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Channel<(string Alpn, IFabricPeerConnection Connection)> _accepted = Channel.CreateUnbounded<(string, IFabricPeerConnection)>();
    private readonly Task _acceptLoop;
    private int _disposed;

    public DirectTcpFabricEndpoint(FabricIdentity identity, IReadOnlyList<string> alpnProtocols)
    {
        _identity = identity;
        _allowedAlpns = new HashSet<string>(alpnProtocols, StringComparer.Ordinal);
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        _listenPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        var advertised = DiscoverListenAddresses(_listenPort);
        ListenAddresses = advertised;
        LoopbackEndPoints = [new IPEndPoint(IPAddress.Loopback, _listenPort)];
        DirectTcpFabricTransportProvider.EndpointRegistry[_identity.EndpointId] = (_registryToken, LoopbackEndPoints);
        _acceptLoop = Task.Run(RunAcceptLoopAsync);
    }

    public byte[] PublicKeyBytes => _identity.PublicKeyBytes;
    public string EndpointId => _identity.EndpointId;
    public IReadOnlyList<string> ListenAddresses { get; }
    internal IReadOnlyList<IPEndPoint> LoopbackEndPoints { get; }

    public Task<string> GetTicketAsync(IReadOnlyList<string>? extraRelayUrls = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var addrs = new JsonArray([.. ListenAddresses.Select(addr => (JsonNode)JsonValue.Create(addr)!)]);
        var doc = new JsonObject
        {
            ["endpoint_id"] = EndpointId,
            ["addrs"] = addrs,
        };
        var encoded = FabricStateStore.Base64UrlEncode(Encoding.UTF8.GetBytes(doc.ToJsonString()));
        return Task.FromResult($"{DirectTcpFabricTransportProvider.TicketPrefix}{encoded}");
    }

    public async Task<IFabricPeerConnection> ConnectAsync(
        string targetEndpointIdOrTicket,
        string alpn,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(targetEndpointIdOrTicket))
            throw new ArgumentException("Target EndpointId or ticket is required.", nameof(targetEndpointIdOrTicket));
        if (string.IsNullOrWhiteSpace(alpn))
            throw new ArgumentException("ALPN is required.", nameof(alpn));

        var (expectedPeerId, candidateEndPoints) = ResolveTarget(targetEndpointIdOrTicket);
        if (candidateEndPoints.Count == 0)
            throw new IOException($"No reachable direct address is known for Fabric peer '{targetEndpointIdOrTicket}'.");

        var client = await ConnectFirstReachableAsync(candidateEndPoints, cancellationToken).ConfigureAwait(false);
        try
        {
            return await DirectTcpFabricHandshake.PerformClientHandshakeAsync(
                client,
                _identity,
                alpn,
                expectedPeerId,
                HandshakeMaxBytes,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<(string Alpn, IFabricPeerConnection Connection)?> AcceptAnyAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
        try
        {
            return await _accepted.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (_shutdownCts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (DirectTcpFabricTransportProvider.EndpointRegistry.TryGetValue(EndpointId, out var existing)
            && existing.Token == _registryToken)
        {
            DirectTcpFabricTransportProvider.EndpointRegistry.TryRemove(new KeyValuePair<string, (Guid, IReadOnlyList<IPEndPoint>)>(EndpointId, existing));
        }

        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        _accepted.Writer.TryComplete();
        try { await _acceptLoop.ConfigureAwait(false); }
        catch { }

        while (_accepted.Reader.TryRead(out var item))
            await item.Connection.DisposeAsync().ConfigureAwait(false);
        _shutdownCts.Dispose();
    }

    private async Task RunAcceptLoopAsync()
    {
        try
        {
            while (!_shutdownCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdownCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException) when (_shutdownCts.IsCancellationRequested)
                {
                    break;
                }

                _ = HandleInboundClientAsync(client);
            }
        }
        finally
        {
            _accepted.Writer.TryComplete();
        }
    }

    private async Task HandleInboundClientAsync(TcpClient client)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
            var (alpn, connection) = await DirectTcpFabricHandshake.PerformServerHandshakeAsync(
                client,
                _identity,
                _allowedAlpns,
                HandshakeMaxBytes,
                timeoutCts.Token).ConfigureAwait(false);

            if (!_accepted.Writer.TryWrite((alpn, connection)))
                await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
        }
    }

    private static (string? ExpectedPeerId, IReadOnlyList<IPEndPoint> EndPoints) ResolveTarget(string target)
    {
        if (target.StartsWith(DirectTcpFabricTransportProvider.TicketPrefix, StringComparison.Ordinal))
        {
            var encoded = target[DirectTcpFabricTransportProvider.TicketPrefix.Length..];
            JsonObject doc;
            try
            {
                var jsonBytes = FabricStateStore.Base64UrlDecode(encoded);
                doc = JsonNode.Parse(jsonBytes) as JsonObject
                    ?? throw new FormatException("Ticket payload is not a JSON object.");
            }
            catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
            {
                throw new ArgumentException("Malformed direct Fabric peer ticket.", nameof(target), ex);
            }

            var endpointId = doc["endpoint_id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(endpointId) || !FabricJson.IsHex(endpointId, Ed25519.PublicKeySize))
                throw new ArgumentException("Direct Fabric ticket omitted valid endpoint_id.", nameof(target));

            if (DirectTcpFabricTransportProvider.EndpointRegistry.TryGetValue(endpointId, out var inProcess))
                return (endpointId, inProcess.Endpoints);

            var list = new List<IPEndPoint>();
            if (doc["addrs"] is JsonArray addrs)
            {
                foreach (var node in addrs)
                {
                    if (node?.GetValue<string>() is { } raw && IPEndPoint.TryParse(raw, out var ep))
                        list.Add(ep);
                }
            }
            return (endpointId, list);
        }

        if (FabricJson.IsHex(target, Ed25519.PublicKeySize))
        {
            if (DirectTcpFabricTransportProvider.EndpointRegistry.TryGetValue(target, out var registered))
                return (target, registered.Endpoints);
            return (target, []);
        }

        if (IPEndPoint.TryParse(target, out var directEp))
            return (null, [directEp]);

        return (null, []);
    }

    private static async Task<TcpClient> ConnectFirstReachableAsync(IReadOnlyList<IPEndPoint> candidates, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            var client = new TcpClient(candidate.AddressFamily) { NoDelay = true };
            try
            {
                using var attemptCts = candidates.Count > 1
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : null;
                attemptCts?.CancelAfter(TimeSpan.FromSeconds(5));
                await client.ConnectAsync(candidate.Address, candidate.Port, attemptCts?.Token ?? cancellationToken).ConfigureAwait(false);
                return client;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                client.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                client.Dispose();
            }
        }
        throw new IOException("Unable to connect to direct Fabric peer endpoint.", lastError);
    }

    private static IReadOnlyList<string> DiscoverListenAddresses(int port)
    {
        var result = new List<string>();
        try
        {
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up || iface.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address))
                        continue;
                    var formatted = new IPEndPoint(unicast.Address, port).ToString();
                    if (!result.Contains(formatted, StringComparer.Ordinal))
                        result.Add(formatted);
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Keep loopback fallback even when network interface enumeration is unavailable.
        }

        var loopback = new IPEndPoint(IPAddress.Loopback, port).ToString();
        if (!result.Contains(loopback, StringComparer.Ordinal))
            result.Add(loopback);
        return result;
    }
}

internal static class DirectTcpFabricHandshake
{
    private static readonly byte[] MagicBytes = "fabric-direct-v1-hello"u8.ToArray();
    private static readonly byte[] TranscriptDomain = "fabric-direct-v1-hs"u8.ToArray();
    private const int NonceSize = 32;

    public static async Task<IFabricPeerConnection> PerformClientHandshakeAsync(
        TcpClient tcpClient,
        FabricIdentity localIdentity,
        string alpn,
        string? expectedServerId,
        int maxHandshakeBytes,
        CancellationToken cancellationToken)
    {
        tcpClient.NoDelay = true;
        var stream = tcpClient.GetStream();
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var clientNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var clientEcdhPub = ecdh.PublicKey.ExportSubjectPublicKeyInfo();

        await WriteMessageAsync(stream, BuildClientHello(alpn, localIdentity.PublicKeyBytes, clientNonce, clientEcdhPub), cancellationToken).ConfigureAwait(false);
        var serverHello = await ReadMessageAsync(stream, maxHandshakeBytes, cancellationToken).ConfigureAwait(false);
        var (serverPubBytes, serverNonce, serverEcdhPub, serverSig) = ParseServerHello(serverHello);
        var remoteEndpointId = Convert.ToHexStringLower(serverPubBytes);

        if (expectedServerId is not null && !string.Equals(remoteEndpointId, expectedServerId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Remote direct peer EndpointId did not match expected identity.");

        var serverDigest = BuildTranscriptDigest(alpn, "server", clientNonce, serverNonce, clientEcdhPub, serverEcdhPub, localIdentity.PublicKeyBytes, serverPubBytes);
        if (!FabricIdentity.Verify(serverPubBytes, serverDigest, serverSig))
            throw new UnauthorizedAccessException("Direct Fabric peer server signature failed verification.");

        var clientDigest = BuildTranscriptDigest(alpn, "client", clientNonce, serverNonce, clientEcdhPub, serverEcdhPub, localIdentity.PublicKeyBytes, serverPubBytes);
        var clientSig = localIdentity.Sign(clientDigest);
        await WriteMessageAsync(stream, clientSig, cancellationToken).ConfigureAwait(false);

        var (txKey, rxKey) = DeriveSessionKeys(ecdh, serverEcdhPub, clientNonce, serverNonce, alpn, isClient: true);
        return new DirectTcpFabricConnection(tcpClient, stream, remoteEndpointId, isClient: true, txKey, rxKey);
    }

    public static async Task<(string Alpn, IFabricPeerConnection Connection)> PerformServerHandshakeAsync(
        TcpClient tcpClient,
        FabricIdentity localIdentity,
        HashSet<string> allowedAlpns,
        int maxHandshakeBytes,
        CancellationToken cancellationToken)
    {
        tcpClient.NoDelay = true;
        var stream = tcpClient.GetStream();
        var clientHello = await ReadMessageAsync(stream, maxHandshakeBytes, cancellationToken).ConfigureAwait(false);
        var (alpn, clientPubBytes, clientNonce, clientEcdhPub) = ParseClientHello(clientHello);
        if (!allowedAlpns.Contains(alpn))
            throw new UnauthorizedAccessException($"Unsupported Fabric ALPN '{alpn}'.");

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var serverNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var serverEcdhPub = ecdh.PublicKey.ExportSubjectPublicKeyInfo();

        var serverDigest = BuildTranscriptDigest(alpn, "server", clientNonce, serverNonce, clientEcdhPub, serverEcdhPub, clientPubBytes, localIdentity.PublicKeyBytes);
        var serverSig = localIdentity.Sign(serverDigest);
        await WriteMessageAsync(stream, BuildServerHello(localIdentity.PublicKeyBytes, serverNonce, serverEcdhPub, serverSig), cancellationToken).ConfigureAwait(false);

        var clientSig = await ReadMessageAsync(stream, maxHandshakeBytes, cancellationToken).ConfigureAwait(false);
        if (clientSig.Length != Ed25519.SignatureSize)
            throw new UnauthorizedAccessException("Invalid client signature length during direct Fabric handshake.");

        var clientDigest = BuildTranscriptDigest(alpn, "client", clientNonce, serverNonce, clientEcdhPub, serverEcdhPub, clientPubBytes, localIdentity.PublicKeyBytes);
        if (!FabricIdentity.Verify(clientPubBytes, clientDigest, clientSig))
            throw new UnauthorizedAccessException("Direct Fabric peer client signature failed verification.");

        var (txKey, rxKey) = DeriveSessionKeys(ecdh, clientEcdhPub, clientNonce, serverNonce, alpn, isClient: false);
        var remoteEndpointId = Convert.ToHexStringLower(clientPubBytes);
        var connection = new DirectTcpFabricConnection(tcpClient, stream, remoteEndpointId, isClient: false, txKey, rxKey);
        return (alpn, connection);
    }

    private static (byte[] TxKey, byte[] RxKey) DeriveSessionKeys(
        ECDiffieHellman localEcdh,
        byte[] remoteSpki,
        byte[] clientNonce,
        byte[] serverNonce,
        string alpn,
        bool isClient)
    {
        using var remoteEcdh = ECDiffieHellman.Create();
        remoteEcdh.ImportSubjectPublicKeyInfo(remoteSpki, out _);
        var sharedSecret = localEcdh.DeriveRawSecretAgreement(remoteEcdh.PublicKey);
        var salt = new byte[clientNonce.Length + serverNonce.Length];
        clientNonce.CopyTo(salt, 0);
        serverNonce.CopyTo(salt, clientNonce.Length);

        var c2s = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"fabric-direct-v1-c2s:{alpn}"));
        var s2c = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"fabric-direct-v1-s2c:{alpn}"));
        CryptographicOperations.ZeroMemory(sharedSecret);
        return isClient ? (c2s, s2c) : (s2c, c2s);
    }

    private static byte[] BuildTranscriptDigest(
        string alpn,
        string role,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientEcdhPub,
        ReadOnlySpan<byte> serverEcdhPub,
        ReadOnlySpan<byte> clientPub,
        ReadOnlySpan<byte> serverPub)
    {
        using var buffer = new MemoryStream();
        WriteChunk(buffer, TranscriptDomain);
        WriteChunk(buffer, Encoding.UTF8.GetBytes(role));
        WriteChunk(buffer, Encoding.UTF8.GetBytes(alpn));
        WriteChunk(buffer, clientNonce);
        WriteChunk(buffer, serverNonce);
        WriteChunk(buffer, clientEcdhPub);
        WriteChunk(buffer, serverEcdhPub);
        WriteChunk(buffer, clientPub);
        WriteChunk(buffer, serverPub);
        return SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private static byte[] BuildClientHello(string alpn, byte[] clientPub, byte[] clientNonce, byte[] clientEcdhPub)
    {
        using var buffer = new MemoryStream();
        WriteChunk(buffer, MagicBytes);
        WriteChunk(buffer, Encoding.UTF8.GetBytes(alpn));
        buffer.Write(clientPub);
        buffer.Write(clientNonce);
        WriteChunk(buffer, clientEcdhPub);
        return buffer.ToArray();
    }

    private static (string Alpn, byte[] ClientPub, byte[] ClientNonce, byte[] ClientEcdhPub) ParseClientHello(byte[] payload)
    {
        var span = payload.AsSpan();
        var offset = 0;
        var magic = ReadChunk(span, ref offset);
        if (!magic.SequenceEqual(MagicBytes))
            throw new InvalidDataException("Invalid direct Fabric handshake greeting.");
        var alpn = Encoding.UTF8.GetString(ReadChunk(span, ref offset));
        var clientPub = ReadFixed(span, ref offset, Ed25519.PublicKeySize).ToArray();
        var clientNonce = ReadFixed(span, ref offset, NonceSize).ToArray();
        var clientEcdhPub = ReadChunk(span, ref offset).ToArray();
        if (offset != span.Length)
            throw new InvalidDataException("Trailing bytes in direct Fabric ClientHello.");
        return (alpn, clientPub, clientNonce, clientEcdhPub);
    }

    private static byte[] BuildServerHello(byte[] serverPub, byte[] serverNonce, byte[] serverEcdhPub, byte[] serverSig)
    {
        using var buffer = new MemoryStream();
        buffer.Write(serverPub);
        buffer.Write(serverNonce);
        WriteChunk(buffer, serverEcdhPub);
        buffer.Write(serverSig);
        return buffer.ToArray();
    }

    private static (byte[] ServerPub, byte[] ServerNonce, byte[] ServerEcdhPub, byte[] ServerSig) ParseServerHello(byte[] payload)
    {
        var span = payload.AsSpan();
        var offset = 0;
        var serverPub = ReadFixed(span, ref offset, Ed25519.PublicKeySize).ToArray();
        var serverNonce = ReadFixed(span, ref offset, NonceSize).ToArray();
        var serverEcdhPub = ReadChunk(span, ref offset).ToArray();
        var serverSig = ReadFixed(span, ref offset, Ed25519.SignatureSize).ToArray();
        if (offset != span.Length)
            throw new InvalidDataException("Trailing bytes in direct Fabric ServerHello.");
        return (serverPub, serverNonce, serverEcdhPub, serverSig);
    }

    private static async Task WriteMessageAsync(NetworkStream stream, byte[] payload, CancellationToken cancellationToken)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, payload.Length);
        await stream.WriteAsync(len, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadMessageAsync(NetworkStream stream, int maxBytes, CancellationToken cancellationToken)
    {
        var lenBuf = new byte[4];
        await stream.ReadExactlyAsync(lenBuf, cancellationToken).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32BigEndian(lenBuf);
        if (len <= 0 || len > maxBytes)
            throw new InvalidDataException($"Direct Fabric handshake frame length {len} exceeds limit {maxBytes}.");
        var payload = new byte[len];
        await stream.ReadExactlyAsync(payload, cancellationToken).ConfigureAwait(false);
        return payload;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        stream.Write(len);
        stream.Write(data);
    }

    private static ReadOnlySpan<byte> ReadChunk(ReadOnlySpan<byte> data, ref int offset)
    {
        if (offset + 4 > data.Length)
            throw new InvalidDataException("Truncated handshake chunk length.");
        var len = BinaryPrimitives.ReadInt32BigEndian(data.Slice(offset, 4));
        offset += 4;
        if (len < 0 || offset + len > data.Length)
            throw new InvalidDataException("Truncated handshake chunk payload.");
        var slice = data.Slice(offset, len);
        offset += len;
        return slice;
    }

    private static ReadOnlySpan<byte> ReadFixed(ReadOnlySpan<byte> data, ref int offset, int length)
    {
        if (offset + length > data.Length)
            throw new InvalidDataException("Truncated fixed handshake field.");
        var slice = data.Slice(offset, length);
        offset += length;
        return slice;
    }
}

internal sealed class DirectTcpFabricConnection : IFabricPeerConnection
{
    private const byte FrameOpenStream = 1;
    private const byte FrameData = 2;
    private const byte FrameFin = 3;
    private const byte FrameReset = 4;
    private const int TagBytes = 16;
    private const int NonceBytes = 12;
    private const int MaxEncryptedFrameBytes = 1024 * 1024;
    private static readonly byte[] ClientToServerNoncePrefix = [0x43, 0x32, 0x53, 0x31];
    private static readonly byte[] ServerToClientNoncePrefix = [0x53, 0x32, 0x43, 0x31];

    private readonly TcpClient _tcpClient;
    private readonly NetworkStream _tcpStream;
    private readonly AesGcm _txCipher;
    private readonly AesGcm _rxCipher;
    private readonly byte[] _txNoncePrefix;
    private readonly byte[] _rxNoncePrefix;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<uint, DirectTcpFabricStream> _streams = new();
    private readonly Channel<FabricPeerStream> _incomingStreams = Channel.CreateUnbounded<FabricPeerStream>();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readerLoop;

    private long _nextOutboundStreamId;
    private ulong _txSequence;
    private ulong _rxExpectedSequence;
    private int _closed;
    private int _disposed;

    public DirectTcpFabricConnection(
        TcpClient tcpClient,
        NetworkStream tcpStream,
        string remoteEndpointId,
        bool isClient,
        byte[] txKey,
        byte[] rxKey)
    {
        _tcpClient = tcpClient;
        _tcpStream = tcpStream;
        RemoteEndpointId = remoteEndpointId;
        _nextOutboundStreamId = isClient ? -1 : 0;
        _txCipher = new AesGcm(txKey, TagBytes);
        _rxCipher = new AesGcm(rxKey, TagBytes);
        _txNoncePrefix = isClient ? ClientToServerNoncePrefix : ServerToClientNoncePrefix;
        _rxNoncePrefix = isClient ? ServerToClientNoncePrefix : ClientToServerNoncePrefix;
        CryptographicOperations.ZeroMemory(txKey);
        CryptographicOperations.ZeroMemory(rxKey);
        _readerLoop = Task.Run(RunReaderLoopAsync);
    }

    public string RemoteEndpointId { get; }
    internal bool IsClosed => Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0;
    public bool IsValid => !IsClosed && _tcpClient.Connected;

    public async Task<FabricPeerStream> OpenBiAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (IsClosed)
            throw new IOException("Direct Fabric peer connection is closed.");

        var streamId = (uint)Interlocked.Add(ref _nextOutboundStreamId, 2);
        var stream = new DirectTcpFabricStream(this, streamId);
        if (!_streams.TryAdd(streamId, stream))
            throw new InvalidOperationException($"Duplicate outbound stream identifier {streamId}.");

        if (IsClosed)
        {
            _streams.TryRemove(streamId, out _);
            stream.MarkConnectionClosed();
            throw new IOException("Direct Fabric peer connection is closed.");
        }

        try
        {
            await SendFrameAsync(streamId, FrameOpenStream, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            _streams.TryRemove(streamId, out _);
            stream.MarkConnectionClosed();
            throw;
        }
    }

    public async Task<FabricPeerStream?> AcceptBiAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        try
        {
            return await _incomingStreams.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            return null;
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested || IsClosed)
        {
            return null;
        }
    }

    internal async Task SendFrameAsync(uint streamId, byte frameType, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Volatile.Read(ref _closed) != 0)
                throw new IOException("Direct Fabric peer connection is closed.");
            var seq = _txSequence++;
            var plaintextLen = 9 + payload.Length;
            var record = new byte[4 + 8 + TagBytes + plaintextLen];
            var plaintext = new byte[plaintextLen];

            BinaryPrimitives.WriteUInt32BigEndian(plaintext.AsSpan(0, 4), streamId);
            plaintext[4] = frameType;
            BinaryPrimitives.WriteInt32BigEndian(plaintext.AsSpan(5, 4), payload.Length);
            if (!payload.IsEmpty)
                payload.Span.CopyTo(plaintext.AsSpan(9));

            Span<byte> nonce = stackalloc byte[NonceBytes];
            _txNoncePrefix.CopyTo(nonce);
            BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], seq);

            var seqSlice = record.AsSpan(4, 8);
            BinaryPrimitives.WriteUInt64BigEndian(seqSlice, seq);
            var tagSlice = record.AsSpan(12, TagBytes);
            var cipherSlice = record.AsSpan(12 + TagBytes, plaintextLen);
            _txCipher.Encrypt(nonce, plaintext, cipherSlice, tagSlice, seqSlice);

            BinaryPrimitives.WriteInt32BigEndian(record.AsSpan(0, 4), 8 + TagBytes + plaintextLen);
            try
            {
                await _tcpStream.WriteAsync(record, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                MarkClosed();
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    internal async Task TrySendFinAsync(uint streamId)
    {
        if (IsClosed)
            return;
        try
        {
            await SendFrameAsync(streamId, FrameFin, ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore transport shutdown races while sending best-effort half-close.
        }
    }

    internal void ReleaseStream(uint streamId) => _streams.TryRemove(streamId, out _);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Interlocked.Exchange(ref _closed, 1);
        await _cts.CancelAsync().ConfigureAwait(false);
        _tcpClient.Dispose();

        try { await _readerLoop.ConfigureAwait(false); }
        catch { }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _txCipher.Dispose();
            _rxCipher.Dispose();
        }
        finally
        {
            _writeLock.Release();
            _writeLock.Dispose();
        }

        MarkClosed();
        _streams.Clear();

        while (_incomingStreams.Reader.TryRead(out var orphaned))
            await orphaned.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private void MarkClosed()
    {
        Interlocked.Exchange(ref _closed, 1);
        _incomingStreams.Writer.TryComplete();
        foreach (var entry in _streams.Values)
            entry.MarkConnectionClosed();
        try { _tcpClient.Dispose(); } catch { }
    }

    private async Task RunReaderLoopAsync()
    {
        var header = new byte[4];
        var nonce = new byte[NonceBytes];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _tcpStream.ReadExactlyAsync(header, _cts.Token).ConfigureAwait(false);
                var frameLen = BinaryPrimitives.ReadInt32BigEndian(header);
                if (frameLen < 8 + TagBytes + 9 || frameLen > MaxEncryptedFrameBytes)
                    throw new InvalidDataException($"Direct Fabric encrypted frame size {frameLen} is out of bounds.");

                var body = new byte[frameLen];
                await _tcpStream.ReadExactlyAsync(body, _cts.Token).ConfigureAwait(false);

                var seqSlice = body.AsSpan(0, 8);
                var seq = BinaryPrimitives.ReadUInt64BigEndian(seqSlice);
                if (seq != _rxExpectedSequence++)
                    throw new UnauthorizedAccessException("Direct Fabric frame sequence mismatch.");

                _rxNoncePrefix.CopyTo(nonce, 0);
                seqSlice.CopyTo(nonce.AsSpan(4));

                var plaintextLen = frameLen - 8 - TagBytes;
                var plaintext = new byte[plaintextLen];
                _rxCipher.Decrypt(nonce, body.AsSpan(8 + TagBytes, plaintextLen), body.AsSpan(8, TagBytes), plaintext, seqSlice);

                var streamId = BinaryPrimitives.ReadUInt32BigEndian(plaintext.AsSpan(0, 4));
                var frameType = plaintext[4];
                var payloadLen = BinaryPrimitives.ReadInt32BigEndian(plaintext.AsSpan(5, 4));
                if (payloadLen < 0 || 9 + payloadLen != plaintextLen)
                    throw new InvalidDataException("Malformed inner Fabric stream frame.");

                DispatchFrame(streamId, frameType, plaintext.AsSpan(9, payloadLen));
            }
        }
        catch
        {
            // Reader termination is finalized cleanly below.
        }
        finally
        {
            MarkClosed();
        }
    }

    private void DispatchFrame(uint streamId, byte frameType, ReadOnlySpan<byte> payload)
    {
        switch (frameType)
        {
            case FrameOpenStream:
                var opened = new DirectTcpFabricStream(this, streamId);
                if (_streams.TryAdd(streamId, opened) && !_incomingStreams.Writer.TryWrite(opened))
                {
                    _streams.TryRemove(streamId, out _);
                    opened.MarkConnectionClosed();
                }
                break;

            case FrameData:
                if (_streams.TryGetValue(streamId, out var target) && payload.Length > 0)
                    target.EnqueueInbound(payload.ToArray());
                break;

            case FrameFin:
                if (_streams.TryGetValue(streamId, out var finished))
                    finished.MarkInboundFinished();
                break;

            case FrameReset:
                if (_streams.TryRemove(streamId, out var reset))
                    reset.MarkInboundReset(new IOException("Remote peer reset direct Fabric stream."));
                break;

            default:
                throw new InvalidDataException($"Unknown direct Fabric frame type {frameType}.");
        }
    }
}

internal sealed class DirectTcpFabricStream(DirectTcpFabricConnection connection, uint streamId) : FabricPeerStream
{
    private const byte FrameData = 2;
    private const int MaxChunkBytes = 64 * 1024;

    private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
    private byte[]? _currentChunk;
    private int _currentOffset;
    private int _localFinSent;
    private int _disposed;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async Task FinishSendAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _localFinSent, 1) == 0)
            await connection.TrySendFinAsync(streamId).ConfigureAwait(false);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Volatile.Read(ref _localFinSent) != 0)
            throw new InvalidOperationException("Cannot write to a Fabric stream after FinishSendAsync.");

        var offset = 0;
        while (offset < buffer.Length)
        {
            var chunkLen = Math.Min(MaxChunkBytes, buffer.Length - offset);
            await connection.SendFrameAsync(streamId, FrameData, buffer.Slice(offset, chunkLen), cancellationToken).ConfigureAwait(false);
            offset += chunkLen;
        }
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (buffer.IsEmpty)
            return 0;

        while (true)
        {
            if (_currentChunk is not null && _currentOffset < _currentChunk.Length)
            {
                var available = _currentChunk.Length - _currentOffset;
                var toCopy = Math.Min(available, buffer.Length);
                _currentChunk.AsSpan(_currentOffset, toCopy).CopyTo(buffer.Span);
                _currentOffset += toCopy;
                if (_currentOffset >= _currentChunk.Length)
                {
                    _currentChunk = null;
                    _currentOffset = 0;
                }
                return toCopy;
            }

            if (!_inbound.Reader.TryPeek(out _) && connection.IsClosed)
                return 0;

            if (!await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                return 0;

            while (_inbound.Reader.TryRead(out var chunk))
            {
                if (chunk.Length == 0)
                    continue;
                _currentChunk = chunk;
                _currentOffset = 0;
                break;
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Flush() { }

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (Interlocked.Exchange(ref _localFinSent, 1) == 0)
            await connection.TrySendFinAsync(streamId).ConfigureAwait(false);
        connection.ReleaseStream(streamId);
        _inbound.Writer.TryComplete();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            if (Interlocked.Exchange(ref _localFinSent, 1) == 0)
                connection.TrySendFinAsync(streamId).GetAwaiter().GetResult();
            connection.ReleaseStream(streamId);
            _inbound.Writer.TryComplete();
        }
        base.Dispose(disposing);
    }

    internal void EnqueueInbound(byte[] data) => _inbound.Writer.TryWrite(data);

    internal void MarkInboundFinished() => _inbound.Writer.TryComplete();

    internal void MarkInboundReset(Exception error) => _inbound.Writer.TryComplete(error);

    internal void MarkConnectionClosed() => _inbound.Writer.TryComplete();
}
