using System.IO.Pipelines;
using Nerdbank.Streams;
using StreamJsonRpc;

namespace Dsh.Transport;

/**
 * 连接层: 一个 duplex `Stream` 之上先立一条多路复用流, JSON-RPC 走其中的 `rpc` 通道。
 *
 * 多这一层的目的只有一个: 让**字节**不必挤进 JSON 文本。日志切片、终端字节这类载荷走自己的一条通道,
 * 原样流过去(没有 base64、没有转义), 流控由通道自身承担。JSON-RPC 的契约、方法名、请求/响应形状都不变。
 *
 * 两端的 `rpc` 通道名一致, 且在任何调用之前建好 —— 它是握手的一部分。
 */
public sealed class MultiplexedRpcLink : IAsyncDisposable
{
    /** JSON-RPC 所在的通道名。 */
    public const string RpcChannelName = "rpc";

    /** 多路复用流的协议版本: 两端不一致时握手就会失败, 不做兼容猜测。 */
    private const int ProtocolMajorVersion = 3;

    private readonly MultiplexingStream.Channel _rpc;
    private readonly Stream _rpcStream;

    private MultiplexedRpcLink(MultiplexingStream stream, MultiplexingStream.Channel rpc, JsonRpcChannel channel)
    {
        Stream = stream;
        _rpc = rpc;
        _rpcStream = rpc.AsStream(true);
        Channel = channel;
    }

    public MultiplexingStream Stream { get; }

    public JsonRpcChannel Channel { get; }

    /** 客户端: 立多路复用流并**提供** `rpc` 通道。 */
    public static Task<MultiplexedRpcLink> DialAsync(Stream duplex, IJsonRpcMessageFormatter formatter,
        IReadOnlyList<JsonRpcTarget> contracts, (string Method, Delegate Handler)[] methods,
        CancellationToken cancellationToken = default)
        => BuildAsync(duplex, formatter, contracts, methods, offer: true, cancellationToken);

    /** 服务端: 接多路复用流并**接受** `rpc` 通道。 */
    public static Task<MultiplexedRpcLink> AcceptAsync(Stream duplex, IJsonRpcMessageFormatter formatter,
        IReadOnlyList<JsonRpcTarget> contracts, (string Method, Delegate Handler)[] methods,
        CancellationToken cancellationToken = default)
        => BuildAsync(duplex, formatter, contracts, methods, offer: false, cancellationToken);

    private static async Task<MultiplexedRpcLink> BuildAsync(Stream duplex, IJsonRpcMessageFormatter formatter,
        IReadOnlyList<JsonRpcTarget> contracts, (string Method, Delegate Handler)[] methods, bool offer,
        CancellationToken cancellationToken)
    {
        var stream = await MultiplexingStream
            .CreateAsync(duplex, new MultiplexingStream.Options { ProtocolMajorVersion = ProtocolMajorVersion }, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var rpc = offer
                ? await stream.OfferChannelAsync(RpcChannelName, cancellationToken).ConfigureAwait(false)
                : await stream.AcceptChannelAsync(RpcChannelName, cancellationToken).ConfigureAwait(false);
            var rpcStream = rpc.AsStream(true);
            var channel = offer
                ? JsonRpcChannel.Connect(rpcStream, formatter, contracts, methods)
                : JsonRpcChannel.Serve(rpcStream, formatter, contracts, methods);
            return new MultiplexedRpcLink(stream, rpc, channel);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /** 提供一条数据通道(名字由调用方生成)。对端用同一个名字接受。 */
    public Task<MultiplexingStream.Channel> OfferDataChannelAsync(string name, CancellationToken cancellationToken = default)
        => Stream.OfferChannelAsync(name, cancellationToken);

    private static readonly long DefaultChannelWindow = new MultiplexingStream.Options().DefaultChannelReceivingWindowSize;

    /**
     * 接受对端提供的数据通道。
     * payloadBytes 已知且大于默认接收窗口时, 把窗口按帧长向上取整到载荷大小:
     * 高延迟链路上默认的 100 KB 窗口会把单次大传输压成"窗口 ÷ RTT"的吞吐。
     */
    public Task<MultiplexingStream.Channel> AcceptDataChannelAsync(string name, CancellationToken cancellationToken = default, long payloadBytes = 0)
    {
        if (payloadBytes <= DefaultChannelWindow)
            return Stream.AcceptChannelAsync(name, cancellationToken);
        return Stream.AcceptChannelAsync(name, new MultiplexingStream.ChannelOptions
        {
            ChannelReceivingWindowSize = payloadBytes,
        }, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        Channel.Dispose();
        await _rpcStream.DisposeAsync().ConfigureAwait(false);
        _rpc.Dispose();
        await Stream.DisposeAsync().ConfigureAwait(false);
    }
}
