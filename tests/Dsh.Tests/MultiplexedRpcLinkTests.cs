using Dsh.RemoteHost.Rpc;
using Dsh.Transport;
using Nerdbank.Streams;

namespace Dsh.Tests;

/** 多路复用连接: JSON-RPC 走 `rpc` 通道, 大段字节走各自的二进制通道且**一个字节都不能少**。 */
public sealed class MultiplexedRpcLinkTests
{
    private const int PayloadBytes = 1_234_567;

    [Fact(Timeout = 60000)]
    public async Task DataChannel_CarriesEveryByte()
    {
        var (clientSide, serverSide) = FullDuplexStream.CreatePair();
        var dial = MultiplexedRpcLink.DialAsync(clientSide, HostRpcFormatter.CreateJson(), [], []);
        var accept = MultiplexedRpcLink.AcceptAsync(serverSide, HostRpcFormatter.CreateJson(), [], []);
        await using var client = await dial;
        await using var host = await accept;
        var payload = Payload(PayloadBytes);
        var pump = host.OfferDataChannelAsync("payload").ContinueWith(
            async offered =>
            {
                var channel = await offered;
                await channel.Output.WriteAsync(payload);
                await channel.Output.CompleteAsync();
            }, TaskScheduler.Default).Unwrap();
        var received = await ReadAsync(client, "payload");
        await pump;
        Assert.Equal(payload.Length, received.Length);
        Assert.Equal(payload, received);
    }

    [Fact(Timeout = 120000)]
    public async Task ConcurrentDataChannels_StayExact()
    {
        var (clientSide, serverSide) = FullDuplexStream.CreatePair();
        var dial = MultiplexedRpcLink.DialAsync(clientSide, HostRpcFormatter.CreateJson(), [], []);
        var accept = MultiplexedRpcLink.AcceptAsync(serverSide, HostRpcFormatter.CreateJson(), [], []);
        await using var client = await dial;
        await using var host = await accept;
        var lanes = Environment.ProcessorCount;
        var payloads = Enumerable.Range(0, lanes).Select(lane => Payload(PayloadBytes + lane)).ToArray();
        var pump = Task.WhenAll(payloads.Select((payload, lane) => Task.Run(async () =>
        {
            var channel = await host.OfferDataChannelAsync($"lane-{lane}");
            await channel.Output.WriteAsync(payload);
            await channel.Output.CompleteAsync();
        })));
        var received = await Task.WhenAll(payloads.Select((_, lane) => ReadAsync(client, $"lane-{lane}")));
        await pump;
        for (var lane = 0; lane < lanes; lane++)
            Assert.Equal(payloads[lane], received[lane]);
    }

    [Fact(Timeout = 60000)]
    public async Task Handshake_ResolvesBothEndsBeforeEitherSideCalls()
    {
        var (clientSide, serverSide) = FullDuplexStream.CreatePair();
        var dial = MultiplexedRpcLink.DialAsync(clientSide, HostRpcFormatter.CreateJson(), [], []);
        var accept = MultiplexedRpcLink.AcceptAsync(serverSide, HostRpcFormatter.CreateJson(), [], []);
        await using var client = await dial;
        await using var host = await accept;
        Assert.False(client.Channel.Completion.IsCompleted);
        Assert.False(host.Channel.Completion.IsCompleted);
    }

    private static async Task<byte[]> ReadAsync(MultiplexedRpcLink link, string name)
    {
        using var channel = await link.AcceptDataChannelAsync(name);
        await using var source = channel.Input.AsStream();
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(20261210).NextBytes(bytes);
        return bytes;
    }
}
