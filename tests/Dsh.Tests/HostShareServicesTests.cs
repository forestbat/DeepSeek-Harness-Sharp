using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Host;
using Dsh.Llm;
using Dsh.RemoteHost.Share;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class HostShareServicesTests
{
    [Fact(Timeout = 30000)]
    public async Task AllEightServices_WorkEndToEndOverEncryptedLoopbackSession()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-svc-a");
        var dirB = TempTree.CreateDirectory("share-svc-b");
        var workspace = TempTree.CreateDirectory("share-svc-work");
        var localScratch = TempTree.CreateDirectory("share-svc-local");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            var storeA = HostShareStore.LoadOrCreate(dirA);
            var storeB = HostShareStore.LoadOrCreate(dirB);

            var agentEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var rtA = new HostShareRuntime(dirA, idA, storeA, new HostShareLeaseTracker());
            await using var svcA = HostShareServices.Attach(
                rtA,
                agentExecutor: async (inv, token) =>
                {
                    agentEntered.TrySetResult();
                    if (inv.Prompt.Contains("wait", StringComparison.Ordinal))
                        await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return $"agent-done:{inv.Prompt}:{inv.SpaceId}";
                });
            using var hostSvcReg = svcA.RegisterService(
                "echo-host",
                "Echo hosted service",
                (argsJson, _) => Task.FromResult($"host-reply:{argsJson ?? "{}"}"));

            await using var rtB = new HostShareRuntime(dirB, idB, storeB, new HostShareLeaseTracker());

            var diagA = await rtA.TryStartWithStatusAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            Assert.True(diagA.Succeeded);

            var space = storeA.CreateSpace(idA, "svc-space");
            var (_, token) = storeA.CreateInvitation(
                idA, space.SpaceId, HostShareCapabilities.All, [workspace], TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            await rtB.RedeemInviteAsync(token, "peer-b", ct);

            await using var session = await rtB.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, ct);

            // 1. files
            var subDir = Path.Combine(workspace, "sub");
            await rtB.FilesMkdirAsync(session, space.SpaceId, subDir, ct);
            var filePath = Path.Combine(subDir, "hello.txt");
            await rtB.FilesWriteAsync(session, space.SpaceId, filePath, textContent: "hello-host-share", cancellationToken: ct);
            var read = await rtB.FilesReadAsync(session, space.SpaceId, filePath, cancellationToken: ct);
            Assert.Equal("hello-host-share", read.TextContent);
            var stat = await rtB.FilesStatAsync(session, space.SpaceId, filePath, ct);
            Assert.True(stat.Stat!.Exists);
            Assert.False(stat.Stat.IsDirectory);
            var listed = await rtB.FilesListAsync(session, space.SpaceId, subDir, ct);
            Assert.Contains(listed.Entries!, e => e.Name == "hello.txt");

            // 2. chunked transfer
            var payload = RandomNumberGenerator.GetBytes(200_000);
            var remoteBig = Path.Combine(workspace, "blob.bin");
            await using (var uploadSrc = new MemoryStream(payload))
            {
                var up = await rtB.UploadFileAsync(session, space.SpaceId, remoteBig, uploadSrc, overwrite: true, chunkSize: 16_384, cancellationToken: ct);
                Assert.Equal(payload.Length, up.TotalBytes);
            }
            await using (var downloadDst = new MemoryStream())
            {
                var down = await rtB.DownloadFileAsync(session, space.SpaceId, remoteBig, downloadDst, chunkSize: 16_384, cancellationToken: ct);
                Assert.Equal(payload.Length, down.TotalBytes);
                Assert.Equal(payload, downloadDst.ToArray());
            }
            await rtB.FilesDeleteAsync(session, space.SpaceId, remoteBig, cancellationToken: ct);
            Assert.False((await rtB.FilesStatAsync(session, space.SpaceId, remoteBig, ct)).Stat!.Exists);

            // 3. exec (+ sensitive env scrubbing check)
            const string testKeyVar = "HOSTSHARE_TEST_API_KEY";
            const string testDshVar = "DSH_HOSTSHARE_SCRUB_TEST";
            Environment.SetEnvironmentVariable(testKeyVar, "secret-val");
            Environment.SetEnvironmentVariable(testDshVar, "dsh-val");
            try
            {
                var execCmd = OperatingSystem.IsWindows()
                    ? $"echo %HOSTSHARE_TEST_API_KEY%:%DSH_HOSTSHARE_SCRUB_TEST%:ok"
                    : "printf '%s:%s:ok' \"${HOSTSHARE_TEST_API_KEY:-}\" \"${DSH_HOSTSHARE_SCRUB_TEST:-}\"";
                var execRes = await rtB.ExecAsync(session, space.SpaceId, execCmd, cancellationToken: ct);
                Assert.Equal(0, execRes.ExitCode);
                if (OperatingSystem.IsWindows())
                {
                    Assert.DoesNotContain("secret-val", execRes.Stdout, StringComparison.Ordinal);
                    Assert.DoesNotContain("dsh-val", execRes.Stdout, StringComparison.Ordinal);
                }
                else
                {
                    Assert.Equal("::ok", execRes.Stdout);
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(testKeyVar, null);
                Environment.SetEnvironmentVariable(testDshVar, null);
            }
            var quotedRes = await rtB.ExecAsync(session, space.SpaceId, "echo \"quoted-ok\"", cancellationToken: ct);
            Assert.Equal(0, quotedRes.ExitCode);
            Assert.Contains("quoted-ok", quotedRes.Stdout, StringComparison.Ordinal);

            // 4. shell (Dsh.Pty interactive session + resize + I/O)
            if (!OperatingSystem.IsWindows())
            {
                await using var shell = await rtB.OpenShellAsync(
                    session, space.SpaceId, new HostShareShellOpenRequest("/bin/sh", [], workspace, 80, 24), ct);
                await shell.ResizeAsync(30, 100, ct);
                await shell.WriteTextAsync("echo PTY_READY_OK\nexit\n", ct);
                var ptyOutput = await ReadShellTextAsync(shell, "PTY_READY_OK", ct);
                Assert.Contains("PTY_READY_OK", ptyOutput, StringComparison.Ordinal);
            }

            // 5. proxy (bidirectional TCP tunnel via local forwarder)
            var echoListener = new TcpListener(IPAddress.Loopback, 0);
            echoListener.Start();
            var echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;
            var echoServerTask = Task.Run(async () =>
            {
                using var serverTcp = await echoListener.AcceptTcpClientAsync(ct);
                await using var net = serverTcp.GetStream();
                var buf = new byte[256];
                var n = await net.ReadAsync(buf, ct);
                if (n > 0) await net.WriteAsync(buf.AsMemory(0, n), ct);
            }, ct);
            await using (var forwarder = rtB.StartPortForwarder(session, space.SpaceId, "127.0.0.1", echoPort))
            using (var localClient = new TcpClient())
            {
                await localClient.ConnectAsync(IPAddress.Loopback, forwarder.LocalEndPoint.Port, ct);
                await using var localStream = localClient.GetStream();
                await localStream.WriteAsync("proxy-ping"u8.ToArray(), ct);
                await localStream.FlushAsync(ct);
                localClient.Client.Shutdown(SocketShutdown.Send);
                using var replyMs = new MemoryStream();
                await localStream.CopyToAsync(replyMs, ct);
                Assert.Equal("proxy-ping", Encoding.UTF8.GetString(replyMs.ToArray()));
            }
            await echoServerTask;
            echoListener.Stop();

            // 6. process (managed background start / list / logs / stop)
            var bgCmd = OperatingSystem.IsWindows() ? "echo proc-hi && ping -n 20 127.0.0.1 >nul" : "echo proc-hi && sleep 20";
            var proc = await rtB.StartProcessAsync(session, space.SpaceId, bgCmd, workdir: workspace, cancellationToken: ct);
            Assert.Equal("Running", proc.Status);
            Assert.Contains(await rtB.ListProcessesAsync(session, space.SpaceId, ct), p => p.ProcessId == proc.ProcessId);
            await WaitForAsync(async () =>
            {
                var logs = await rtB.GetProcessLogsAsync(session, space.SpaceId, proc.ProcessId, cancellationToken: ct);
                return logs.Stdout?.Contains("proc-hi", StringComparison.Ordinal) == true;
            }, ct);
            var stoppedProc = await rtB.StopProcessAsync(session, space.SpaceId, proc.ProcessId, ct);
            Assert.Equal("Stopped", stoppedProc.Status);

            // 7. agent (dispatch / status / output / cancel)
            var agentTask = await rtB.DispatchAgentAsync(session, space.SpaceId, "solve-step", workspace, cancellationToken: ct);
            await WaitForAsync(async () => (await rtB.GetAgentStatusAsync(session, space.SpaceId, agentTask.TaskId, ct)).Status == "Completed", ct);
            var completedAgent = await rtB.GetAgentOutputAsync(session, space.SpaceId, agentTask.TaskId, ct);
            Assert.Equal($"agent-done:solve-step:{space.SpaceId}", completedAgent.Output);

            var waitTask = await rtB.DispatchAgentAsync(session, space.SpaceId, "wait-forever", workspace, cancellationToken: ct);
            await agentEntered.Task.WaitAsync(ct);
            var cancelledAgent = await rtB.CancelAgentAsync(session, space.SpaceId, waitTask.TaskId, ct);
            Assert.Equal("Cancelled", cancelledAgent.Status);

            // 8. service (register / discover / invoke / unregister)
            var regSvc = await rtB.RegisterHostedServiceAsync(session, space.SpaceId, "peer-tool", "Peer service", "https://example.local", ct);
            Assert.Equal("peer-tool", regSvc.Name);
            var discovered = await rtB.DiscoverHostedServicesAsync(session, space.SpaceId, ct);
            Assert.Contains(discovered, s => s.Name == "echo-host" && s.HasHandler);
            Assert.Contains(discovered, s => s.Name == "peer-tool");
            var invoked = await rtB.InvokeHostedServiceAsync(session, space.SpaceId, "echo-host", "{\"x\":1}", ct);
            Assert.Equal("host-reply:{\"x\":1}", invoked.Result);
            await rtB.UnregisterHostedServiceAsync(session, space.SpaceId, "peer-tool", ct);
            Assert.DoesNotContain(await rtB.DiscoverHostedServicesAsync(session, space.SpaceId, ct), s => s.Name == "peer-tool");

            // CLI files + exec roundtrip using an isolated home seeded with node B's identity and store
            var cliHome = new HarnessHome(Path.Combine(localScratch, "cli-home"));
            Directory.CreateDirectory(cliHome.Root);
            await File.WriteAllTextAsync(cliHome.SettingsFile, "logging:\n  file: false\n", ct);
            Directory.CreateDirectory(Path.Combine(cliHome.HostPath, "share"));
            File.Copy(Path.Combine(dirB, HostShareIdentity.KeyFileName), Path.Combine(cliHome.HostPath, "share", HostShareIdentity.KeyFileName), overwrite: true);
            File.Copy(Path.Combine(dirB, HostShareStore.StateFileName), Path.Combine(cliHome.HostPath, "share", HostShareStore.StateFileName), overwrite: true);

            using var cliOut = new StringWriter();
            using var cliErr = new StringWriter();
            var cliReadExit = await HostShareCli.RunAsync(cliHome, ["files", "read", diagA.ListenAddresses[0], space.SpaceId, filePath], ct, cliOut, cliErr);
            Assert.True(cliReadExit == 0, $"CLI files failed: {cliErr}");
            Assert.Equal("hello-host-share", cliOut.ToString());

            using var execOut = new StringWriter();
            using var execErr = new StringWriter();
            var cliExecExit = await HostShareCli.RunAsync(cliHome, ["exec", diagA.ListenAddresses[0], space.SpaceId, "echo cli-ok"], ct, execOut, execErr);
            Assert.True(cliExecExit == 0, $"CLI exec failed: {execErr}");
            Assert.Contains("cli-ok", execOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
            TempTree.Delete(workspace);
            TempTree.Delete(localScratch);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task Guard_EnforcesCapabilities_BlacklistRules_AndSymlinkRootEscapeRejection()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-guard-a");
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

            var rules = new PermissionRules
            {
                AutoApprove = true,
                Blacklist = new()
                {
                    ["deny-secret-file"] = new() { Path = secretInRoot, Intent = "read" },
                    ["deny-rm-rf"] = new() { Args = new() { ["command"] = "rm -rf" } },
                },
            };

            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            using var idC = HostShareIdentity.LoadOrCreate(dirC);
            var storeA = HostShareStore.LoadOrCreate(dirA);
            var storeB = HostShareStore.LoadOrCreate(dirB);
            var storeC = HostShareStore.LoadOrCreate(dirC);

            await using var rtA = new HostShareRuntime(dirA, idA, storeA, new HostShareLeaseTracker());
            await using var svcA = HostShareServices.Attach(rtA, () => rules);
            await using var rtB = new HostShareRuntime(dirB, idB, storeB, new HostShareLeaseTracker());
            await using var rtC = new HostShareRuntime(dirC, idC, storeC, new HostShareLeaseTracker());

            var diagA = await rtA.TryStartWithStatusAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            var space = storeA.CreateSpace(idA, "guarded");

            // Peer B has read+write+exec inside workspace
            var (_, tokenB) = storeA.CreateInvitation(
                idA, space.SpaceId, HostShareCapabilities.FilesRead | HostShareCapabilities.FilesWrite | HostShareCapabilities.Exec,
                [workspace], TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            await rtB.RedeemInviteAsync(tokenB, "peer-b", ct);

            // Peer C has FilesRead ONLY
            var (_, tokenC) = storeA.CreateInvitation(
                idA, space.SpaceId, HostShareCapabilities.FilesRead, [workspace], TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            await rtC.RedeemInviteAsync(tokenC, "peer-c", ct);

            await using var sessionB = await rtB.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, ct);
            await using var sessionC = await rtC.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, ct);

            // Allowed baseline
            Assert.Equal("public-ok", (await rtB.FilesReadAsync(sessionB, space.SpaceId, publicInRoot, cancellationToken: ct)).TextContent);

            // PermissionRules blacklist: blocked file & blocked command
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.FilesReadAsync(sessionB, space.SpaceId, secretInRoot, cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.ExecAsync(sessionB, space.SpaceId, "rm -rf /tmp/anything", cancellationToken: ct));

            // Direct outside path blocked
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.FilesReadAsync(sessionB, space.SpaceId, outsideFile, cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.ExecAsync(sessionB, space.SpaceId, "echo hi", workdir: outside, cancellationToken: ct));

            // Symlink root-escape rejection
            if (!OperatingSystem.IsWindows())
            {
                var fileLink = Path.Combine(workspace, "escape-link.txt");
                var dirLink = Path.Combine(workspace, "escape-dir");
                File.CreateSymbolicLink(fileLink, outsideFile);
                Directory.CreateSymbolicLink(dirLink, outside);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.FilesReadAsync(sessionB, space.SpaceId, fileLink, cancellationToken: ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.FilesWriteAsync(sessionB, space.SpaceId, fileLink, "pwn", cancellationToken: ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.FilesListAsync(sessionB, space.SpaceId, dirLink, ct));
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtB.ExecAsync(sessionB, space.SpaceId, "pwd", workdir: dirLink, cancellationToken: ct));
            }

            // Missing capability denial on Peer C (FilesRead only)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtC.FilesWriteAsync(sessionC, space.SpaceId, publicInRoot, "nope", cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtC.ExecAsync(sessionC, space.SpaceId, "echo nope", cancellationToken: ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtC.DiscoverHostedServicesAsync(sessionC, space.SpaceId, ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => rtC.ListProcessesAsync(sessionC, space.SpaceId, ct));

            // Sensitive env scrubbing unit verification
            var psi = new System.Diagnostics.ProcessStartInfo("echo");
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
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
            TempTree.Delete(dirC);
            TempTree.Delete(workspace);
            TempTree.Delete(outside);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task HostShareTools_EnforceProgressiveDisclosure_AndActionableStoppedState()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = TempTree.CreateDirectory("share-tools");
        try
        {
            var home = new HarnessHome(root);
            // Exercise native SystemPrompt.Assemble tool schemas alongside progressive disclosure
            await File.WriteAllTextAsync(
                home.SettingsFile,
                "logging:\n  file: false\nsafety:\n  autoApprove: true\ntools:\n  progressive_disclosure: true\nplugins:\n  \"@deepseek-ai/dsh-toon\": false\n",
                ct);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, root, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);

            var prompt = app.Ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!;
            var tools = app.Ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;

            // Default hidden until tool_router discloses host_share
            var before = (await prompt.Assemble(new AssembleContext())).Tools.Select(t => t.Name).ToList();
            Assert.Contains(ToolRuntime.RouterToolName, before);
            Assert.DoesNotContain(HostShareTools.StatusToolName, before);
            Assert.DoesNotContain(HostShareTools.FilesToolName, before);

            var hostShareDefs = tools.All().Where(d => d.Name.StartsWith("host_share_", StringComparison.Ordinal)).ToList();
            Assert.Equal(8, hostShareDefs.Count);
            Assert.All(hostShareDefs, d =>
            {
                Assert.NotNull(d.Disclosure);
                Assert.Equal(HostShareTools.ToolGroup, d.Disclosure!.Group);
                Assert.False(d.Disclosure.DefaultVisible);
            });

            var listRouter = await ExecuteToolAsync(tools, ToolRuntime.RouterToolName, "{}", ct);
            Assert.Contains("host_share", TextOf(listRouter));
            _ = await ExecuteToolAsync(tools, ToolRuntime.RouterToolName, "{\"group\":\"host_share\"}", ct);
            var after = (await prompt.Assemble(new AssembleContext())).Tools.Select(t => t.Name).ToList();
            Assert.Contains(HostShareTools.StatusToolName, after);
            Assert.Contains(HostShareTools.FilesToolName, after);

            // Graceful stopped/disabled messages without HostShareControl
            var statusNoControl = await ExecuteToolAsync(tools, HostShareTools.StatusToolName, "{}", ct);
            Assert.False(statusNoControl.IsError);
            Assert.Contains("dsharp host share enable", TextOf(statusNoControl), StringComparison.Ordinal);

            var filesStopped = await ExecuteToolAsync(tools, HostShareTools.FilesToolName, "{\"action\":\"list\",\"endpoint\":\"127.0.0.1:1\",\"path\":\".\"}", ct);
            Assert.False(filesStopped.IsError);
            Assert.Contains("dsharp host share enable", TextOf(filesStopped), StringComparison.Ordinal);

            // Wire HarnessRemoteHostBackend (starts Stopped by default, then enable live)
            await using var backend = await HarnessRemoteHostBackend.CreateAsync(app, HostPtyDaemonForTests.Unused, ct);
            var statusStopped = await ExecuteToolAsync(tools, HostShareTools.StatusToolName, "{}", ct);
            Assert.Contains("dsharp host share enable", TextOf(statusStopped), StringComparison.Ordinal);

            var diag = await backend.ShareControl.StartAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            Assert.True(diag.Succeeded);
            var statusRunning = await ExecuteToolAsync(tools, HostShareTools.StatusToolName, "{}", ct);
            Assert.Contains("running", TextOf(statusRunning), StringComparison.OrdinalIgnoreCase);

            // Execute host_share_* agent tools live against an invited peer
            var peerWork = TempTree.CreateDirectory("share-tools-peer-work");
            var peerState = TempTree.CreateDirectory("share-tools-peer");
            try
            {
                await File.WriteAllTextAsync(Path.Combine(peerWork, "note.txt"), "tool-file-ok", ct);
                using var idPeer = HostShareIdentity.LoadOrCreate(peerState);
                var storePeer = HostShareStore.LoadOrCreate(peerState);
                await using var rtPeer = new HostShareRuntime(peerState, idPeer, storePeer, new HostShareLeaseTracker());
                await using var svcPeer = HostShareServices.Attach(rtPeer);
                var peerDiag = await rtPeer.TryStartWithStatusAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
                var peerSpace = storePeer.CreateSpace(idPeer, "tool-peer-space");
                var (_, peerToken) = storePeer.CreateInvitation(idPeer, peerSpace.SpaceId, HostShareCapabilities.FilesRead | HostShareCapabilities.Exec, [peerWork], TimeSpan.FromMinutes(10), endpoint: peerDiag.ListenAddresses[0]);

                var joinRes = await ExecuteToolAsync(tools, HostShareTools.StatusToolName, JsonSerializer.Serialize(new Dictionary<string, string> { ["action"] = "join", ["invite_token"] = peerToken }), ct);
                Assert.False(joinRes.IsError, TextOf(joinRes));
                var fileRes = await ExecuteToolAsync(tools, HostShareTools.FilesToolName, JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["action"] = "read",
                    ["endpoint"] = peerDiag.ListenAddresses[0],
                    ["space_id"] = peerSpace.SpaceId,
                    ["path"] = Path.Combine(peerWork, "note.txt"),
                }), ct);
                Assert.False(fileRes.IsError, TextOf(fileRes));
                Assert.Contains("tool-file-ok", TextOf(fileRes), StringComparison.Ordinal);

                var execToolRes = await ExecuteToolAsync(tools, HostShareTools.ExecToolName, JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["endpoint"] = peerDiag.ListenAddresses[0],
                    ["space_id"] = peerSpace.SpaceId,
                    ["command"] = "echo tool-exec-ok",
                }), ct);
                Assert.False(execToolRes.IsError, TextOf(execToolRes));
                Assert.Contains("tool-exec-ok", TextOf(execToolRes), StringComparison.Ordinal);
            }
            finally
            {
                TempTree.Delete(peerWork);
                TempTree.Delete(peerState);
            }
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task LiveShellProxyExecAndProcessStreams_AbortImmediatelyOnRevokePeerAndRevokeAll()
    {
        var ct = TestContext.Current.CancellationToken;
        var dirA = TempTree.CreateDirectory("share-revoke-a");
        var dirB = TempTree.CreateDirectory("share-revoke-b");
        var workspace = TempTree.CreateDirectory("share-revoke-work");
        try
        {
            using var idA = HostShareIdentity.LoadOrCreate(dirA);
            using var idB = HostShareIdentity.LoadOrCreate(dirB);
            var storeA = HostShareStore.LoadOrCreate(dirA);
            var storeB = HostShareStore.LoadOrCreate(dirB);

            var agentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var rtA = new HostShareRuntime(dirA, idA, storeA, new HostShareLeaseTracker());
            await using var svcA = HostShareServices.Attach(rtA, agentExecutor: async (_, token) =>
            {
                agentStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "";
            });
            await using var rtB = new HostShareRuntime(dirB, idB, storeB, new HostShareLeaseTracker());

            var diagA = await rtA.TryStartWithStatusAsync(new HostShareStartOptions(BindAllInterfaces: false), ct);
            var space = storeA.CreateSpace(idA, "revoke-svc-space");
            var space2 = storeA.CreateSpace(idA, "keep-alive-space");

            // Target TCP sink holding proxy connection open until peer revocation closes it
            var sinkListener = new TcpListener(IPAddress.Loopback, 0);
            sinkListener.Start();
            var sinkPort = ((IPEndPoint)sinkListener.LocalEndpoint).Port;
            var acceptSinkTask = sinkListener.AcceptTcpClientAsync(ct);

            var (_, token1) = storeA.CreateInvitation(idA, space.SpaceId, HostShareCapabilities.All, [workspace], TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            var (_, tokenKeep) = storeA.CreateInvitation(idA, space2.SpaceId, HostShareCapabilities.All, [workspace], TimeSpan.FromMinutes(10), endpoint: diagA.ListenAddresses[0]);
            await rtB.RedeemInviteAsync(token1, "peer-b", ct);
            await rtB.RedeemInviteAsync(tokenKeep, "peer-b", ct);
            var session1 = await rtB.ConnectAsync(rtA.LocalEndPoint!, idA.NodeId, ct);

            var sleepCmd = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1" : "sleep 30";
            var execTask = rtB.ExecAsync(session1, space.SpaceId, sleepCmd, cancellationToken: ct);
            var proxyStream = await rtB.OpenProxyAsync(session1, space.SpaceId, "127.0.0.1", sinkPort, ct);
            using var sinkClient1 = await acceptSinkTask;
            var proc = await rtB.StartProcessAsync(session1, space.SpaceId, sleepCmd, workdir: workspace, cancellationToken: ct);
            var agent = await rtB.DispatchAgentAsync(session1, space.SpaceId, "hang", workspace, cancellationToken: ct);
            await agentStarted.Task.WaitAsync(ct);

            HostShareShellClient? shell = null;
            if (!OperatingSystem.IsWindows())
                shell = await rtB.OpenShellAsync(session1, space.SpaceId, new HostShareShellOpenRequest("/bin/sh", [], workspace), ct);

            await WaitForAsync(() => Task.FromResult(rtA.Leases.ActiveLeaseCount >= (OperatingSystem.IsWindows() ? 4 : 5)), ct);

            // RevokePeer on space1 aborts active space1 leases without breaking space2 membership
            var rev = await rtA.RevokePeerAsync(space.SpaceId, idB.NodeId, ct);
            Assert.True(rev.CancelledLeases >= 4);
            Assert.Equal(0, rev.DisconnectedSessions);
            Assert.True(await rtB.PingAsync(session1, ct) > 0);

            await Assert.ThrowsAnyAsync<Exception>(() => execTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                var buf = new byte[16];
                var n = await proxyStream.ReadAsync(buf, ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
                if (n == 0) throw new EndOfStreamException();
            });
            if (shell is not null)
            {
                var terminated = await Record.ExceptionAsync(async () =>
                {
                    using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    drainCts.CancelAfter(TimeSpan.FromSeconds(5));
                    var buf = new byte[256];
                    try
                    {
                        while (true)
                        {
                            var n = await shell.ReadOutputAsync(buf, drainCts.Token);
                            if (n == 0) throw new EndOfStreamException();
                        }
                    }
                    catch (OperationCanceledException) when (drainCts.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                    }
                });
                Assert.NotNull(terminated);
                await shell.DisposeAsync();
            }
            await proxyStream.DisposeAsync();
            Assert.Equal(0, rtA.Leases.ActiveLeaseCount);
            await WaitForAsync(() => Task.FromResult(svcA.TryGetProcessStatus(proc.ProcessId) == "Stopped"), ct);
            await WaitForAsync(() => Task.FromResult(svcA.TryGetAgentTaskStatus(agent.TaskId) == "Cancelled"), ct);

            // Round 2: RevokeAllAsync terminates active space2 leases and disconnects session
            var acceptSinkTask2 = sinkListener.AcceptTcpClientAsync(ct);
            var execTask2 = rtB.ExecAsync(session1, space2.SpaceId, sleepCmd, cancellationToken: ct);
            var proxyStream2 = await rtB.OpenProxyAsync(session1, space2.SpaceId, "127.0.0.1", sinkPort, ct);
            using var sinkClient2 = await acceptSinkTask2;

            await WaitForAsync(() => Task.FromResult(rtA.Leases.ActiveLeaseCount >= 2), ct);
            var revAll = await rtA.RevokeAllAsync(cancellationToken: ct);
            Assert.True(revAll.CancelledLeases >= 2);
            await Assert.ThrowsAnyAsync<Exception>(() => execTask2.WaitAsync(TimeSpan.FromSeconds(5), ct));
            await proxyStream2.DisposeAsync();
            await session1.DisposeAsync();
            Assert.Equal(0, rtA.Leases.ActiveLeaseCount);
            sinkListener.Stop();
        }
        finally
        {
            TempTree.Delete(dirA);
            TempTree.Delete(dirB);
            TempTree.Delete(workspace);
        }
    }

    private static async Task<ToolExecutionResult> ExecuteToolAsync(ToolRuntime tools, string name, string argsJson, CancellationToken ct)
    {
        return await tools.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = name,
            Arguments = JsonDocument.Parse(argsJson).RootElement,
            Signal = ct,
        });
    }

    private static string TextOf(ToolExecutionResult result)
        => string.Join('\n', result.Content.OfType<TextBlock>().Select(b => b.Text));

    private static async Task<string> ReadShellTextAsync(HostShareShellClient shell, string marker, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[4096];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        while (!sb.ToString().Contains(marker, StringComparison.Ordinal))
        {
            var n = await shell.ReadOutputAsync(buf, timeout.Token);
            if (n <= 0) break;
            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
        }
        return sb.ToString();
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        for (var i = 0; i < 500; i++)
        {
            if (await condition()) return;
            await Task.Delay(20, ct);
        }
        Assert.True(await condition(), "Condition was not met in time.");
    }
}
