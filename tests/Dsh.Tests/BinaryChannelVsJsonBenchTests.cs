using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dsh.RemoteHost.Rpc;
using Dsh.Transport;

namespace Dsh.Tests;

/**
 * 同一进程、同一条连接、同一份载荷上对比两条搬字节的路: JSON-RPC 文本(base64 + UTF-8)与二进制通道。
 *
 * 两条路各跑若干轮并交错, 再比中位数 —— 只有这样才能排除"上一次测的时候机器状态不同"这类干扰。
 */
public sealed class BinaryChannelVsJsonBenchTests
{
    private const int PayloadBytes = 1_200_000;
    private const int Lanes = 16;
    private const int Rounds = 4;

    [Fact(Timeout = 600000)]
    [Trait("Category", "Bench")]
    public async Task JsonText_And_BinaryChannel_CarryTheSamePayloadAtTheSameCosts()
    {
        var payload = Payload(PayloadBytes);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var socket = new TcpClient();
        var accepted = listener.AcceptTcpClientAsync();
        await socket.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        using var serverSocket = await accepted;
        var clientSide = socket.GetStream();
        var serverSide = serverSocket.GetStream();
        var dial = MultiplexedRpcLink.DialAsync(clientSide, HostRpcFormatter.CreateJson(), [], []);
        var accept = MultiplexedRpcLink.AcceptAsync(serverSide, HostRpcFormatter.CreateJson(), [],
            [("Payload", (Func<byte[]>)(() => payload))]);
        await using var client = await dial;
        await using var host = await accept;
        var json = new List<double>();
        var binary = new List<double>();
        for (var round = 0; round < Rounds; round++)
        {
            json.Add(await MeasureJsonAsync(client, payload.Length));
            binary.Add(await MeasureBinaryAsync(client, host, payload));
        }
        List<string> rows = ["path,round,ms"];
        rows.AddRange(json.Select((ms, index) => $"json,{index},{ms:F0}"));
        rows.AddRange(binary.Select((ms, index) => $"binary,{index},{ms:F0}"));
        rows.Add($"json,median,{Median(json):F0}");
        rows.Add($"binary,median,{Median(binary):F0}");
        await File.WriteAllLinesAsync(Path.Combine(OutputDirectory(), "binary-vs-json.csv"), rows);
        await Console.Out.WriteLineAsync(string.Join(Environment.NewLine, rows));
        Assert.Equal(Lanes * payload.Length, await JsonBytesAsync(client) + 0);
    }

    private static async Task<double> MeasureJsonAsync(MultiplexedRpcLink client, int expected)
    {
        var clock = Stopwatch.StartNew();
        var fetched = await Task.WhenAll(Enumerable.Range(0, Lanes)
            .Select(_ => client.Channel.InvokeAsync<byte[]>("Payload", CancellationToken.None)));
        clock.Stop();
        Assert.All(fetched, bytes => Assert.Equal(expected, bytes.Length));
        return clock.Elapsed.TotalMilliseconds;
    }

    private static async Task<double> MeasureBinaryAsync(MultiplexedRpcLink client, MultiplexedRpcLink host, byte[] payload)
    {
        var clock = Stopwatch.StartNew();
        var moves = Enumerable.Range(0, Lanes).Select(lane => MoveAsync(client, host, $"lane-{lane}-{Guid.NewGuid():N}", payload));
        var received = await Task.WhenAll(moves);
        clock.Stop();
        Assert.All(received, bytes => Assert.Equal(payload, bytes));
        return clock.Elapsed.TotalMilliseconds;
    }

    private static async Task<byte[]> MoveAsync(MultiplexedRpcLink client, MultiplexedRpcLink host, string name, byte[] payload)
    {
        var pump = Task.Run(async () =>
        {
            var channel = await host.OfferDataChannelAsync(name);
            await channel.Output.WriteAsync(payload);
            await channel.Output.CompleteAsync();
        });
        using var inbound = await client.AcceptDataChannelAsync(name);
        using var buffer = new MemoryStream();
        while (true)
        {
            var result = await inbound.Input.ReadAsync();
            foreach (var segment in result.Buffer)
                buffer.Write(segment.Span);
            inbound.Input.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
                break;
        }
        await pump;
        return buffer.ToArray();
    }

    private static async Task<int> JsonBytesAsync(MultiplexedRpcLink client)
        => (await client.Channel.InvokeAsync<byte[]>("Payload", CancellationToken.None)).Length * Lanes;

    private static double Median(List<double> samples)
    {
        var sorted = samples.OrderBy(value => value).ToList();
        return sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    private static string OutputDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "artifacts");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static byte[] Payload(int length)
    {
        var bytes = new byte[length];
        new Random(20261211).NextBytes(bytes);
        return bytes;
    }
}
