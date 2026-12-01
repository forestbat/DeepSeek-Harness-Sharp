using System.Net.Sockets;
using System.Text.Json.Nodes;
using Dsh.Ma2a.Runtime.Iroh;
using Dsh.Ma2a.Services;

namespace Dsh.Ma2a.Runtime.Services;

/** Remote TCP `proxy` tunnel service honoring host/port exposure bounds and half-close semantics. */
internal static class Ma2aProxyService
{
    public static async Task HandleAsync(
        Ma2aStateStore state,
        string peerEndpointId,
        IrohBiStream stream,
        JsonNode body,
        Ma2aSessionLease lease)
    {
        if (body is not JsonArray req || req.Count < 2)
        {
            await SendOutcomeErrorAsync(stream, Ma2aProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var host = req[0]?.GetValue<string>() ?? string.Empty;
        var port = checked((ushort)Ma2aProtocolConstants.ReadUInt64(req[1]));
        var authorized = await state.IsAuthorizedForServiceAsync(
            peerEndpointId,
            "proxy",
            "proxy",
            e => string.Equals(e.Host, host, StringComparison.OrdinalIgnoreCase)
                 && e.PortStart <= port
                 && e.PortEnd >= port,
            lease.Token).ConfigureAwait(false);

        if (!authorized)
        {
            await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                Ma2aProtocolConstants.RejectFrame(Ma2aProtocolConstants.UnauthorizedStatus), lease.Token).ConfigureAwait(false);
            return;
        }

        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, lease.Token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                Ma2aProtocolConstants.RejectFrame(Ma2aProtocolConstants.UnavailableStatus), lease.Token).ConfigureAwait(false);
            return;
        }

        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);
        await using var net = tcp.GetStream();

        ulong bytesToTcp = 0;
        ulong bytesFromTcp = 0;
        var writeGate = new SemaphoreSlim(1, 1);

        var fromClient = Task.Run(async () =>
        {
            while (!lease.Token.IsCancellationRequested)
            {
                var frame = await Ma2aLengthPrefixedFrame.TryReadServiceFrameAsync(stream, lease.Token).ConfigureAwait(false);
                if (frame is null)
                    break;
                if (frame.Value.Kind == Ma2aFrameKind.Cancel)
                    break;
                if (frame.Value.Kind == Ma2aFrameKind.Data && frame.Value.Channel == 0)
                {
                    await net.WriteAsync(frame.Value.Data, lease.Token).ConfigureAwait(false);
                    bytesToTcp += (ulong)frame.Value.Data.Length;
                }
                else if (frame.Value.Kind == Ma2aFrameKind.End && frame.Value.Channel == 0)
                {
                    tcp.Client.Shutdown(SocketShutdown.Send);
                    break;
                }
            }
        }, lease.Token);

        var toClient = Task.Run(async () =>
        {
            var buf = new byte[Ma2aServiceSession.MaximumDataLength];
            while (!lease.Token.IsCancellationRequested)
            {
                var read = await net.ReadAsync(buf, lease.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    await writeGate.WaitAsync(lease.Token).ConfigureAwait(false);
                    try
                    {
                        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.EndFrame(0), lease.Token).ConfigureAwait(false);
                    }
                    finally { writeGate.Release(); }
                    break;
                }
                bytesFromTcp += (ulong)read;
                await writeGate.WaitAsync(lease.Token).ConfigureAwait(false);
                try
                {
                    await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        Ma2aProtocolConstants.DataFrame(0, buf.AsSpan(0, read)), lease.Token).ConfigureAwait(false);
                }
                finally { writeGate.Release(); }
            }
        }, lease.Token);

        await Task.WhenAll(fromClient, toClient).ConfigureAwait(false);
        await Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            Ma2aProtocolConstants.OutcomeOkFrame(new JsonArray(0UL, bytesToTcp, bytesFromTcp)), CancellationToken.None).ConfigureAwait(false);
    }

    private static Task SendOutcomeErrorAsync(IrohBiStream stream, byte status)
        => Ma2aLengthPrefixedFrame.WriteServiceFrameAsync(stream, Ma2aProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
