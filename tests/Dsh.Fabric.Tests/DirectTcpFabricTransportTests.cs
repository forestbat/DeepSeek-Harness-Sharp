using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dsh.Fabric.Runtime;
using Dsh.Fabric.Runtime.Direct;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Tests;

public sealed class DirectTcpFabricTransportTests
{
    [Fact]
    public async Task DirectTcp_AuthenticatesBothPeers_AndMultiplexesChunkedStreams()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            var serverId = FabricIdentity.LoadOrCreate(Path.Combine(root, "s"));
            var clientId = FabricIdentity.LoadOrCreate(Path.Combine(root, "c"));

            await using var server = await DirectTcpFabricTransportProvider.Instance.BindAsync(
                serverId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, FabricPeerDiscoveryMode.Mdns, ct);
            await using var client = await DirectTcpFabricTransportProvider.Instance.BindAsync(
                clientId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, FabricPeerDiscoveryMode.Mdns, ct);

            var ticket = await server.GetTicketAsync(cancellationToken: ct);
            Assert.StartsWith(DirectTcpFabricTransportProvider.TicketPrefix, ticket, StringComparison.Ordinal);
            Assert.NotEmpty(server.ListenAddresses);

            var acceptTask = Task.Run(async () =>
            {
                var accepted = await server.AcceptAnyAsync(ct);
                Assert.NotNull(accepted);
                Assert.Equal("fabric/test/1", accepted.Value.Alpn);
                await using var conn = accepted.Value.Connection;
                Assert.Equal(clientId.EndpointId, conn.RemoteEndpointId);

                var streamTasks = new List<Task>();
                for (var i = 0; i < 2; i++)
                {
                    var inbound = await conn.AcceptBiAsync(ct);
                    Assert.NotNull(inbound);
                    streamTasks.Add(Task.Run(async () =>
                    {
                        await using (inbound)
                        {
                            using var ms = new MemoryStream();
                            await inbound.CopyToAsync(ms, ct);
                            await inbound.WriteAsync(ms.ToArray(), ct);
                            await inbound.FinishSendAsync(ct);
                        }
                    }, ct));
                }
                await Task.WhenAll(streamTasks);
            }, ct);

            await using var clientConn = await client.ConnectAsync(ticket, "fabric/test/1", ct);
            Assert.Equal(serverId.EndpointId, clientConn.RemoteEndpointId);

            var payloadA = RandomNumberGenerator.GetBytes(150_000);
            var payloadB = Encoding.UTF8.GetBytes("concurrent-direct-stream");

            await using var s1 = await clientConn.OpenBiAsync(ct);
            await using var s2 = await clientConn.OpenBiAsync(ct);

            await s1.WriteAsync(payloadA, ct);
            await s1.FinishSendAsync(ct);
            await s2.WriteAsync(payloadB, ct);
            await s2.FinishSendAsync(ct);

            using var outA = new MemoryStream();
            using var outB = new MemoryStream();
            await s1.CopyToAsync(outA, ct);
            await s2.CopyToAsync(outB, ct);

            Assert.Equal(payloadA, outA.ToArray());
            Assert.Equal(payloadB, outB.ToArray());
            await acceptTask;

            // Verify loopback registry resolution when dialing by EndpointId directly.
            var secondAccept = server.AcceptAnyAsync(ct);
            await using var directIdConn = await client.ConnectAsync(serverId.EndpointId, "fabric/test/1", ct);
            Assert.Equal(serverId.EndpointId, directIdConn.RemoteEndpointId);
            var serverConn = await secondAccept;
            Assert.NotNull(serverConn);
            await serverConn.Value.Connection.DisposeAsync();
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task DirectTcp_RejectsTicketWithMismatchedExpectedEndpointId()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            var serverId = FabricIdentity.LoadOrCreate(Path.Combine(root, "s"));
            var clientId = FabricIdentity.LoadOrCreate(Path.Combine(root, "c"));

            await using var server = await DirectTcpFabricTransportProvider.Instance.BindAsync(
                serverId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, FabricPeerDiscoveryMode.Mdns, ct);
            await using var client = await DirectTcpFabricTransportProvider.Instance.BindAsync(
                clientId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, FabricPeerDiscoveryMode.Mdns, ct);

            var doc = new JsonObject
            {
                ["endpoint_id"] = new string('0', 64),
                ["addrs"] = new JsonArray([.. server.ListenAddresses.Select(addr => (JsonNode)JsonValue.Create(addr)!)]),
            };
            var forgedTicket = $"{DirectTcpFabricTransportProvider.TicketPrefix}{FabricStateStore.Base64UrlEncode(Encoding.UTF8.GetBytes(doc.ToJsonString()))}";

            await Assert.ThrowsAnyAsync<Exception>(() => client.ConnectAsync(forgedTicket, "fabric/test/1", ct));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task FabricHostControl_ReportsDiagnostics_StopsOnGracefulShutdown_AndRestarts()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            var stateDir = Path.Combine(root, "f");
            await using var control = new FabricHostControl(stateDir);
            var stoppedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            control.StateChanged += () =>
            {
                if (string.Equals(control.State, "Stopped", StringComparison.Ordinal))
                    stoppedTcs.TrySetResult();
            };

            var startDiag = await control.StartAsync(ct);
            Assert.True(startDiag.Succeeded);
            Assert.Equal("Running", control.State);
            Assert.NotNull(control.Current);
            Assert.NotEmpty(startDiag.ListenAddresses);

            var client = new FabricClient(stateDir);
            var status = await client.CallAsync(new JsonObject { ["operation"] = "status" }, ct);
            Assert.Equal(startDiag.Mode, status.GetProperty("result").GetProperty("payload").GetProperty("transport").GetProperty("mode").GetString());

            var endpoint = await client.CallAsync(new JsonObject { ["operation"] = "endpoint_info" }, ct);
            Assert.True(endpoint.GetProperty("result").GetProperty("payload").GetProperty("transport").GetProperty("direct_available").GetBoolean());

            var snapshot = await client.GetSnapshotAsync(ct);
            Assert.Equal(startDiag.Mode, snapshot.GetProperty("result").GetProperty("payload").GetProperty("transport").GetProperty("mode").GetString());

            _ = await client.CallAsync(new JsonObject
            {
                ["operation"] = "graceful_shutdown",
                ["request_id"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
            }, ct);

            await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("Stopped", control.State);
            Assert.Null(control.Current);

            var restartDiag = await control.RestartAsync(ct);
            Assert.True(restartDiag.Succeeded);
            Assert.Equal("Running", control.State);
            var restartedStatus = await client.CallAsync(new JsonObject { ["operation"] = "status" }, ct);
            Assert.Equal(control.EndpointId, restartedStatus.GetProperty("result").GetProperty("payload").GetProperty("endpoint_id").GetString());

            await control.StopAsync(ct);
            Assert.Equal("Stopped", control.State);
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    [Trait("Platform", "UnixOnly")]
    public async Task TryStartWithStatus_ReturnsStructuredDiagnostics_WhenUnixSocketPathExceedsLimit()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix socket path length guard applies to Unix platforms only.");
            return;
        }

        var root = CreateCompactTempDirectory();
        try
        {
            var oversizedDir = Path.Combine(root, new string('x', 110));
            var (host, diag) = await FabricRuntimeHost.TryStartWithStatusAsync(oversizedDir, TestContext.Current.CancellationToken);

            Assert.Null(host);
            Assert.False(diag.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(diag.Error));
            Assert.False(string.IsNullOrWhiteSpace(diag.Remediation));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task PeerStop_InvalidatesConnectionImmediately_AndRestartAllowsFreshTransfer()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = CreateCompactTempDirectory();
        try
        {
            // 1) Transport-level verification: peer close flips IsValid false and rejects OpenBiAsync without hanging.
            var serverId = FabricIdentity.LoadOrCreate(Path.Combine(root, "ts"));
            var clientId = FabricIdentity.LoadOrCreate(Path.Combine(root, "tc"));
            var server = await DirectTcpFabricTransportProvider.Instance.BindAsync(
                serverId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, FabricPeerDiscoveryMode.Mdns, ct);
            await using var client = await DirectTcpFabricTransportProvider.Instance.BindAsync(
                clientId.Seed.ToArray(), ["fabric/test/1"], enableRelay: false, FabricPeerDiscoveryMode.Mdns, ct);

            var ticket1 = await server.GetTicketAsync(cancellationToken: ct);
            var accept1 = server.AcceptAnyAsync(ct);
            await using var conn = await client.ConnectAsync(ticket1, "fabric/test/1", ct);
            var accepted = await accept1;
            Assert.NotNull(accepted);
            Assert.True(conn.IsValid);

            var eofWatch = conn.AcceptBiAsync(ct);
            await accepted.Value.Connection.DisposeAsync();
            await server.DisposeAsync();

            Assert.Null(await eofWatch.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.False(conn.IsValid);
            await Assert.ThrowsAsync<IOException>(() => conn.OpenBiAsync(ct));

            // 2) Host-level verification: cached _serviceConnections entry on Target is evicted when Caller restarts on a new port.
            var targetDir = Path.Combine(root, "t");
            var callerDir = Path.Combine(root, "c");
            var exposedDir = Path.Combine(root, "exp");
            Directory.CreateDirectory(exposedDir);
            var payloadText = "artifact-across-restart\n";
            await File.WriteAllTextAsync(Path.Combine(exposedDir, "input.txt"), payloadText, ct);

            await using var targetHost = await FabricRuntimeHost.StartAsync(targetDir, ct);
            FabricRuntimeHost? callerHost = await FabricRuntimeHost.StartAsync(callerDir, ct);
            try
            {
                var callerId = callerHost.EndpointId;
                var targetClient = new FabricClient(targetDir);
                var callerClient = new FabricClient(callerDir);

                var created = await targetClient.CallAsync(new JsonObject
                {
                    ["operation"] = "space_create",
                    ["request_id"] = NewRequestId(),
                    ["name"] = "restart-space",
                }, ct);
                var spaceId = created.GetProperty("result").GetProperty("payload").GetProperty("space_id").GetString()!;

                var inviteFile = Path.Combine(root, "inv.txt");
                await targetClient.CallAsync(new JsonObject
                {
                    ["operation"] = "space_invite",
                    ["request_id"] = NewRequestId(),
                    ["space_id"] = spaceId,
                    ["ttl_ms"] = 60_000,
                    ["output_path"] = inviteFile,
                }, ct);
                await callerClient.CallAsync(new JsonObject
                {
                    ["operation"] = "space_redeem",
                    ["request_id"] = NewRequestId(),
                    ["invitation"] = await File.ReadAllTextAsync(inviteFile, ct),
                }, ct);

                await callerClient.CallAsync(new JsonObject
                {
                    ["operation"] = "service_expose",
                    ["request_id"] = NewRequestId(),
                    ["space_id"] = spaceId,
                    ["kind"] = "files_root",
                    ["root"] = "art",
                    ["path"] = exposedDir,
                    ["access"] = "read_only",
                    ["host"] = null,
                    ["port_start"] = null,
                    ["port_end"] = null,
                    ["agent"] = null,
                    ["service"] = null,
                }, ct);

                // First download caches Target -> Caller connection in Target's FabricLocalServer.
                var dest1 = Path.Combine(root, "out1.txt");
                _ = await FabricFileTransfer.DownloadAsync(
                    targetClient, callerId, "art:/input.txt", dest1, NewRequestId(),
                    replace: true, resume: false, cancellationToken: ct);
                Assert.Equal(payloadText, await File.ReadAllTextAsync(dest1, ct));

                // Stop Caller and verify transfer fails promptly instead of hanging on the dead cached socket.
                await callerHost.DisposeAsync();
                callerHost = null;
                await Assert.ThrowsAnyAsync<Exception>(() => FabricFileTransfer.DownloadAsync(
                    targetClient, callerId, "art:/input.txt", Path.Combine(root, "fail.txt"),
                    NewRequestId(), replace: true, resume: false, cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(5), ct));

                // Restart Caller on a fresh ephemeral port and verify Target reconnects and completes transfer cleanly.
                callerHost = await FabricRuntimeHost.StartAsync(callerDir, ct);
                var dest2 = Path.Combine(root, "out2.txt");
                _ = await FabricFileTransfer.DownloadAsync(
                    targetClient, callerId, "art:/input.txt", dest2, NewRequestId(),
                    replace: true, resume: false, cancellationToken: ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.Equal(payloadText, await File.ReadAllTextAsync(dest2, ct));
            }
            finally
            {
                if (callerHost is not null)
                    await callerHost.DisposeAsync();
            }
        }
        finally { DeleteTempDirectory(root); }
    }

    private static string NewRequestId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private static string CreateCompactTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ft-{Guid.NewGuid():N}"[..11]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteTempDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
