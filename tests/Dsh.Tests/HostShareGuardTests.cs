using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Host;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;
using StreamJsonRpc;

namespace Dsh.Tests;

/** Verifies centralized RemoteHostServer single-point HostShare authorization, confinement, scrubbing, and immediate revocation. */
public sealed class HostShareGuardTests
{
    [Fact(Timeout = 30000)]
    public async Task RemoteHostServer_EnforcesCapabilities_BlacklistRules_OwnerOnlyRestrictions_AndSymlinkEscapeRejection()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-guard-host");
        var dirB = TempTree.CreateDirectory("share-guard-b");
        var dirC = TempTree.CreateDirectory("share-guard-c");
        var workspace = TempTree.CreateDirectory("share-guard-work");
        var outside = TempTree.CreateDirectory("share-guard-outside");
        try
        {
            var secretInRoot = Path.Combine(workspace, "secret.txt");
            var publicInRoot = Path.Combine(workspace, "public.txt");
            var outsideFile = Path.Combine(outside, "outside.txt");
            await File.WriteAllTextAsync(secretInRoot, "top-secret", ct);
            await File.WriteAllTextAsync(publicInRoot, "public-ok", ct);
            await File.WriteAllTextAsync(outsideFile, "do-not-leak", ct);

            var home = new HarnessHome(root);
            await File.WriteAllTextAsync(
                home.SettingsFile,
                $"""
                logging:
                  file: false
                host_share:
                  enabled: true
                  listen_scope: loopback
                safety:
                  autoApprove: true
                  blacklist:
                    deny-secret-file:
                      path: "{secretInRoot.Replace("\\", "\\\\")}"
                      intent: read
                    deny-rm-rf:
                      args:
                        command: "rm -rf"
                """,
                ct);

            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, root, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            app.Ctx.SetOwn("hostShareStateDirectory", Path.Combine(root, "share-state"));
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, HostPtyDaemonForTests.Unused, ct);

            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            using var idC = HostShareIdentity.LoadOrCreate(dirC);
            var idA = backend.ShareControl.Identity;
            var space = backend.ShareControl.Store.CreateSpace(idA, "guarded");
            var (_, tokenB) = backend.ShareControl.Store.CreateInvitation(
                idA, space.SpaceId, HostShareCapabilities.FilesRead | HostShareCapabilities.FilesWrite | HostShareCapabilities.Shell,
                [workspace], TimeSpan.FromMinutes(10));
            var (_, tokenC) = backend.ShareControl.Store.CreateInvitation(
                idA, space.SpaceId, HostShareCapabilities.FilesRead, [workspace], TimeSpan.FromMinutes(10));

            var server = new RemoteHostServer(new RemoteHostServerOptions("owner-token"), backend);
            await using var connB = await ConnectScopedAsync(server, HostShareIdentity.SignHelloAuth(idB, space.SpaceId, tokenB), "peer-b", ct);
            await using var connC = await ConnectScopedAsync(server, HostShareIdentity.SignHelloAuth(idC, space.SpaceId, tokenC), "peer-c", ct);

            // Allowed baseline file CRUD & chunked transfer over existing host.file.* / host.fs.*
            var subDir = Path.Combine(workspace, "sub");
            await connB.Client.Files.CreateDirectoryAsync(subDir, ct);
            var remoteFile = Path.Combine(subDir, "hello.txt");
            await connB.Client.Files.WriteFileAsync(remoteFile, "hello-scoped"u8.ToArray(), ct);
            Assert.Equal("hello-scoped"u8.ToArray(), await connB.Client.Files.ReadFileAsync(remoteFile, ct));
            Assert.Equal("public-ok"u8.ToArray(), await connC.Client.Files.ReadFileAsync(publicInRoot, ct));

            // PermissionRules blacklist & outside roots blocked over standard host.* RPC
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Files.ReadFileAsync(secretInRoot, ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Files.ReadFileAsync(outsideFile, ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Files.ReadFileAsync(home.SettingsFile, ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Pty.StartPtyAsync(new("rm", ["-rf", "/tmp/x"], workspace), ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Pty.StartPtyAsync(new("echo", ["hi"], outside), ct));

            // Symlink root-escape rejection
            if (!OperatingSystem.IsWindows())
            {
                var fileLink = Path.Combine(workspace, "escape-link.txt");
                var dirLink = Path.Combine(workspace, "escape-dir");
                File.CreateSymbolicLink(fileLink, outsideFile);
                Directory.CreateSymbolicLink(dirLink, outside);
                await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Files.ReadFileAsync(fileLink, ct));
                await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Files.WriteFileAsync(fileLink, "pwn"u8.ToArray(), ct));
                await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Files.ListDirectoryAsync(dirLink, ct));
                await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Pty.StartPtyAsync(new("pwd", [], dirLink), ct));
            }

            // Missing capability denial on Peer C (FilesRead only)
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connC.Client.Files.WriteFileAsync(publicInRoot, "nope"u8.ToArray(), ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connC.Client.Pty.StartPtyAsync(new("echo", ["nope"], workspace), ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connC.Client.ListSessionsAsync(ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connC.Client.Agent.AgentCatalogAsync(ct));

            // Scoped peers cannot call owner-only admin domains (notifications/plugins/host.share mutations)
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Notifications.ListNotificationsAsync(new(), ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Plugins.ListPluginsAsync(ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Share.DisableAsync(ct));
            await Assert.ThrowsAnyAsync<RemoteInvocationException>(() => connB.Client.Share.CreateSpaceAsync(new("rogue"), ct));
        }
        finally
        {
            TempTree.Delete(root);
            TempTree.Delete(dirB);
            TempTree.Delete(dirC);
            TempTree.Delete(workspace);
            TempTree.Delete(outside);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task RemoteHostServer_ScrubsScopedPtyEnvironment_AndStopsScopedPtyImmediatelyOnRevoke()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-pty-host");
        var dirB = TempTree.CreateDirectory("share-pty-b");
        var workspace = TempTree.CreateDirectory("share-pty-work");
        const string keyVar = "HOSTSHARE_TEST_API_KEY";
        const string dshVar = "DSH_HOSTSHARE_SCRUB_TEST";
        Environment.SetEnvironmentVariable(keyVar, "secret-val");
        Environment.SetEnvironmentVariable(dshVar, "dsh-val");
        try
        {
            var fakeBackend = new RecordingPtyShareBackend(root);
            await fakeBackend.Control.StartAsync(new HostShareStartOptions(ListenScope: "loopback"), ct);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            var idA = fakeBackend.Control.Identity;
            var space = fakeBackend.Control.Store.CreateSpace(idA, "pty-space");
            var (_, tokenB) = fakeBackend.Control.Store.CreateInvitation(
                idA, space.SpaceId, HostShareCapabilities.Shell, [workspace], TimeSpan.FromMinutes(10));

            var server = new RemoteHostServer(new RemoteHostServerOptions(null), fakeBackend);
            await using var connB = await ConnectScopedAsync(server, HostShareIdentity.SignHelloAuth(idB, space.SpaceId, tokenB), "peer-b", ct);

            var ptyId = await connB.Client.Pty.StartPtyAsync(
                new RemotePtyStartRequest("sh", ["-c", "sleep 10"], Environment: new Dictionary<string, string> { ["INJECTED_KEY"] = "bad", ["SAFE_ARG"] = "ok" }),
                ct);
            Assert.Single(fakeBackend.StartedPtys);
            var recorded = fakeBackend.StartedPtys[0];
            Assert.Equal(Path.GetFullPath(workspace), Path.GetFullPath(recorded.WorkingDirectory));
            Assert.True(recorded.Environment.ContainsKey(keyVar) && recorded.Environment[keyVar] is null);
            Assert.True(recorded.Environment.ContainsKey(dshVar) && recorded.Environment[dshVar] is null);
            Assert.False(recorded.Environment.ContainsKey("INJECTED_KEY"));
            Assert.Equal("ok", recorded.Environment["SAFE_ARG"]);

            // Revoke peer: active connection closes and owned PTY is stopped immediately
            fakeBackend.Control.Current!.RevokePeer(space.SpaceId, idB.NodeId);
            await connB.Client.WhenClosed.WaitAsync(ct);
            await fakeBackend.PtyStopped.Task.WaitAsync(ct);
            Assert.Contains(ptyId, fakeBackend.StoppedPtys);

            await fakeBackend.Control.DisposeAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(keyVar, null);
            Environment.SetEnvironmentVariable(dshVar, null);
            TempTree.Delete(root);
            TempTree.Delete(dirB);
            TempTree.Delete(workspace);
        }
    }

    [Fact]
    public void Guard_ScrubsSensitiveEnvironmentVariables()
    {
        var psi = new ProcessStartInfo("echo");
        psi.Environment["DSH_TEST_INTERNAL"] = "1";
        psi.Environment["MSBUILD_NODE_ENV"] = "1";
        psi.Environment["DOTNET_CLI_HOME"] = "1";
        psi.Environment["MY_SECRET_KEY"] = "1";
        psi.Environment["AUTH_TOKEN_XYZ"] = "1";
        psi.Environment["DB_PASSWORD"] = "1";
        psi.Environment["SAFE_PUBLIC_VAR"] = "keep-me";
        HostShareGuard.ScrubProcessStartInfo(psi, new Dictionary<string, string?> { ["INJECTED_KEY"] = "bad", ["SAFE_ARG"] = "ok" });

        Assert.False(psi.Environment.ContainsKey("DSH_TEST_INTERNAL"));
        Assert.False(psi.Environment.ContainsKey("MSBUILD_NODE_ENV"));
        Assert.False(psi.Environment.ContainsKey("DOTNET_CLI_HOME"));
        Assert.False(psi.Environment.ContainsKey("MY_SECRET_KEY"));
        Assert.False(psi.Environment.ContainsKey("AUTH_TOKEN_XYZ"));
        Assert.False(psi.Environment.ContainsKey("DB_PASSWORD"));
        Assert.False(psi.Environment.ContainsKey("INJECTED_KEY"));
        Assert.Equal("keep-me", psi.Environment["SAFE_PUBLIC_VAR"]);
        Assert.Equal("ok", psi.Environment["SAFE_ARG"]);
    }

    [Fact(Timeout = 30000)]
    public async Task PluginCatalog_RegistersZeroHostShareTools()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-no-tools");
        try
        {
            var home = new HarnessHome(root);
            await File.WriteAllTextAsync(home.SettingsFile, "logging:\n  file: false\n", ct);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, root, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);

            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
            Assert.DoesNotContain(tools.All(), d => d.Name.StartsWith("host_share_", StringComparison.Ordinal));
            Assert.Null(app.Composition!.Find("@deepseek-ai/dsh-tool-host-share"));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private static async Task<ScopedClientHandle> ConnectScopedAsync(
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
        return new(client, clientTcp, serverTcp, serveCts, serveTask);
    }

    private sealed class ScopedClientHandle(
        RemoteHostClient client, TcpClient clientTcp, TcpClient serverTcp, CancellationTokenSource serveCts, Task serveTask) : IAsyncDisposable
    {
        public RemoteHostClient Client { get; } = client;
        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            clientTcp.Dispose();
            serverTcp.Dispose();
            await serveCts.CancelAsync();
            try { await serveTask; } catch (OperationCanceledException) { }
            serveCts.Dispose();
        }
    }

    private sealed class RecordingPtyShareBackend(string stateDirectory) : IRemoteHostBackend, IRemotePtyBackend, IRemoteShareBackend, IRemoteSessionBackend
    {
        public record StartedPty(string Id, string WorkingDirectory, IReadOnlyDictionary<string, string?> Environment);

        public HostShareControl Control { get; } = new(stateDirectory);
        public List<StartedPty> StartedPtys { get; } = [];
        public List<string> StoppedPtys { get; } = [];
        public TaskCompletionSource PtyStopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HostPendingDecisions Pending { get; } = new();
        public HostSessionRegistry Sessions { get; } = HostSessionRegistry.OpenAsync(Path.Combine(stateDirectory, "sessions.json"), new HostPendingDecisions(), CancellationToken.None).GetAwaiter().GetResult();
        public IRemoteSessionBackend Session => this;
        public Task<HostInfo> InfoAsync(CancellationToken ct) => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", ""));
        public IRemoteAgentBackend? Agent => null;
        public IRemotePtyBackend? Pty => this;
        public HostFileSystem? Files => null;
        public HostGitService? Git => null;
        public HostNotificationCenter? Notifications => null;
        public IRemoteSessionEditingBackend? SessionEditing => null;
        public IRemotePluginsBackend? Plugins => null;
        public IRemoteNetworkBackend? Network => null;
        public IRemoteShareBackend? Share => this;

        HostShareControl IRemoteShareBackend.Control => Control;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken ct) => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken ct) => throw new NotSupportedException();
        public Task InterruptAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> StartPtyAsync(RemotePtyStartRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> StartScopedPtyAsync(RemotePtyStartRequest request, string workingDirectory, IReadOnlyDictionary<string, string?> environmentOverrides, CancellationToken ct)
        {
            var id = $"pty-{StartedPtys.Count + 1}";
            StartedPtys.Add(new(id, workingDirectory, environmentOverrides));
            return Task.FromResult(id);
        }
        public Task WritePtyAsync(string ptyId, byte[] data, CancellationToken ct) => Task.CompletedTask;
        public Task ResizePtyAsync(string ptyId, int columns, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task StopPtyAsync(string ptyId, CancellationToken ct) { StoppedPtys.Add(ptyId); PtyStopped.TrySetResult(); return Task.CompletedTask; }
        public Task<RemoteHostStream<RemotePtyOutput>> AttachPtyAsync(string ptyId, CancellationToken ct) => throw new NotSupportedException();

        public Task<HostShareStatusDto> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareStatusDto> EnableAsync(HostShareEnableRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareStatusDto> DisableAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareSpaceDto> CreateSpaceAsync(HostShareSpaceCreateRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostShareSpaceDto>> ListSpacesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<HostShareSpaceDto>>([.. Control.Store.ListSpaces().Select(s => new HostShareSpaceDto(s.SpaceId, s.Name, s.OwnerNodeId, s.Generation, s.ChainHash, [], s.PrevChainHash, s.OwnerSignature))]);
        public Task<HostShareInviteResult> CreateInviteAsync(HostShareInviteRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareSpaceDto> JoinAsync(HostShareJoinRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<HostSharePeerDto>> ListPeersAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareRevokeResult> RevokePeerAsync(HostShareRevokeRequest r, CancellationToken ct) => throw new NotSupportedException();
        public Task<HostShareRevokeResult> RevokeAllAsync(HostShareRevokeAllRequest r, CancellationToken ct) => throw new NotSupportedException();
    }
}
