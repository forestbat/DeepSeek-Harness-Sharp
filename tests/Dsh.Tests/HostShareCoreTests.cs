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

    [Fact(Timeout = 30000)]
    public async Task ScopedHelloAuth_AuthenticatesPeerOverRemoteHostServer_AndRejectsDisabledForgedOrReplayedHello()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-auth-a");
        var dirB = TempTree.CreateDirectory("share-auth-b");
        var dirC = TempTree.CreateDirectory("share-auth-c");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            using var idC = HostShareIdentity.LoadOrCreate(dirC);
            var control = new HostShareControl(dirA);
            var space = control.Store.CreateSpace(idA, "auth-space");
            var (_, inviteToken) = control.Store.CreateInvitation(idA, space.SpaceId, HostShareCapabilities.FilesRead, [dirA], TimeSpan.FromMinutes(10));
            var backend = new ScopedFakeBackend(control);
            var server = new RemoteHostServer(new RemoteHostServerOptions("owner-secret"), backend);

            // Disabled by default: scoped peer hello must fail with an actionable enable hint
            var disabledError = await ConnectExpectingRejectionAsync(server, HostShareIdentity.SignHelloAuth(idB, space.SpaceId, inviteToken), ct);
            Assert.Contains("dsharp host share enable", disabledError.Message, StringComparison.Ordinal);

            await control.StartAsync(new HostShareStartOptions(ListenScope: "loopback"), ct);
            Assert.Equal("Running", control.State);
            Assert.Empty(control.LastDiagnostics.ListenAddresses);

            // Tampered signature rejected
            var badSigAuth = HostShareIdentity.SignHelloAuth(idB, space.SpaceId, inviteToken);
            badSigAuth = badSigAuth with { SignatureHex = new string('0', 128) };
            await ConnectExpectingRejectionAsync(server, badSigAuth, ct);

            // Non-member without invite rejected
            await ConnectExpectingRejectionAsync(server, HostShareIdentity.SignHelloAuth(idC, space.SpaceId), ct);

            // Valid invite redemption + hello authentication over standard JsonRpcChannel
            var goodAuth = HostShareIdentity.SignHelloAuth(idB, space.SpaceId, inviteToken);
            var (clientB, cleanupB) = await ConnectScopedAsync(server, goodAuth, "peer-b", ct);
            await using (cleanupB)
            {
                var spaces = await clientB.ListShareSpacesAsync(ct);
                var fetched = Assert.Single(spaces);
                Assert.Equal(space.SpaceId, fetched.SpaceId);
                Assert.Equal(1, control.Leases.ActiveLeaseCount);
                Assert.Contains(idB.NodeId, control.Leases.ConnectedPeerIds());
            }

            // Replayed nonce rejected
            await ConnectExpectingRejectionAsync(server, goodAuth, ct);
            await control.DisposeAsync();
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
            TempTree.Delete(dirC);
        }
    }

    [Fact(Timeout = 30000)]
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

            var leasesA = new HostShareLeaseTracker();
            await using var rtA = new HostShareRuntime(dirA, idA, storeA, leasesA);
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
                TimeSpan.FromMinutes(10));

            var authB = rtA.AuthenticateHello(HostShareIdentity.SignHelloAuth(idB, space.SpaceId, token), "node-b", ct);
            using var leaseB = authB.Lease;
            var joined = storeA.GetSpace(space.SpaceId)!;
            Assert.Equal(2, joined.Generation);
            Assert.Equal(space.ChainHash, joined.PrevChainHash);
            Assert.True(HostShareSpaceSigner.VerifySpace(joined));
            storeB.AcceptJoinedSpace(joined, idA.NodeId, idB.NodeId);
            Assert.NotNull(storeB.GetAuthorizedMember(space.SpaceId, idB.NodeId));

            var gen3 = HostShareSpaceSigner.SignSpace(idA, space.SpaceId, "team-alpha", 3, joined.ChainHash, [.. joined.Members]);
            Assert.True(storeB.ApplySpaceSync(gen3, idA.NodeId).Accepted);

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
                gen3.ChainHash,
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
                var nodeId = $"{i + 1:x64}";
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

    [Fact(Timeout = 30000)]
    public async Task LiveLeases_CancelImmediatelyOnRevokePeerAndRevokeAll()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-lease-a");
        var dirB = TempTree.CreateDirectory("share-lease-b");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            var control = new HostShareControl(dirA);
            await control.StartAsync(new HostShareStartOptions(ListenScope: "loopback"), ct);
            var server = new RemoteHostServer(new RemoteHostServerOptions(null), new ScopedFakeBackend(control));

            var space = control.Store.CreateSpace(idA, "lease-space");
            var (_, token1) = control.Store.CreateInvitation(idA, space.SpaceId, HostShareCapabilities.All, [dirA], TimeSpan.FromMinutes(10));

            var (client1, cleanup1) = await ConnectScopedAsync(server, HostShareIdentity.SignHelloAuth(idB, space.SpaceId, token1), "peer-b", ct);
            await using (cleanup1)
            {
                Assert.Equal(1, control.Leases.ActiveLeaseCount);
                var revokeResult = control.Current!.RevokePeer(space.SpaceId, idB.NodeId);
                Assert.Equal(1, revokeResult.RevokedSpaces);
                Assert.Equal(1, revokeResult.CancelledLeases);
                await client1.WhenClosed.WaitAsync(ct);
                await WaitForAsync(() => control.Leases.ActiveLeaseCount == 0, ct);
            }

            // Second round via RevokeAll
            var (_, token2) = control.Store.CreateInvitation(idA, space.SpaceId, HostShareCapabilities.All, [dirA], TimeSpan.FromMinutes(10));
            var (client2, cleanup2) = await ConnectScopedAsync(server, HostShareIdentity.SignHelloAuth(idB, space.SpaceId, token2), "peer-b", ct);
            await using (cleanup2)
            {
                Assert.Equal(1, control.Leases.ActiveLeaseCount);
                var revokeAllResult = control.Current!.RevokeAll(space.SpaceId);
                Assert.Equal(1, revokeAllResult.CancelledLeases);
                await client2.WhenClosed.WaitAsync(ct);
                await WaitForAsync(() => control.Leases.ActiveLeaseCount == 0, ct);
            }

            await control.DisposeAsync();
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
        }
    }

    [Fact(Timeout = 30000)]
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

            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, ct);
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
            await using var link = await MultiplexedRpcLink.DialAsync(
                clientTcp.GetStream(), HostRpcFormatter.CreateJson(), contracts: [], methods: [], ct);
            var channel = link.Channel;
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

            // Verify CLI invite --endpoint + join --endpoint round-trip over RemoteHostListener
            var peerRoot = TempTree.CreateDirectory("share-cli-peer");
            try
            {
                var directInvite = await RunCliJsonAsync<HostShareInviteResult>(
                    home,
                    ["invite", createdSpace.SpaceId, "--cap", "files-read", "--root", root, "--endpoint", "127.0.0.1:1", "--json"],
                    HostShareProtocolJsonContext.Default.HostShareInviteResult,
                    ct);
                var peerHome = new HarnessHome(peerRoot);
                await File.WriteAllTextAsync(peerHome.SettingsFile, "logging:\n  file: false\n", ct);
                await using var hostControl = new HostShareControl(Path.Combine(home.HostPath, "share"));
                await hostControl.StartAsync(new HostShareStartOptions(ListenScope: "loopback"), ct);
                var listenerBackend = new ScopedFakeBackend(hostControl);
                var hostServer = new RemoteHostServer(new RemoteHostServerOptions("listen-secret"), listenerBackend);
                var bound = new TaskCompletionSource<IPEndPoint>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var listenCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var listenTask = Task.Run(() => RemoteHostListener.ServeEndpointAsync(hostServer, new IPEndPoint(IPAddress.Loopback, 0), ep =>
                {
                    bound.TrySetResult(ep);
                    return Task.CompletedTask;
                }, listenCts.Token), ct);
                var endpoint = await bound.Task.WaitAsync(ct);

                var joinedSpace = await RunCliJsonAsync<HostShareSpaceDto>(
                    peerHome,
                    ["join", directInvite.InviteToken, "--endpoint", endpoint.ToString(), "--name", "cli-peer", "--json"],
                    HostShareProtocolJsonContext.Default.HostShareSpaceDto,
                    ct);
                Assert.Equal(createdSpace.SpaceId, joinedSpace.SpaceId);
                Assert.Contains(joinedSpace.Members, m => m.ExposedRoots.Contains(root, StringComparer.Ordinal));

                await listenCts.CancelAsync();
                try { await listenTask; } catch (OperationCanceledException) { }
            }
            finally
            {
                TempTree.Delete(peerRoot);
            }
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 30000)]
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

            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, ct);
            Assert.Equal("Running", backend.ShareControl.State);
            Assert.NotNull(backend.ShareControl.Current);
            Assert.Empty(backend.ShareControl.LastDiagnostics.ListenAddresses);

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

    private static async Task<(RemoteHostClient Client, IAsyncDisposable Cleanup)> ConnectScopedAsync(
        RemoteHostServer server, HostShareHelloAuth auth, string clientName, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = listener.AcceptTcpClientAsync(ct);
        var clientTcp = new TcpClient();
        await clientTcp.ConnectAsync(IPAddress.Loopback, port, ct);
        var serverTcp = await acceptTask;
        listener.Stop();

        var serveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serveTask = Task.Run(() => server.ServeAsync(serverTcp.GetStream(), serveCts.Token), ct);
        var client = await RemoteHostClient.ConnectAsync(clientTcp.GetStream(), token: null, clientName, auth, ct);
        var cleanup = new ScopedConnectionCleanup(client, clientTcp, serverTcp, serveCts, serveTask);
        return (client, cleanup);
    }

    private static async Task<IOException> ConnectExpectingRejectionAsync(RemoteHostServer server, HostShareHelloAuth auth, CancellationToken ct)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = listener.AcceptTcpClientAsync(ct);
        using var clientTcp = new TcpClient();
        await clientTcp.ConnectAsync(IPAddress.Loopback, port, ct);
        using var serverTcp = await acceptTask;
        listener.Stop();

        using var serveCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serveTask = Task.Run(() => server.ServeAsync(serverTcp.GetStream(), serveCts.Token), ct);
        try
        {
            return await Assert.ThrowsAsync<IOException>(() =>
                RemoteHostClient.ConnectAsync(clientTcp.GetStream(), token: null, "peer", auth, ct));
        }
        finally
        {
            await serveCts.CancelAsync();
            try { await serveTask; } catch (OperationCanceledException) { }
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

    private static async Task WaitForAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
            await Task.Delay(10, cancellationToken);
        Assert.True(condition(), "condition was not met in time");
    }

    private sealed class ScopedConnectionCleanup(
        RemoteHostClient client, TcpClient clientTcp, TcpClient serverTcp, CancellationTokenSource serveCts, Task serveTask) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await client.DisposeAsync();
            clientTcp.Dispose();
            serverTcp.Dispose();
            await serveCts.CancelAsync();
            try { await serveTask; } catch (OperationCanceledException) { }
            serveCts.Dispose();
        }
    }

    private sealed class ScopedFakeBackend(HostShareControl control) : IRemoteHostBackend, IRemoteShareBackend, IRemoteSessionBackend
    {
        public HostPendingDecisions Pending { get; } = new();
        public HostSessionRegistry Sessions { get; } = HostSessionRegistry.OpenAsync(Path.Combine(control.StateDirectory, "sessions.json"), new HostPendingDecisions(), CancellationToken.None).GetAwaiter().GetResult();
        public IRemoteSessionBackend Session => this;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", ""));
        public IRemoteAgentBackend? Agent => null;
        public IRemotePtyBackend? Pty => null;
        public HostFileSystem? Files => null;
        public HostGitService? Git => null;
        public HostNotificationCenter? Notifications => null;
        public IRemoteSessionEditingBackend? SessionEditing => null;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => null;
        public IRemoteShareBackend? Share => this;

        HostShareControl IRemoteShareBackend.Control => control;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken ct) => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken ct) => throw new NotSupportedException();
        public Task InterruptAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareStatusDto> StatusAsync(CancellationToken ct) => Task.FromResult(new HostShareStatusDto(control.Current is not null, control.State, control.Identity.NodeId, "loopback", [], control.Store.SpaceCount, control.Store.PeerCount, control.Leases.ActiveLeaseCount));
        public Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareStatusDto> DisableAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest r, CancellationToken ct) => throw new NotSupportedException();
    }
}

