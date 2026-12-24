using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Microsoft.Extensions.Caching.Memory;

namespace Dsh.Host;

/**
 * Opt-in LAN multicast beacon broadcaster and listener for discovering HostShare-capable peer hosts on the same subnet.
 * Announces only identity and endpoint summaries; actual session or agent trust always requires explicit HostShare pairing.
 */
internal sealed class LanPeerDiscovery : IDisposable
{
    public static readonly IPAddress MulticastGroup = IPAddress.Parse("239.255.77.81");
    private const int MaxCachedPeers = 128;
    private static readonly TimeSpan PeerTtl = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BroadcastInterval = TimeSpan.FromSeconds(5);

    private readonly MemoryCache _peers = new(new MemoryCacheOptions { SizeLimit = MaxCachedPeers });
    private readonly Lock _gate = new();
    private readonly HashSet<string> _knownKeys = new(StringComparer.Ordinal);
    private readonly string _selfNodeId;
    private readonly Func<(string NodeId, string DisplayName, string Endpoint, int Port, string CapabilitiesDigest)> _announcementProvider;
    private readonly int _port;
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private Task? _listenTask;
    private Task? _broadcastTask;
    private bool _disposed;

    public LanPeerDiscovery(
        string selfNodeId,
        int port,
        Func<(string NodeId, string DisplayName, string Endpoint, int Port, string CapabilitiesDigest)> announcementProvider)
    {
        _selfNodeId = selfNodeId;
        _port = port > 0 ? port : MeshSettings.DefaultLanDiscoveryPort;
        _announcementProvider = announcementProvider;
    }

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _cts is not null && !_disposed;
        }
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _cts is not null)
                return;
            _cts = new CancellationTokenSource();
            var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
            udp.JoinMulticastGroup(MulticastGroup);
            _udp = udp;
            var token = _cts.Token;
            _listenTask = Task.Run(() => ListenLoopAsync(udp, token), CancellationToken.None);
            _broadcastTask = Task.Run(() => BroadcastLoopAsync(udp, token), CancellationToken.None);
        }
    }

    /** Parses and stores a received multicast beacon packet; exposed cleanly for deterministic tests. */
    public bool IngestPacket(ReadOnlySpan<byte> payload, string? fallbackAddress = null)
    {
        LanPeerBeacon? beacon;
        try
        {
            beacon = JsonSerializer.Deserialize(payload, DshCoreJsonContext.Default.LanPeerBeacon);
        }
        catch (JsonException)
        {
            return false;
        }
        if (beacon is null || string.IsNullOrWhiteSpace(beacon.NodeId))
            return false;
        if (string.Equals(beacon.NodeId, _selfNodeId, StringComparison.Ordinal))
            return false;
        var endpoint = string.IsNullOrWhiteSpace(beacon.Endpoint) && !string.IsNullOrWhiteSpace(fallbackAddress)
            ? $"{fallbackAddress}:{beacon.Port}"
            : beacon.Endpoint;
        var stamped = beacon with
        {
            Endpoint = endpoint,
            SeenAt = beacon.SeenAt > 0 ? beacon.SeenAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        var options = new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = PeerTtl,
        };
        lock (_gate)
        {
            if (_disposed)
                return false;
            _knownKeys.Add(stamped.NodeId);
            _peers.Set(stamped.NodeId, stamped, options);
        }
        return true;
    }

    public byte[] BuildAnnouncementPacket()
    {
        var (nodeId, displayName, endpoint, port, digest) = _announcementProvider();
        var beacon = new LanPeerBeacon(
            nodeId,
            displayName,
            endpoint,
            port,
            digest,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return JsonSerializer.SerializeToUtf8Bytes(beacon, DshCoreJsonContext.Default.LanPeerBeacon);
    }

    public IReadOnlyList<LanPeerBeacon> ListBeacons()
    {
        lock (_gate)
        {
            if (_disposed)
                return [];
            var result = new List<LanPeerBeacon>();
            var stale = new List<string>();
            foreach (var key in _knownKeys)
            {
                if (_peers.TryGetValue(key, out LanPeerBeacon? entry) && entry is not null)
                    result.Add(entry);
                else
                    stale.Add(key);
            }
            foreach (var key in stale)
                _knownKeys.Remove(key);
            return [.. result.OrderByDescending(item => item.SeenAt).ThenBy(item => item.NodeId, StringComparer.Ordinal)];
        }
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(token).ConfigureAwait(false);
                IngestPacket(received.Buffer, received.RemoteEndPoint.Address.ToString());
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
            }
        }
    }

    private async Task BroadcastLoopAsync(UdpClient udp, CancellationToken token)
    {
        var target = new IPEndPoint(MulticastGroup, _port);
        while (!token.IsCancellationRequested)
        {
            try
            {
                var packet = BuildAnnouncementPacket();
                await udp.SendAsync(packet, target, token).ConfigureAwait(false);
                await Task.Delay(BroadcastInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                await Task.Delay(BroadcastInterval, token).ConfigureAwait(false);
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? cts;
        UdpClient? udp;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            cts = _cts;
            udp = _udp;
            _cts = null;
            _udp = null;
            _knownKeys.Clear();
        }
        cts?.Cancel();
        try { udp?.DropMulticastGroup(MulticastGroup); } catch (SocketException) { } catch (ObjectDisposedException) { }
        udp?.Dispose();
        cts?.Dispose();
        _peers.Dispose();
    }
}
