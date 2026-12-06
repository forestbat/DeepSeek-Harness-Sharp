using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dsh.Boot;
using Dsh.Host;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;

namespace Dsh.Tests;

public sealed class HostShareCoreTests
{
    [Theory]
    [InlineData(
        "9d61b19deffd5a60ba844af492ec2cc44449c5697b326919703bac031cae7f60",
        "d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a",
        "",
        "e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b")]
    [InlineData(
        "4ccd089b28ff96da9db6c346ec114e0f5b8a319f35aba624da8cf6ed4fb8a6fb",
        "3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c",
        "72",
        "92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00")]
    [InlineData(
        "c5aa8df43f9f837bedb7442f31dcb7b166d38535076f094b85ce3a2e0b4458f7",
        "fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025",
        "af82",
        "6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a")]
    public void Ed25519_MatchesRfc8032Vectors_AndRejectsTampering(string seedHex, string expectedPubHex, string msgHex, string expectedSigHex)
    {
        var seed = Convert.FromHexString(seedHex);
        var expectedPub = Convert.FromHexString(expectedPubHex);
        var msg = Convert.FromHexString(msgHex);
        var expectedSig = Convert.FromHexString(expectedSigHex);

        var (pub, priv) = Ed25519.KeyPairFromSeed(seed);
        Assert.Equal(expectedPub, pub);

        var sig = Ed25519.Sign(priv, msg);
        Assert.Equal(expectedSig, sig);
        Assert.True(Ed25519.Verify(pub, msg, sig));

        var tamperedSig = (byte[])sig.Clone();
        tamperedSig[0] ^= 0x01;
        Assert.False(Ed25519.Verify(pub, msg, tamperedSig));
        Assert.False(Ed25519.Verify(pub, [.. msg, 0x00], sig));
    }

    [Fact]
    public void HostShareIdentity_Persists32ByteOwnerOnlySeed()
    {
        var dir = TempTree.CreateDirectory("share-id");
        try
        {
            using var first = HostShareIdentity.LoadOrCreate(dir);
            using var second = HostShareIdentity.LoadOrCreate(dir);
            Assert.Equal(first.NodeId, second.NodeId);
            Assert.Equal(64, first.NodeId.Length);

            var keyPath = Path.Combine(dir, HostShareIdentity.KeyFileName);
            Assert.Equal(32, File.ReadAllBytes(keyPath).Length);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        }
        finally
        {
            TempTree.Delete(dir);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task EncryptedTransport_BindsLoopbackOnlyByDefault_AndMultiplexesStreamsWithEviction()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-tx-a");
        var dirB = TempTree.CreateDirectory("share-tx-b");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            await using var server = new HostShareTransport(idA, bindAllInterfaces: false);
            await using var client = new HostShareTransport(idB, bindAllInterfaces: false);

            var acceptedTcs = new TaskCompletionSource<HostShareSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Start((session, _) =>
            {
                session.StartReceiving(onStream: async (_, stream, metadata, streamCt) =>
                {
                    var prefix = Encoding.UTF8.GetString(metadata.Span);
                    var buf = new byte[64];
                    var read = await stream.ReadAsync(buf, streamCt);
                    var reply = Encoding.UTF8.GetBytes($"{prefix}:{Encoding.UTF8.GetString(buf, 0, read)}");
                    await stream.WriteAsync(reply, streamCt);
                    await stream.CloseWriteAsync();
                });
                acceptedTcs.TrySetResult(session);
                return Task.CompletedTask;
            }, ct);

            Assert.NotNull(server.LocalEndPoint);
            Assert.Equal(IPAddress.Loopback, server.LocalEndPoint!.Address);
            Assert.All(server.ListenAddresses, addr => Assert.StartsWith("127.0.0.1:", addr, StringComparison.Ordinal));

            await using var lanServer = new HostShareTransport(idA, bindAllInterfaces: true);
            lanServer.Start((_, _) => Task.CompletedTask, ct);
            Assert.Equal(IPAddress.Any, lanServer.LocalEndPoint!.Address);

            var wrongNodeId = new string('0', 64);
            await Assert.ThrowsAnyAsync<Exception>(() =>
                client.ConnectAsync(server.LocalEndPoint, wrongNodeId, cancellationToken: ct));

            var clientSession = await client.ConnectAsync(server.LocalEndPoint, idA.NodeId, cancellationToken: ct);
            clientSession.StartReceiving();
            var serverSession = await acceptedTcs.Task.WaitAsync(ct);
            Assert.Equal(idB.NodeId, serverSession.PeerNodeId);
            Assert.Equal(idA.NodeId, clientSession.PeerNodeId);
            Assert.Contains(idB.NodeId, server.ConnectedPeerIds());

            await using var s1 = await clientSession.OpenStreamAsync("one"u8.ToArray(), ct);
            await using var s2 = await clientSession.OpenStreamAsync("two"u8.ToArray(), ct);
            await s1.WriteAsync("alpha"u8.ToArray(), ct);
            await s2.WriteAsync("beta"u8.ToArray(), ct);
            await s1.CloseWriteAsync();
            await s2.CloseWriteAsync();

            Assert.Equal("two:beta", await ReadAllTextAsync(s2, ct));
            Assert.Equal("one:alpha", await ReadAllTextAsync(s1, ct));

            clientSession.MarkClosed();
            await clientSession.ClosedTask.WaitAsync(ct);
            await serverSession.ClosedTask.WaitAsync(ct);
            Assert.Empty(client.ConnectedPeerIds());
            Assert.Empty(server.ConnectedPeerIds());
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task SpaceSync_InviteRedeem_RejectsForgeriesAndUnknownPeers_AndEnforcesBoundedEviction()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-rt-a");
        var dirB = TempTree.CreateDirectory("share-rt-b");
        var dirC = TempTree.CreateDirectory("share-rt-c");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            using var idC = HostShareIdentity.LoadOrCreate(dirC);
            var storeA = HostShareStore.LoadOrCreate(dirA);
            var storeB = HostShareStore.LoadOrCreate(dirB);

            await using var rtA = new HostShareRuntime(dirA, idA, storeA, new HostShareLeaseTracker());
            await using var rtB = new HostShareRuntime(dirB, idB, storeB, new HostShareLeaseTracker());
            var diagA = await rtA.TryStartWithStatusAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            Assert.True(diagA.Succeeded);
            Assert.Equal("Running", diagA.State);

            var space = storeA.CreateSpace(idA, "team-alpha");
            Assert.Equal(1, space.Generation);
            Assert.True(HostShareSpaceSigner.VerifySpace(space));

            var (_, token) = storeA.CreateInvitation(
                idA,
                space.SpaceId,
                HostShareCapabilities.FilesRead | HostShareCapabilities.Exec,
                ["/workspace"],
                TimeSpan.FromMinutes(10),
                endpoint: diagA.ListenAddresses[0]);

            var joined = await rtB.RedeemInviteAsync(token, "node-b", ct);
            Assert.Equal(2, joined.Generation);
            Assert.Equal(space.ChainHash, joined.PrevChainHash);
            Assert.True(HostShareSpaceSigner.VerifySpace(joined));
            Assert.NotNull(storeB.GetAuthorizedMember(space.SpaceId, idB.NodeId));

            await WaitForAsync(() => rtA.Transport!.ActiveSessionsForPeer(idB.NodeId).Count == 0, ct);

            // Ping + space_sync over encrypted session
            await using var pingSession = await rtB.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, ct);
            Assert.True(await rtB.PingAsync(pingSession, ct) > 0);
            var serverSessions = rtA.Transport!.ActiveSessionsForPeer(idB.NodeId);
            Assert.Single(serverSessions);
            var synced = HostShareSpaceSigner.SignSpace(idA, space.SpaceId, "team-alpha", 3, joined.ChainHash, [.. joined.Members]);
            Assert.True(await rtA.SyncSpaceAsync(serverSessions[0], synced, ct));

            // Unknown peer or unknown space rejection
            var unknownSpace = HostShareSpaceSigner.SignSpace(
                idC,
                "sp-unknown",
                "rogue",
                1,
                HostShareSpaceSigner.InitialPrevChainHash,
                [new HostShareMember(idC.NodeId, HostShareCapabilities.All, [])]);
            Assert.False(storeB.ApplySpaceSync(unknownSpace, idC.NodeId).Accepted);

            // Forged signature / non-owner sender / broken generation rejection
            var forged = joined with { Name = "tampered", Generation = 3, PrevChainHash = joined.ChainHash };
            Assert.False(storeB.ApplySpaceSync(forged, idA.NodeId).Accepted);
            Assert.False(storeB.ApplySpaceSync(joined with { OwnerNodeId = idC.NodeId }, idA.NodeId).Accepted);

            var gen4 = HostShareSpaceSigner.SignSpace(
                idA,
                space.SpaceId,
                "team-alpha",
                4,
                synced.ChainHash,
                [.. joined.Members, new HostShareMember(idC.NodeId, HostShareCapabilities.FilesRead, [])]);
            Assert.False(storeB.ApplySpaceSync(gen4, idC.NodeId).Accepted);
            Assert.False(storeB.ApplySpaceSync(gen4 with { Generation = 5 }, idA.NodeId).Accepted);
            Assert.True(storeB.ApplySpaceSync(gen4, idA.NodeId).Accepted);

            // Bounded eviction: 256 invitations, 512 peers
            var baseTime = DateTimeOffset.UtcNow;
            for (var i = 0; i < HostShareStore.MaxInvitations + 12; i++)
            {
                storeA.CreateInvitation(
                    idA,
                    space.SpaceId,
                    HostShareCapabilities.FilesRead,
                    null,
                    TimeSpan.FromHours(1),
                    nowUtc: baseTime.AddSeconds(i));
            }
            Assert.Equal(HostShareStore.MaxInvitations, storeA.InvitationCount);

            for (var i = 0; i < HostShareStore.MaxPeers + 15; i++)
            {
                var seed = new byte[32];
                BitConverter.GetBytes(i + 1).CopyTo(seed, 0);
                var (pub, _) = Ed25519.KeyPairFromSeed(seed);
                var nodeId = Convert.ToHexStringLower(pub);
                storeA.UpsertPeer(new HostSharePeer(nodeId, null, [space.SpaceId], HostShareCapabilities.FilesRead, null, baseTime.AddSeconds(i), baseTime.AddSeconds(i)), baseTime.AddSeconds(i));
            }
            Assert.Equal(HostShareStore.MaxPeers, storeA.PeerCount);

            var reloaded = HostShareStore.LoadOrCreate(dirA);
            Assert.Equal(HostShareStore.MaxInvitations, reloaded.InvitationCount);
            Assert.Equal(HostShareStore.MaxPeers, reloaded.PeerCount);
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
            TempTree.Delete(dirC);
        }
    }

    [Fact(Timeout = 10000)]
    public async Task LiveLeases_CancelImmediatelyOnRevokePeerAndRevokeAll()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-lease-a");
        var dirB = TempTree.CreateDirectory("share-lease-b");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            var storeA = HostShareStore.LoadOrCreate(dirA);
            var storeB = HostShareStore.LoadOrCreate(dirB);

            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var rtA = new HostShareRuntime(dirA, idA, storeA, new HostShareLeaseTracker(), async (_, handlerCt) =>
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, handlerCt); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); }
            });
            await using var rtB = new HostShareRuntime(dirB, idB, storeB, new HostShareLeaseTracker());

            var diagA = await rtA.TryStartWithStatusAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            var space = storeA.CreateSpace(idA, "lease-space");
            var (_, token1) = storeA.CreateInvitation(idA, space.SpaceId, HostShareCapabilities.All, null, TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            await rtB.RedeemInviteAsync(token1, null, ct);

            await using var txB = new HostShareTransport(idB);
            await using var session1 = await txB.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, cancellationToken: ct);
            session1.StartReceiving();
            await using var stream1 = await session1.OpenStreamAsync(Encoding.UTF8.GetBytes($"space:{space.SpaceId}"), ct);

            await entered.Task.WaitAsync(ct);
            Assert.Equal(1, rtA.Leases.ActiveLeaseCount);
            var revokeResult = await rtA.RevokePeerAsync(space.SpaceId, idB.NodeId, ct);
            Assert.Equal(1, revokeResult.RevokedSpaces);
            Assert.Equal(1, revokeResult.CancelledLeases);
            await cancelled.Task.WaitAsync(ct);
            Assert.Equal(0, rtA.Leases.ActiveLeaseCount);

            // Second round via RevokeAllAsync
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (_, token2) = storeA.CreateInvitation(idA, space.SpaceId, HostShareCapabilities.All, null, TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            await rtB.RedeemInviteAsync(token2, null, ct);

            await using var session2 = await txB.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, cancellationToken: ct);
            session2.StartReceiving();
            await using var stream2 = await session2.OpenStreamAsync(Encoding.UTF8.GetBytes($"space:{space.SpaceId}"), ct);
            await entered.Task.WaitAsync(ct);
            Assert.Equal(1, rtA.Leases.ActiveLeaseCount);

            var revokeAllResult = await rtA.RevokeAllAsync(space.SpaceId, ct);
            Assert.Equal(1, revokeAllResult.CancelledLeases);
            await cancelled.Task.WaitAsync(ct);
            Assert.Equal(0, rtA.Leases.ActiveLeaseCount);
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task HarnessRemoteHostBackend_DefaultsToStopped_WithHostShareRpcCapability()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-backend");
        var customStateDir = Path.Combine(root, "custom-share-state");
        try
        {
            var home = new HarnessHome(root);
            await File.WriteAllTextAsync(home.SettingsFile, "logging:\n  file: false\n", ct);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, root, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            app.Ctx.SetOwn("hostShareStateDirectory", customStateDir);

            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, HostPtyDaemonForTests.Unused, ct);
            Assert.Equal("Stopped", backend.ShareControl.State);
            Assert.Null(backend.ShareControl.Current);
            Assert.Same(backend.ShareControl, app.Ctx.GetProp(HostShareControl.PropName));
            Assert.NotNull(backend.Share);

            // Verify POSIX control socket bounds check returns structured diagnostics instead of null
            if (!OperatingSystem.IsWindows())
            {
                var tooLongControl = Path.Combine(root, new string('x', 120) + ".sock");
                await using var probeControl = new HostShareControl(customStateDir);
                var failDiag = await probeControl.StartAsync(new HostShareStartOptions(ControlSocketPath: tooLongControl), ct);
                Assert.False(failDiag.Succeeded);
                Assert.Equal("Error", failDiag.State);
                Assert.NotNull(failDiag.Error);
                Assert.NotNull(failDiag.Remediation);
            }

            // Wire RemoteHostServer and inspect IHostShareRpc over JSON-RPC
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var acceptTask = listener.AcceptTcpClientAsync(ct);
            using var clientTcp = new TcpClient();
            await clientTcp.ConnectAsync(IPAddress.Loopback, port, ct);
            using var serverTcp = await acceptTask;
            listener.Stop();

            var server = new RemoteHostServer(new RemoteHostServerOptions(null), backend);
            using var serveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var serveTask = Task.Run(() => server.ServeAsync(serverTcp.GetStream(), serveCts.Token), ct);
            using var channel = JsonRpcChannel.Connect(clientTcp.GetStream(), HostRpcFormatter.CreateJson());
            var hostRpc = channel.AttachGenerated<IHostRpc>();
            var hello = await hostRpc.HelloAsync(new HostHelloRequest(null, HostProtocol.Version, "share-test"), ct);
            Assert.True(hello.Ok);
            Assert.Contains(HostShareProtocol.Capability, hello.Capabilities!);

            var shareRpc = channel.AttachGenerated<IHostShareRpc>();
            var status = await shareRpc.StatusAsync(ct);
            Assert.False(status.Enabled);
            Assert.Equal("Stopped", status.State);
            Assert.Equal("loopback", status.ListenScope);
            Assert.Empty(status.ListenAddresses);

            await serveCts.CancelAsync();
            try { await serveTask; } catch (OperationCanceledException) { }
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public async Task HostShareCli_StatusEnableDisableRoundtrip()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-cli");
        try
        {
            var home = new HarnessHome(root);
            await File.WriteAllTextAsync(home.SettingsFile, "logging:\n  file: false\n", ct);

            var initial = await RunCliJsonAsync<HostShareStatusDto>(home, ["status", "--json"], HostShareProtocolJsonContext.Default.HostShareStatusDto, ct);
            Assert.False(initial.Enabled);
            Assert.Equal("Stopped", initial.State);
            Assert.Equal("loopback", initial.ListenScope);

            var enabled = await RunCliJsonAsync<HostShareStatusDto>(home, ["enable", "--lan", "--json"], HostShareProtocolJsonContext.Default.HostShareStatusDto, ct);
            Assert.True(enabled.Enabled);
            Assert.Equal("lan", enabled.ListenScope);
            Assert.Equal(64, enabled.NodeId.Length);
            Assert.True(HarnessSettings.Load(home).HostShare?.Enabled);
            Assert.Equal("lan", HarnessSettings.Load(home).HostShare?.ListenScope);

            var afterEnable = await RunCliJsonAsync<HostShareStatusDto>(home, ["status", "--json"], HostShareProtocolJsonContext.Default.HostShareStatusDto, ct);
            Assert.True(afterEnable.Enabled);
            Assert.Equal("lan", afterEnable.ListenScope);

            var disabled = await RunCliJsonAsync<HostShareStatusDto>(home, ["disable", "--json"], HostShareProtocolJsonContext.Default.HostShareStatusDto, ct);
            Assert.False(disabled.Enabled);
            Assert.False(HarnessSettings.Load(home).HostShare?.Enabled);

            var createdSpace = await RunCliJsonAsync<HostShareSpaceDto>(home, ["space-create", "cli-space", "--json"], HostShareProtocolJsonContext.Default.HostShareSpaceDto, ct);
            Assert.Equal("cli-space", createdSpace.Name);
            var spaces = await RunCliJsonAsync<IReadOnlyList<HostShareSpaceDto>>(home, ["spaces", "--json"], HostShareProtocolJsonContext.Default.IReadOnlyListHostShareSpaceDto, ct);
            Assert.Single(spaces);
            var invite = await RunCliJsonAsync<HostShareInviteResult>(home, ["invite", createdSpace.SpaceId, "--cap", "files-read,exec", "--root", root, "--ttl", "600", "--json"], HostShareProtocolJsonContext.Default.HostShareInviteResult, ct);
            Assert.Equal(createdSpace.SpaceId, invite.SpaceId);
            var peers = await RunCliJsonAsync<IReadOnlyList<HostSharePeerDto>>(home, ["peers", "--json"], HostShareProtocolJsonContext.Default.IReadOnlyListHostSharePeerDto, ct);
            Assert.Empty(peers);
            var revokedAll = await RunCliJsonAsync<HostShareRevokeResult>(home, ["revoke-all", createdSpace.SpaceId, "--json"], HostShareProtocolJsonContext.Default.HostShareRevokeResult, ct);
            Assert.Equal(0, revokedAll.RevokedSpaces);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 20000)]
    public async Task HarnessRemoteHostBackend_AutoStartsOnlyWhenEnabled_AndObservesShutdown()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-enabled");
        var customStateDir = Path.Combine(root, "share-state");
        try
        {
            var home = new HarnessHome(root);
            await File.WriteAllTextAsync(home.SettingsFile, "logging:\n  file: false\nhost_share:\n  enabled: true\n  listen_scope: loopback\n", ct);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, root, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            app.Ctx.SetOwn("hostShareStateDirectory", customStateDir);

            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, HostPtyDaemonForTests.Unused, ct);
            Assert.Equal("Running", backend.ShareControl.State);
            Assert.NotNull(backend.ShareControl.Current);
            Assert.Equal(IPAddress.Loopback, backend.ShareControl.Current!.LocalEndPoint!.Address);

            var restartDiag = await backend.ShareControl.RestartAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            Assert.True(restartDiag.Succeeded);
            Assert.Equal("Running", backend.ShareControl.State);

            var runtime = backend.ShareControl.Current!;
            await runtime.StopAsync(ct);
            await WaitForAsync(() => backend.ShareControl.State == "Stopped" && backend.ShareControl.Current is null, ct);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private static async Task<T> RunCliJsonAsync<T>(
        HarnessHome home,
        string[] args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await HostShareCli.RunAsync(home, args, cancellationToken, stdout, stderr);
        Assert.True(exitCode == 0, $"CLI failed ({exitCode}): {stderr}");
        return JsonSerializer.Deserialize(stdout.ToString().Trim(), typeInfo)!;
    }

    private static async Task<string> ReadAllTextAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken);
        return Encoding.UTF8.GetString(memory.ToArray());
    }

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
            await Task.Delay(10, cancellationToken);
        Assert.True(condition(), "condition was not met in time");
    }
}
