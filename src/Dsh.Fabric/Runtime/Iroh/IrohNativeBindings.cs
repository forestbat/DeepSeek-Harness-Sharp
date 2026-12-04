using System.Runtime.InteropServices;
using System.Text;

namespace Dsh.Fabric.Runtime.Iroh;

internal enum IrohEndpointResult : byte
{
    Ok = 0,
    BindError = 1,
    AcceptFailed = 2,
    AcceptUniFailed = 3,
    AcceptBiFailed = 4,
    ConnectUniError = 5,
    ConnectBiError = 6,
    ConnectError = 7,
    AddrError = 8,
    SendError = 9,
    ReadError = 10,
    Timeout = 11,
    CloseError = 12,
    IncomingError = 13,
    ConnectionTypeError = 14,
}

internal enum IrohAddrResult : byte
{
    Ok = 0,
    InvalidUrl = 1,
    InvalidSocketAddr = 2,
    InvalidEndpointAddr = 3,
}

internal enum IrohKeyResult : byte
{
    Ok = 0,
    InvalidPublicKey = 1,
    InvalidSecretKey = 2,
}

internal enum IrohRelayMode : byte
{
    Disabled = 0,
    Default = 1,
}

internal enum IrohDiscoveryConfig : byte
{
    None = 0,
    Dns = 1,
    Mdns = 2,
    All = 3,
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IrohPublicKey
{
    public fixed byte Key[32];

    public readonly byte[] ToArray()
    {
        var copy = new byte[32];
        fixed (byte* ptr = Key)
            new ReadOnlySpan<byte>(ptr, 32).CopyTo(copy);
        return copy;
    }

    public static IrohPublicKey FromBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != 32)
            throw new ArgumentException("Iroh public keys require 32 bytes.", nameof(bytes));
        var value = new IrohPublicKey();
        bytes.CopyTo(new Span<byte>(value.Key, 32));
        return value;
    }
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IrohVecUint8
{
    public byte* Ptr;
    public nuint Len;
    public nuint Cap;
}

[StructLayout(LayoutKind.Sequential)]
internal struct IrohVecPtr
{
    public nint Ptr;
    public nuint Len;
    public nuint Cap;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IrohSliceRefUint8
{
    public byte* Ptr;
    public nuint Len;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct IrohSliceMutUint8
{
    public byte* Ptr;
    public nuint Len;
}

[StructLayout(LayoutKind.Sequential)]
internal struct IrohEndpointAddr
{
    public IrohPublicKey Id;
    public IrohVecPtr RelayUrls;
    public IrohVecPtr IpAddrs;
}

[StructLayout(LayoutKind.Sequential)]
internal struct IrohEndpointConfig
{
    public IrohRelayMode RelayMode;
    public IrohDiscoveryConfig DiscoveryCfg;
    public IrohVecPtr AlpnProtocols;
    public nint SecretKey;
}

/** Function-pointer bindings to `n0-computer/iroh-c-ffi` with safe synchronous wrappers for callers. */
internal sealed unsafe class IrohNativeBindings
{
    private readonly delegate* unmanaged[Cdecl]<byte*, void> _rustFreeString;
    private readonly delegate* unmanaged[Cdecl]<IrohVecUint8, void> _rustBufferFree;

    private readonly delegate* unmanaged[Cdecl]<nint> _secretKeyDefault;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _secretKeyFree;
    private readonly delegate* unmanaged[Cdecl]<byte*, nint*, IrohKeyResult> _secretKeyFromBase32;
    private readonly delegate* unmanaged[Cdecl]<nint, IrohPublicKey> _secretKeyPublic;

    private readonly delegate* unmanaged[Cdecl]<nint> _endpointDefault;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointConfig*, nint, nint, nint*, IrohEndpointResult> _endpointBind;
    private readonly delegate* unmanaged[Cdecl]<nint*, ulong, IrohEndpointResult> _endpointOnline;
    private readonly delegate* unmanaged[Cdecl]<nint*, IrohEndpointAddr*, IrohEndpointResult> _endpointAddr;
    private readonly delegate* unmanaged[Cdecl]<nint*, IrohVecUint8*, nint*, IrohEndpointResult> _endpointAcceptAny;
    private readonly delegate* unmanaged[Cdecl]<nint*, IrohSliceRefUint8, IrohEndpointAddr, nint*, IrohEndpointResult> _endpointConnect;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _endpointClose;
    private readonly delegate* unmanaged[Cdecl]<nint*, void> _endpointShutdown;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _endpointFree;

    private readonly delegate* unmanaged[Cdecl]<IrohEndpointConfig> _endpointConfigDefault;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointConfig*, IrohSliceRefUint8, void> _endpointConfigAddAlpn;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointConfig*, nint, void> _endpointConfigAddSecretKey;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointConfig, void> _endpointConfigFree;

    private readonly delegate* unmanaged[Cdecl]<IrohEndpointAddr> _endpointAddrDefault;
    private readonly delegate* unmanaged[Cdecl]<byte*, IrohEndpointAddr*, IrohAddrResult> _endpointAddrFromString;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointAddr*, byte*> _endpointAddrAsStr;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointAddr*, nint, void> _endpointAddrAddRelayUrl;
    private readonly delegate* unmanaged[Cdecl]<IrohEndpointAddr, void> _endpointAddrFree;
    private readonly delegate* unmanaged[Cdecl]<byte*, nint*, IrohAddrResult> _urlFromString;

    private readonly delegate* unmanaged[Cdecl]<nint> _connectionDefault;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _connectionFree;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _connectionClose;
    private readonly delegate* unmanaged[Cdecl]<nint*, IrohPublicKey*, IrohEndpointResult> _connectionRemoteId;
    private readonly delegate* unmanaged[Cdecl]<nint*, nint*, nint*, IrohEndpointResult> _connectionOpenBi;
    private readonly delegate* unmanaged[Cdecl]<nint*, nint*, nint*, IrohEndpointResult> _connectionAcceptBi;

    private readonly delegate* unmanaged[Cdecl]<nint> _sendStreamDefault;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _sendStreamFree;
    private readonly delegate* unmanaged[Cdecl]<nint*, IrohSliceRefUint8, IrohEndpointResult> _sendStreamWrite;
    private readonly delegate* unmanaged[Cdecl]<nint, IrohEndpointResult> _sendStreamFinish;

    private readonly delegate* unmanaged[Cdecl]<nint> _recvStreamDefault;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _recvStreamFree;
    private readonly delegate* unmanaged[Cdecl]<nint*, IrohSliceMutUint8, ulong, long> _recvStreamReadTimeout;

    private IrohNativeBindings(nint handle)
    {
        _rustFreeString = (delegate* unmanaged[Cdecl]<byte*, void>)Export(handle, "rust_free_string");
        _rustBufferFree = (delegate* unmanaged[Cdecl]<IrohVecUint8, void>)Export(handle, "rust_buffer_free");

        _secretKeyDefault = (delegate* unmanaged[Cdecl]<nint>)Export(handle, "secret_key_default");
        _secretKeyFree = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "secret_key_free");
        _secretKeyFromBase32 = (delegate* unmanaged[Cdecl]<byte*, nint*, IrohKeyResult>)Export(handle, "secret_key_from_base32");
        _secretKeyPublic = (delegate* unmanaged[Cdecl]<nint, IrohPublicKey>)Export(handle, "secret_key_public");

        _endpointDefault = (delegate* unmanaged[Cdecl]<nint>)Export(handle, "endpoint_default");
        _endpointBind = (delegate* unmanaged[Cdecl]<IrohEndpointConfig*, nint, nint, nint*, IrohEndpointResult>)Export(handle, "endpoint_bind");
        _endpointOnline = (delegate* unmanaged[Cdecl]<nint*, ulong, IrohEndpointResult>)Export(handle, "endpoint_online");
        _endpointAddr = (delegate* unmanaged[Cdecl]<nint*, IrohEndpointAddr*, IrohEndpointResult>)Export(handle, "endpoint_addr");
        _endpointAcceptAny = (delegate* unmanaged[Cdecl]<nint*, IrohVecUint8*, nint*, IrohEndpointResult>)Export(handle, "endpoint_accept_any");
        _endpointConnect = (delegate* unmanaged[Cdecl]<nint*, IrohSliceRefUint8, IrohEndpointAddr, nint*, IrohEndpointResult>)Export(handle, "endpoint_connect");
        _endpointClose = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "endpoint_close");
        _endpointShutdown = (delegate* unmanaged[Cdecl]<nint*, void>)Export(handle, "endpoint_shutdown");
        _endpointFree = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "endpoint_free");

        _endpointConfigDefault = (delegate* unmanaged[Cdecl]<IrohEndpointConfig>)Export(handle, "endpoint_config_default");
        _endpointConfigAddAlpn = (delegate* unmanaged[Cdecl]<IrohEndpointConfig*, IrohSliceRefUint8, void>)Export(handle, "endpoint_config_add_alpn");
        _endpointConfigAddSecretKey = (delegate* unmanaged[Cdecl]<IrohEndpointConfig*, nint, void>)Export(handle, "endpoint_config_add_secret_key");
        _endpointConfigFree = (delegate* unmanaged[Cdecl]<IrohEndpointConfig, void>)Export(handle, "endpoint_config_free");

        _endpointAddrDefault = (delegate* unmanaged[Cdecl]<IrohEndpointAddr>)Export(handle, "endpoint_addr_default");
        _endpointAddrFromString = (delegate* unmanaged[Cdecl]<byte*, IrohEndpointAddr*, IrohAddrResult>)Export(handle, "endpoint_addr_from_string");
        _endpointAddrAsStr = (delegate* unmanaged[Cdecl]<IrohEndpointAddr*, byte*>)Export(handle, "endpoint_addr_as_str");
        _endpointAddrAddRelayUrl = (delegate* unmanaged[Cdecl]<IrohEndpointAddr*, nint, void>)Export(handle, "endpoint_addr_add_relay_url");
        _endpointAddrFree = (delegate* unmanaged[Cdecl]<IrohEndpointAddr, void>)Export(handle, "endpoint_addr_free");
        _urlFromString = (delegate* unmanaged[Cdecl]<byte*, nint*, IrohAddrResult>)Export(handle, "url_from_string");

        _connectionDefault = (delegate* unmanaged[Cdecl]<nint>)Export(handle, "connection_default");
        _connectionFree = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "connection_free");
        _connectionClose = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "connection_close");
        _connectionRemoteId = (delegate* unmanaged[Cdecl]<nint*, IrohPublicKey*, IrohEndpointResult>)Export(handle, "connection_remote_id");
        _connectionOpenBi = (delegate* unmanaged[Cdecl]<nint*, nint*, nint*, IrohEndpointResult>)Export(handle, "connection_open_bi");
        _connectionAcceptBi = (delegate* unmanaged[Cdecl]<nint*, nint*, nint*, IrohEndpointResult>)Export(handle, "connection_accept_bi");

        _sendStreamDefault = (delegate* unmanaged[Cdecl]<nint>)Export(handle, "send_stream_default");
        _sendStreamFree = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "send_stream_free");
        _sendStreamWrite = (delegate* unmanaged[Cdecl]<nint*, IrohSliceRefUint8, IrohEndpointResult>)Export(handle, "send_stream_write");
        _sendStreamFinish = (delegate* unmanaged[Cdecl]<nint, IrohEndpointResult>)Export(handle, "send_stream_finish");

        _recvStreamDefault = (delegate* unmanaged[Cdecl]<nint>)Export(handle, "recv_stream_default");
        _recvStreamFree = (delegate* unmanaged[Cdecl]<nint, void>)Export(handle, "recv_stream_free");
        _recvStreamReadTimeout = (delegate* unmanaged[Cdecl]<nint*, IrohSliceMutUint8, ulong, long>)Export(handle, "recv_stream_read_timeout");
    }

    private static nint Export(nint handle, string name) => NativeLibrary.GetExport(handle, name);

    public static IrohNativeBindings Load(string? explicitPath = null)
        => new(IrohNativeLibrary.RequireHandle(explicitPath));

    public (nint Endpoint, byte[] PublicKeyBytes) BindEndpoint(
        byte[] secretKeySeed,
        IReadOnlyList<string> alpnProtocols,
        bool enableRelay,
        IrohDiscoveryConfig discovery,
        ulong onlineTimeoutMilliseconds)
    {
        var config = _endpointConfigDefault();
        var secretHandle = _secretKeyDefault();
        try
        {
            config.RelayMode = enableRelay ? IrohRelayMode.Default : IrohRelayMode.Disabled;
            config.DiscoveryCfg = discovery;

            var secretHex = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(secretKeySeed) + "\0");
            fixed (byte* secretPtr = secretHex)
            {
                var keyStatus = _secretKeyFromBase32(secretPtr, &secretHandle);
                if (keyStatus != IrohKeyResult.Ok)
                    throw new InvalidDataException($"Failed to load Ed25519 seed into iroh SecretKey: {keyStatus}");
            }
            var publicKey = _secretKeyPublic(secretHandle);
            _endpointConfigAddSecretKey(&config, secretHandle);
            secretHandle = 0;

            foreach (var alpn in alpnProtocols)
            {
                var bytes = Encoding.UTF8.GetBytes(alpn);
                fixed (byte* alpnPtr = bytes)
                    _endpointConfigAddAlpn(&config, new IrohSliceRefUint8 { Ptr = alpnPtr, Len = (nuint)bytes.Length });
            }

            var ep = _endpointDefault();
            var bindStatus = _endpointBind(&config, 0, 0, &ep);
            if (bindStatus != IrohEndpointResult.Ok)
            {
                _endpointFree(ep);
                throw new IOException($"Failed to bind iroh endpoint: {bindStatus}");
            }

            if (enableRelay)
                _ = _endpointOnline(&ep, onlineTimeoutMilliseconds);

            return (ep, publicKey.ToArray());
        }
        finally
        {
            if (secretHandle != 0)
                _secretKeyFree(secretHandle);
            _endpointConfigFree(config);
        }
    }

    public string GetEndpointTicket(nint endpoint, IReadOnlyList<string>? extraRelayUrls)
    {
        var addr = _endpointAddrDefault();
        try
        {
            var status = _endpointAddr(&endpoint, &addr);
            if (status != IrohEndpointResult.Ok)
                throw new IOException($"Failed to query iroh endpoint address: {status}");
            if (extraRelayUrls is not null)
            {
                foreach (var url in extraRelayUrls)
                {
                    var urlBytes = Encoding.UTF8.GetBytes(url + "\0");
                    nint urlHandle = 0;
                    fixed (byte* ptr = urlBytes)
                    {
                        if (_urlFromString(ptr, &urlHandle) == IrohAddrResult.Ok && urlHandle != 0)
                            _endpointAddrAddRelayUrl(&addr, urlHandle);
                    }
                }
            }
            var textPtr = _endpointAddrAsStr(&addr);
            try
            {
                return Marshal.PtrToStringUTF8((nint)textPtr)
                    ?? throw new InvalidDataException("iroh returned a null endpoint ticket.");
            }
            finally
            {
                _rustFreeString(textPtr);
            }
        }
        finally
        {
            _endpointAddrFree(addr);
        }
    }

    public (nint Connection, string RemoteEndpointId) ConnectEndpoint(nint endpoint, string targetEndpointIdOrTicket, string alpn)
    {
        var addr = ParseEndpointAddr(targetEndpointIdOrTicket);
        var alpnBytes = Encoding.UTF8.GetBytes(alpn);
        var conn = _connectionDefault();
        try
        {
            IrohEndpointResult status;
            fixed (byte* alpnPtr = alpnBytes)
            {
                // endpoint_connect consumes EndpointAddr by value.
                status = _endpointConnect(&endpoint, new IrohSliceRefUint8 { Ptr = alpnPtr, Len = (nuint)alpnBytes.Length }, addr, &conn);
                addr = default;
            }
            if (status != IrohEndpointResult.Ok)
            {
                _connectionFree(conn);
                throw new IOException($"Failed to connect to iroh endpoint ({alpn}): {status}");
            }
            return (conn, ReadRemoteId(conn));
        }
        catch
        {
            if (addr.RelayUrls.Ptr != 0 || addr.IpAddrs.Ptr != 0)
                _endpointAddrFree(addr);
            throw;
        }
    }

    public (IrohEndpointResult Status, string Alpn, nint Connection, string RemoteEndpointId) AcceptAnyConnection(nint endpoint)
    {
        IrohVecUint8 alpnVec = default;
        var conn = _connectionDefault();
        var status = _endpointAcceptAny(&endpoint, &alpnVec, &conn);
        if (status != IrohEndpointResult.Ok)
        {
            _connectionFree(conn);
            if (alpnVec.Ptr != null)
                _rustBufferFree(alpnVec);
            return (status, "", 0, "");
        }
        string alpn;
        try
        {
            alpn = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(alpnVec.Ptr, checked((int)alpnVec.Len)));
        }
        finally
        {
            if (alpnVec.Ptr != null)
                _rustBufferFree(alpnVec);
        }
        return (IrohEndpointResult.Ok, alpn, conn, ReadRemoteId(conn));
    }

    public void CloseEndpoint(nint endpoint) => _endpointClose(endpoint);

    public void ShutdownEndpoint(nint endpoint) => _endpointShutdown(&endpoint);

    public void FreeEndpoint(nint endpoint) => _endpointFree(endpoint);

    public (nint SendStream, nint RecvStream) OpenBiStream(nint connection)
    {
        var send = _sendStreamDefault();
        var recv = _recvStreamDefault();
        var status = _connectionOpenBi(&connection, &send, &recv);
        if (status != IrohEndpointResult.Ok)
        {
            _sendStreamFree(send);
            _recvStreamFree(recv);
            throw new IOException($"Failed to open iroh bi-directional stream: {status}");
        }
        return (send, recv);
    }

    public (bool Ok, nint SendStream, nint RecvStream) AcceptBiStream(nint connection)
    {
        var send = _sendStreamDefault();
        var recv = _recvStreamDefault();
        var status = _connectionAcceptBi(&connection, &send, &recv);
        if (status != IrohEndpointResult.Ok)
        {
            _sendStreamFree(send);
            _recvStreamFree(recv);
            return (false, 0, 0);
        }
        return (true, send, recv);
    }

    public void CloseConnection(nint connection) => _connectionClose(connection);

    public long ReadStreamTimeout(nint recvStream, byte[] buffer, ulong timeoutMilliseconds)
    {
        fixed (byte* ptr = buffer)
            return _recvStreamReadTimeout(&recvStream, new IrohSliceMutUint8 { Ptr = ptr, Len = (nuint)buffer.Length }, timeoutMilliseconds);
    }

    public IrohEndpointResult WriteStream(nint sendStream, byte[] buffer)
    {
        fixed (byte* ptr = buffer)
            return _sendStreamWrite(&sendStream, new IrohSliceRefUint8 { Ptr = ptr, Len = (nuint)buffer.Length });
    }

    public void FinishSendStream(nint sendStream) => _ = _sendStreamFinish(sendStream);

    public void FreeRecvStream(nint recvStream) => _recvStreamFree(recvStream);

    private IrohEndpointAddr ParseEndpointAddr(string value)
    {
        if (value.Length == 64 && value.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            var key = IrohPublicKey.FromBytes(Convert.FromHexString(value));
            var zeroVec = new IrohVecPtr();
            return new IrohEndpointAddr { Id = key, RelayUrls = zeroVec, IpAddrs = zeroVec };
        }
        var addr = _endpointAddrDefault();
        var utf8 = Encoding.UTF8.GetBytes(value + "\0");
        fixed (byte* ptr = utf8)
        {
            var status = _endpointAddrFromString(ptr, &addr);
            if (status != IrohAddrResult.Ok)
            {
                _endpointAddrFree(addr);
                throw new InvalidDataException($"Invalid iroh endpoint ticket or id: {status}");
            }
        }
        return addr;
    }

    private string ReadRemoteId(nint conn)
    {
        IrohPublicKey key = default;
        var status = _connectionRemoteId(&conn, &key);
        if (status != IrohEndpointResult.Ok)
            throw new IOException($"Failed to read authenticated remote endpoint id: {status}");
        return Convert.ToHexStringLower(key.ToArray());
    }
}
