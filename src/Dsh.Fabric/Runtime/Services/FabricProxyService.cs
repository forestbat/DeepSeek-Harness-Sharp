using System.Net.Sockets;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime.Iroh;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Runtime.Services;

/** Remote TCP `proxy` tunnel service honoring host/port exposure bounds and half-close semantics. */
internal static class FabricProxyService
{
    public static async Task HandleAsync(
        FabricStateStore state,
        string peerEndpointId,
        IrohBiStream stream,
        JsonNode body,
        FabricSessionLease lease)
    {
        if (body is not JsonArray req || req.Count < 2)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var host = req[0]?.GetValue<string>() ?? string.Empty;
        var port = checked((ushort)FabricProtocolConstants.ReadUInt64(req[1]));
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
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), lease.Token).ConfigureAwait(false);
            return;
        }

        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, lease.Token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnavailableStatus), lease.Token).ConfigureAwait(false);
            return;
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), lease.Token).ConfigureAwait(false);
        await using var net = tcp.GetStream();

        ulong bytesToTcp = 0;
        ulong bytesFromTcp = 0;
        var writeGate = new SemaphoreSlim(1, 1);

        var fromClient = Task.Run(async () =>
        {
            while (!lease.Token.IsCancellationRequested)
            {
                var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, lease.Token).ConfigureAwait(false);
                if (frame is null)
                    break;
                if (frame.Value.Kind == FabricFrameKind.Cancel)
                    break;
                if (frame.Value.Kind == FabricFrameKind.Data && frame.Value.Channel == 0)
                {
                    await net.WriteAsync(frame.Value.Data, lease.Token).ConfigureAwait(false);
                    bytesToTcp += (ulong)frame.Value.Data.Length;
                }
                else if (frame.Value.Kind == FabricFrameKind.End && frame.Value.Channel == 0)
                {
                    tcp.Client.Shutdown(SocketShutdown.Send);
                    break;
                }
            }
        }, lease.Token);

        var toClient = Task.Run(async () =>
        {
            var buf = new byte[FabricServiceSession.MaximumDataLength];
            while (!lease.Token.IsCancellationRequested)
            {
                var read = await net.ReadAsync(buf, lease.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    await writeGate.WaitAsync(lease.Token).ConfigureAwait(false);
                    try
                    {
                        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.EndFrame(0), lease.Token).ConfigureAwait(false);
                    }
                    finally { writeGate.Release(); }
                    break;
                }
                bytesFromTcp += (ulong)read;
                await writeGate.WaitAsync(lease.Token).ConfigureAwait(false);
                try
                {
                    await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                        FabricProtocolConstants.DataFrame(0, buf.AsSpan(0, read)), lease.Token).ConfigureAwait(false);
                }
                finally { writeGate.Release(); }
            }
        }, lease.Token);

        await Task.WhenAll(fromClient, toClient).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(0UL, bytesToTcp, bytesFromTcp)), CancellationToken.None).ConfigureAwait(false);
    }

    private static Task SendOutcomeErrorAsync(IrohBiStream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
