using System.Text;
using Dsh.Fabric.Runtime;
using Dsh.Fabric.Runtime.Iroh;

namespace Dsh.Fabric.Tests;

public sealed class IrohBindingTests
{
    [Fact]
    public async Task Ed25519Identity_MatchesIrohEndpointId_AndConnectsWithAuthenticatedRemoteId()
    {
        if (!IrohNativeLibrary.IsAvailable())
        {
            Assert.Skip("Optional iroh-c-ffi native fixture is not built for this host.");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"iroh-ffi-test-{Guid.NewGuid():N}")).FullName;
        try
        {
            var serverId = FabricIdentity.LoadOrCreate(Path.Combine(root, "server"));
            var clientId = FabricIdentity.LoadOrCreate(Path.Combine(root, "client"));

            await using var server = await IrohEndpoint.BindAsync(serverId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, IrohDiscoveryConfig.None, cancellationToken: ct);
            await using var client = await IrohEndpoint.BindAsync(clientId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, IrohDiscoveryConfig.None, cancellationToken: ct);

            Assert.Equal(serverId.EndpointId, server.EndpointId);
            Assert.Equal(clientId.EndpointId, client.EndpointId);

            var ticket = await server.GetTicketAsync(cancellationToken: ct);
            Assert.False(string.IsNullOrWhiteSpace(ticket));

            var acceptTask = Task.Run(async () =>
            {
                var accepted = await server.AcceptAnyAsync(ct);
                Assert.NotNull(accepted);
                Assert.Equal("fabric/test/1", accepted.Value.Alpn);
                await using var conn = accepted.Value.Connection;
                Assert.Equal(clientId.EndpointId, conn.RemoteEndpointId);

                await using var stream = await conn.AcceptBiAsync(ct);
                Assert.NotNull(stream);
                var buf = new byte[64];
                var read = await stream.ReadAsync(buf, ct);
                var text = Encoding.UTF8.GetString(buf, 0, read);
                Assert.Equal("ping-over-iroh", text);
                await stream.WriteAsync("pong-over-iroh"u8.ToArray(), ct);
                await stream.FinishSendAsync(ct);
                _ = await conn.AcceptBiAsync(ct);
            }, ct);

            await using (var conn = await client.ConnectAsync(ticket, "fabric/test/1", ct))
            {
                Assert.Equal(serverId.EndpointId, conn.RemoteEndpointId);
                await using var stream = await conn.OpenBiAsync(ct);
                await stream.WriteAsync("ping-over-iroh"u8.ToArray(), ct);
                await stream.FinishSendAsync(ct);

                var buf = new byte[64];
                var total = 0;
                while (total < "pong-over-iroh".Length)
                {
                    var n = await stream.ReadAsync(buf.AsMemory(total), ct);
                    if (n == 0)
                        break;
                    total += n;
                }
                Assert.Equal("pong-over-iroh", Encoding.UTF8.GetString(buf, 0, total));
            }

            await acceptTask;

            var signature = clientId.Sign("hello-sig"u8);
            Assert.True(FabricIdentity.Verify(clientId.EndpointId, "hello-sig"u8, signature));
            Assert.False(FabricIdentity.Verify(serverId.EndpointId, "hello-sig"u8, signature));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = 25_000)]
    public async Task MultipleAlpns_ControlThenService_ConnectsAndAcceptsCorrectAlpn()
    {
        if (!IrohNativeLibrary.IsAvailable())
        {
            Assert.Skip("Optional iroh-c-ffi native fixture is not built for this host.");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"iroh-multi-alpn-{Guid.NewGuid():N}")).FullName;
        try
        {
            var serverId = FabricIdentity.LoadOrCreate(Path.Combine(root, "server"));
            var clientId = FabricIdentity.LoadOrCreate(Path.Combine(root, "client"));

            await using var server = await IrohEndpoint.BindAsync(serverId.Seed.ToArray(), ["fabric/control/1", "fabric/service/1"], enableRelay: true, IrohDiscoveryConfig.All, cancellationToken: ct);
            await using var client = await IrohEndpoint.BindAsync(clientId.Seed.ToArray(), ["fabric/control/1", "fabric/service/1"], enableRelay: true, IrohDiscoveryConfig.All, cancellationToken: ct);

            var ticket = await server.GetTicketAsync(cancellationToken: ct);

            var acceptTask = Task.Run(async () =>
            {
                for (var i = 0; i < 2; i++)
                {
                    var accepted = await server.AcceptAnyAsync(ct);
                    Assert.NotNull(accepted);
                    await using var conn = accepted.Value.Connection;
                    await using var stream = await conn.AcceptBiAsync(ct);
                    Assert.NotNull(stream);
                    var ping = new byte[16];
                    var pingLen = await stream.ReadAsync(ping, ct);
                    Assert.True(pingLen > 0);
                    var msg = Encoding.UTF8.GetBytes($"ack:{accepted.Value.Alpn}");
                    await stream.WriteAsync(msg, ct);
                    await stream.FinishSendAsync(ct);
                    _ = await conn.AcceptBiAsync(ct);
                }
            }, ct);

            foreach (var alpn in new[] { "fabric/control/1", "fabric/service/1" })
            {
                await using var conn = await client.ConnectAsync(ticket, alpn, ct);
                await using var stream = await conn.OpenBiAsync(ct);
                await stream.WriteAsync("ping"u8.ToArray(), ct);
                await stream.FinishSendAsync(ct);
                var buf = new byte[64];
                var total = 0;
                while (total < buf.Length)
                {
                    var n = await stream.ReadAsync(buf.AsMemory(total), ct);
                    if (n == 0) break;
                    total += n;
                }
                Assert.Equal($"ack:{alpn}", Encoding.UTF8.GetString(buf, 0, total));
            }

            await acceptTask;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact(Timeout = 25_000)]
    public async Task ClientRestart_WithSameIdentity_ReconnectsToRunningServer()
    {
        if (!IrohNativeLibrary.IsAvailable())
        {
            Assert.Skip("Optional iroh-c-ffi native fixture is not built for this host.");
            return;
        }

        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"iroh-restart-{Guid.NewGuid():N}")).FullName;
        try
        {
            var serverId = FabricIdentity.LoadOrCreate(Path.Combine(root, "server"));
            var clientId = FabricIdentity.LoadOrCreate(Path.Combine(root, "client"));

            await using var server = await IrohEndpoint.BindAsync(serverId.Seed.ToArray(), ["fabric/control/1", "fabric/service/1"], enableRelay: false, IrohDiscoveryConfig.Mdns, cancellationToken: ct);
            var ticket = await server.GetTicketAsync(cancellationToken: ct);

            var acceptTask = Task.Run(async () =>
            {
                var handled = 0;
                while (handled < 2)
                {
                    var accepted = await server.AcceptAnyAsync(ct);
                    if (accepted is null) break;
                    if (!accepted.Value.Connection.IsValid) continue;
                    await using var conn = accepted.Value.Connection;
                    await using var stream = await conn.AcceptBiAsync(ct);
                    if (stream is null) continue;
                    var buf = new byte[16];
                    _ = await stream.ReadAsync(buf, ct);
                    await stream.WriteAsync("ok"u8.ToArray(), ct);
                    await stream.FinishSendAsync(ct);
                    _ = await conn.AcceptBiAsync(ct);
                    handled++;
                }
            }, ct);

            await using (var client1 = await IrohEndpoint.BindAsync(clientId.Seed.ToArray(), ["fabric/control/1", "fabric/service/1"], enableRelay: false, IrohDiscoveryConfig.Mdns, cancellationToken: ct))
            {
                await using var conn = await client1.ConnectAsync(ticket, "fabric/control/1", ct);
                await using var stream = await conn.OpenBiAsync(ct);
                await stream.WriteAsync("1"u8.ToArray(), ct);
                await stream.FinishSendAsync(ct);
                var buf = new byte[8];
                Assert.True(await stream.ReadAsync(buf, ct) > 0);
            }

            await using (var client2 = await IrohEndpoint.BindAsync(clientId.Seed.ToArray(), ["fabric/control/1", "fabric/service/1"], enableRelay: false, IrohDiscoveryConfig.Mdns, cancellationToken: ct))
            {
                await using var conn = await client2.ConnectAsync(ticket, "fabric/control/1", ct);
                await using var stream = await conn.OpenBiAsync(ct);
                await stream.WriteAsync("2"u8.ToArray(), ct);
                await stream.FinishSendAsync(ct);
                var buf = new byte[8];
                Assert.True(await stream.ReadAsync(buf, ct) > 0);
            }

            await acceptTask;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
