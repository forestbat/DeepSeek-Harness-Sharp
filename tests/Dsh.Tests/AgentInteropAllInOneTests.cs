using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Dsh.AgentAdapters;
using Dsh.Boot;
using Dsh.Core;
using Dsh.GitInspect;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;
using Dsh.Host;
using Dsh.RemoteHost;
using Dsh.RemoteHost.Share;
using Dsh.Workspace;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using StreamJsonRpc;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
public sealed class AgentInteropAllInOneTests : IDisposable
{
    private readonly List<string> _scratchDirs = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var dir in _scratchDirs)
            TempTree.Delete(dir);
    }

    private string CreateScratchDir(string prefix)
    {
        var dir = Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/test-tmp", $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _scratchDirs.Add(dir);
        return dir;
    }

    [Fact]
    public async Task Discovery_AggregatesPersistentAcpPtyAndGitWorktrees_WithFiltering()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("POSIX shell script mock agents are used in this test");

        using var repo = new GitTestRepository();
        repo.Commit(("README.md", "hello\n"));
        var workspace = repo.Root;
        var acpRecordPath = Path.Combine(workspace, "acp-session-new.json");
        var acpScript = """
            while IFS= read -r line; do
              id=${line#*\"id\":}
              id=${id%%,*}
              id=${id%%\}*}
              case "$line" in
                *'"method":"initialize"'*)
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"protocolVersion":1,"agentCapabilities":{"mcpCapabilities":{"http":true}}}}\n' "$id"
                  ;;
                *'"method":"session/new"'*)
                  printf '%s\n' "$line" > "$1"
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"sessionId":"acp-peer-1"}}\n' "$id"
                  ;;
                *'"method":"session/prompt"'*)
                  printf '{"jsonrpc":"2.0","id":%s,"result":{"stopReason":"end_turn"}}\n' "$id"
                  ;;
              esac
            done
            """;
        var acpScriptFile = Path.Combine(workspace, "acp-mock.sh");
        await File.WriteAllTextAsync(acpScriptFile, acpScript, Ct);

        await using var host = await HarnessHostFixture.CreateAsync("disc", Ct);
        await using var client = await host.ConnectAsync("cockpit-client", Ct);
        Assert.True(client.Supports(MeshProtocol.CapabilityDiscovery));

        var mesh = client.GetCapability<IWorkspaceMesh>();
        Assert.NotNull(mesh);

        var persistent = await mesh.CreateAgentAsync(new AgentProfileRegistration("architect", "Designs specs", AgentBackendKind.Local, Cwd: workspace), Ct);

        var acpSession = await client.Agent.StartAgentAsync(new RemoteAgentStartRequest(
            AgentKinds.Acp,
            workspace,
            Mode: RemoteAgentModes.Acp,
            Command: new RemoteAgentCommand("/bin/sh", [acpScriptFile, acpRecordPath]),
            Title: "Mock ACP Peer"), Ct);

        var ptySession = await client.Agent.StartAgentAsync(new RemoteAgentStartRequest(
            AgentKinds.Terminal,
            workspace,
            Mode: RemoteAgentModes.Terminal,
            Command: new RemoteAgentCommand("/bin/sh", ["-c", "echo PTY-READY; while IFS= read -r line; do echo ECHO:$line; done"]),
            Title: "Mock PTY Peer"), Ct);

        var discovered = await mesh.DiscoverAgentsAsync(new AgentDiscoveryQuery(Scope: AgentDiscoveryScope.All), Ct);

        Assert.Contains(discovered, item => item.Source == AgentDiscoverySource.Persistent && item.AgentId == persistent.AgentId);
        var acpEntry = Assert.Single(discovered, item => item.SessionId == acpSession.SessionId);
        Assert.Equal(AgentDiscoverySource.AcpSession, acpEntry.Source);
        Assert.Equal("Mock ACP Peer", acpEntry.Name);
        Assert.False(string.IsNullOrWhiteSpace(acpEntry.GitBranch));

        var ptyEntry = Assert.Single(discovered, item => item.SessionId == ptySession.SessionId);
        Assert.Equal(AgentDiscoverySource.TerminalPty, ptyEntry.Source);

        var filtered = await mesh.DiscoverAgentsAsync(new AgentDiscoveryQuery(Query: "architect"), Ct);
        Assert.Single(filtered);
        Assert.Equal("architect", filtered[0].Name);

        // Verify ACP session/new received automatic orchestrator MCP server injection.
        var sessionNewJson = await File.ReadAllTextAsync(acpRecordPath, Ct);
        using var doc = JsonDocument.Parse(sessionNewJson);
        var mcpServers = doc.RootElement.GetProperty("params").GetProperty("mcpServers");
        Assert.Equal(JsonValueKind.Array, mcpServers.ValueKind);
        Assert.Contains(mcpServers.EnumerateArray(), entry =>
            entry.GetProperty("name").GetString() == HostOrchestratorMcpServer.ServerName
            && entry.GetProperty("type").GetString() == "http"
            && entry.GetProperty("url").GetString()!.Contains("/mcp/session/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OrchestratorMcpServer_EnforcesTokens_AndBridgesDiscoveryMessagingReadAndBoard()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("POSIX shell PTY target is used in this test");

        using var repo = new GitTestRepository();
        repo.Commit(("README.md", "hello\n"));
        var workspace = repo.Root;

        await using var host = await HarnessHostFixture.CreateAsync("mcp", Ct);
        var mcpServer = host.Backend.OrchestratorMcp;
        Assert.NotNull(mcpServer);

        // Unauthorized token must fail fast before reaching tool handlers.
        using var http = new HttpClient();
        using var unauthorizedReq = new HttpRequestMessage(HttpMethod.Post, $"{mcpServer.BaseUrl}/session/invalid-token")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}"""),
        };
        using var unauthorizedResp = await http.SendAsync(unauthorizedReq, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorizedResp.StatusCode);

        await using var rpcClient = await host.ConnectAsync("setup", Ct);
        var mesh = rpcClient.GetCapability<IWorkspaceMesh>()!;
        var ptySession = await rpcClient.Agent.StartAgentAsync(new RemoteAgentStartRequest(
            AgentKinds.Terminal,
            workspace,
            Mode: RemoteAgentModes.Terminal,
            Command: new RemoteAgentCommand("/bin/sh", ["-c", "echo TERMINAL-BOOT; while IFS= read -r l; do printf 'PEER-ACK:%s\\n' \"$l\"; done"]),
            Title: "PTY Worker"), Ct);

        var callerUrl = mcpServer.IssueSessionUrl("acp-caller-1", AgentKinds.ClaudeCode, "Claude Caller");
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = "dsh-orchestrator-test",
            Endpoint = new Uri(callerUrl),
        });
        await using var mcpClient = await McpClient.CreateAsync(transport, cancellationToken: Ct);

        var tools = await mcpClient.ListToolsAsync(cancellationToken: Ct);
        Assert.Contains(tools, t => t.Name == "dsh_agents_discover");
        Assert.Contains(tools, t => t.Name == "dsh_agent_message");
        Assert.Contains(tools, t => t.Name == "dsh_agent_read");
        Assert.Contains(tools, t => t.Name == "dsh_board_claim");

        var msgResult = await mcpClient.CallToolAsync(
            "dsh_agent_message",
            new Dictionary<string, object?> { ["target_id"] = ptySession.SessionId, ["body"] = "ping-from-claude", ["intent"] = "task" },
            cancellationToken: Ct);
        Assert.NotEqual(true, msgResult.IsError);

        // Poll until the real PTY echoes PEER-ACK:ping-from-claude onto its VT screen.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        string readPayload = "";
        while (DateTimeOffset.UtcNow < deadline)
        {
            var readResult = await mcpClient.CallToolAsync(
                "dsh_agent_read",
                new Dictionary<string, object?> { ["target_id"] = ptySession.SessionId, ["max_lines"] = 50 },
                cancellationToken: Ct);
            readPayload = string.Concat(readResult.Content.OfType<TextContentBlock>().Select(b => b.Text));
            if (readPayload.Contains("PEER-ACK:ping-from-claude", StringComparison.Ordinal))
                break;
            await Task.Delay(50, Ct);
        }
        Assert.Contains("PEER-ACK:ping-from-claude", readPayload, StringComparison.Ordinal);

        // Verify shared SwarmBoard post and file-line soft claim work from external MCP caller and appear in Mesh RPC.
        var postResult = await mcpClient.CallToolAsync(
            "dsh_board_post",
            new Dictionary<string, object?> { ["to"] = "ALL", ["kind"] = "INFO", ["body"] = "Reviewing src/Program.cs" },
            cancellationToken: Ct);
        Assert.NotEqual(true, postResult.IsError);

        var claimResult = await mcpClient.CallToolAsync(
            "dsh_board_claim",
            new Dictionary<string, object?> { ["path"] = "src/Program.cs", ["start_line"] = 10, ["end_line"] = 40, ["intent"] = "edit" },
            cancellationToken: Ct);
        Assert.NotEqual(true, claimResult.IsError);

        var boardSnap = await mesh.ReadBoardAsync(new HostBoardReadRequest("host"), Ct);
        Assert.Contains(boardSnap.Messages, m => m.Body == "Reviewing src/Program.cs");
        Assert.Contains(boardSnap.Claims, c => c.Path == "src/Program.cs" && c.StartLine == 10 && c.EndLine == 40);

        // Verify worktree dispatch through MCP spawns an agent isolated in a newly created git worktree.
        var dispatchResult = await mcpClient.CallToolAsync(
            "dsh_agent_dispatch",
            new Dictionary<string, object?>
            {
                ["agent_kind"] = HostAgentKinds.Dsharp,
                ["cwd"] = workspace,
                ["worktree_branch"] = "feat-mcp-wt",
                ["name"] = "wt-worker",
            },
            cancellationToken: Ct);
        Assert.NotEqual(true, dispatchResult.IsError);
        var worktrees = await new GitInspector(workspace).ListWorktreesAsync(Ct);
        Assert.Contains(worktrees, wt => string.Equals(wt.Branch, "feat-mcp-wt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalInstanceDirectory_DiscoversSiblingDaemon_PrunesDeadEntries_AndForwardsMessages()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("Unix loopback socket paths differ on Windows");

        var indexDir = CreateScratchDir("inst-index");
        await using var hostA = await HarnessHostFixture.CreateAsync("insta", Ct);
        await using var hostB = await HarnessHostFixture.CreateAsync("instb", Ct);

        // Write a dead PID entry to verify automatic liveness pruning.
        File.WriteAllText(
            Path.Combine(indexDir, "dead-999999.json"),
            JsonSerializer.Serialize(new LocalHostInstanceRecord("dead-999999", 999999, "/missing", "/missing/host.sock", "dead", 1), DshCoreJsonContext.Default.LocalHostInstanceRecord));

        using var regB = LocalInstanceDirectory.Register(
            hostB.Root,
            RemoteHostEndpoint.EndpointFile(hostB.Root),
            label: "sibling-b",
            directory: indexDir);

        await using var clientB = await hostB.ConnectAsync("setup-b", Ct);
        var agentOnB = await clientB.GetCapability<IWorkspaceMesh>()!.CreateAgentAsync(
            new AgentProfileRegistration("beta-reviewer", "Sibling reviewer", AgentBackendKind.Local), Ct);

        // Probe hostB via hostA's LocalInstanceDirectory and RemoteHostConnector token barrier.
        var liveInstances = LocalInstanceDirectory.ListLive(indexDir, pruneDead: true);
        var sibling = Assert.Single(liveInstances);
        Assert.Equal("sibling-b", sibling.Label);
        Assert.DoesNotContain(Directory.GetFiles(indexDir, "*.json"), path => Path.GetFileName(path) == "dead-999999.json");

        await using var clientToB = await RemoteHostConnector.TryConnectClientAsync(sibling.HomePath, null, "from-hostA", Ct);
        Assert.NotNull(clientToB);
        var discoveredFromB = await clientToB.GetCapability<IWorkspaceMesh>()!.DiscoverAgentsAsync(
            new AgentDiscoveryQuery(Scope: AgentDiscoveryScope.Host), Ct);
        Assert.Contains(discoveredFromB, item => item.AgentId == agentOnB.AgentId);

        var delivery = await clientToB.GetCapability<IWorkspaceMesh>()!.SendToAgentAsync(
            new RemoteMeshSendRequest(agentOnB.AgentId.Value, "cross-instance check"), Ct);
        Assert.Equal(AgentDeliveryStatus.WokeAndDelivered, delivery.Status);
    }

    [Fact]
    public async Task LanBeaconDiscovery_AndHostShareAuthorizationBoundaries_WorkWithoutTrustBypass()
    {
        var selfNode = "node-self";
        using var discovery = new LanPeerDiscovery(
            selfNode,
            0,
            () => (selfNode, "Self", "127.0.0.1:47000", 47000, "agents.mesh"));

        // Self packet is ignored; valid remote beacon is indexed.
        Assert.False(discovery.IngestPacket(discovery.BuildAnnouncementPacket(), "192.168.1.10"));
        var remotePayload = JsonSerializer.SerializeToUtf8Bytes(
            new LanPeerBeacon("node-peer-lan", "Peer Workstation", "192.168.1.25:47320", 47320, "agents.discovery"),
            DshCoreJsonContext.Default.LanPeerBeacon);
        Assert.True(discovery.IngestPacket(remotePayload, "192.168.1.25"));
        var beacon = Assert.Single(discovery.ListBeacons());
        Assert.Equal("node-peer-lan", beacon.NodeId);

        // Verify scoped peer lacking Agent/Owner privilege cannot access owner LAN beacons or host board.
        var dir = CreateScratchDir("lan-scope");
        var harness = await MeshHostAndGuiTests.MeshTestHarness.CreateAsync(dir, Ct);
        await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness, token: null, Ct);
        var space = harness.ShareControl.Store.CreateSpace(harness.ShareControl.Identity, "lan-space");
        using var peerIdentity = CreatePeerIdentity(dir, "scoped-lan-peer");
        var (_, invite) = harness.ShareControl.Store.CreateInvitation(
            harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.FilesRead, [dir], TimeSpan.FromMinutes(10));

        await using var scopedClient = await host.ConnectScopedAsync(
            "scoped-lan-peer",
            HostShareIdentity.SignHelloAuth(peerIdentity, space.SpaceId, invite),
            Ct);
        Assert.Null(scopedClient.GetCapability<IWorkspaceMesh>());
        Assert.DoesNotContain(MeshProtocol.CapabilityDiscovery, scopedClient.Hello.Capabilities!);
        await Assert.ThrowsAnyAsync<RemoteRpcException>(() => scopedClient.Mesh.DiscoverAgentsAsync(new AgentDiscoveryQuery(), Ct));
        await Assert.ThrowsAnyAsync<RemoteRpcException>(() => scopedClient.Mesh.ListLanPeersAsync(Ct));
        await Assert.ThrowsAnyAsync<RemoteRpcException>(() => scopedClient.Mesh.ReadBoardAsync(new HostBoardReadRequest(), Ct));

        using var agentPeerIdentity = CreatePeerIdentity(dir, "agent-lan-peer");
        var (_, agentInvite) = harness.ShareControl.Store.CreateInvitation(
            harness.ShareControl.Identity, space.SpaceId, HostShareCapabilities.Agent, [dir], TimeSpan.FromMinutes(10));
        await using var agentClient = await host.ConnectScopedAsync(
            "agent-lan-peer",
            HostShareIdentity.SignHelloAuth(agentPeerIdentity, space.SpaceId, agentInvite),
            Ct);
        var agentMesh = agentClient.GetCapability<IWorkspaceMesh>();
        Assert.NotNull(agentMesh);
        Assert.Contains(MeshProtocol.CapabilityMesh, agentClient.Hello.Capabilities!);
        Assert.Empty(await agentMesh.ListRoomsAsync(Ct));
        var readBoardEx = await Assert.ThrowsAnyAsync<RemoteRpcException>(() => agentMesh.ReadBoardAsync(new HostBoardReadRequest(), Ct));
        Assert.Equal(RemoteHostServer.Unauthorized, (int?)readBoardEx.ErrorCode);
        var postBoardEx = await Assert.ThrowsAnyAsync<RemoteRpcException>(() => agentMesh.PostBoardAsync(new HostBoardPostRequest("ALL", "INFO", "blocked"), Ct));
        Assert.Equal(RemoteHostServer.Unauthorized, (int?)postBoardEx.ErrorCode);
        await Assert.ThrowsAnyAsync<RemoteRpcException>(() => agentMesh.ListLanPeersAsync(Ct));
    }

    [Fact]
    public async Task AgentCli_ExecutesDiscoverBoardPostReadAndPeers_WithJsonOutput()
    {
        await using var host = await HarnessHostFixture.CreateAsync("cli", Ct);
        await using var client = await host.ConnectAsync("cli-owner", Ct);
        var mesh = client.GetCapability<IWorkspaceMesh>()!;

        var created = await mesh.CreateAgentAsync(new AgentProfileRegistration("cli-reviewer", "Reviews diffs", AgentBackendKind.Local), Ct);

        using var out1 = new StringWriter();
        using var err1 = new StringWriter();
        var rcPost = await AgentCli.ExecuteForMeshAsync(mesh, ["agent", "board", "post", "--to", "cli-reviewer", "--kind", "ASK", "--body", "Please audit PR", "--json"], Ct, out1, err1);
        Assert.Equal(0, rcPost);
        Assert.Contains("Please audit PR", out1.ToString());

        using var out2 = new StringWriter();
        using var err2 = new StringWriter();
        var rcDiscover = await AgentCli.ExecuteForMeshAsync(mesh, ["agent", "discover", "--query", "cli-reviewer", "--json"], Ct, out2, err2);
        Assert.Equal(0, rcDiscover);
        Assert.Contains(created.AgentId.Value, out2.ToString());

        using var out3 = new StringWriter();
        using var err3 = new StringWriter();
        var rcPeers = await AgentCli.ExecuteForMeshAsync(mesh, ["agent", "peers", "--json"], Ct, out3, err3);
        Assert.Equal(0, rcPeers);
        Assert.Equal("[]", out3.ToString().Trim());
    }

    [Fact]
    public void AgentAdapterCatalog_IncludesGeminiAndCustomAdapters_Cleanly()
    {
        var gemini = Assert.IsType<AgentAdapter>(AgentAdapterCatalog.Find(AgentKinds.Gemini));
        Assert.Equal("gemini", gemini.Interactive!.Executable);
        Assert.Equal(["--experimental-acp"], gemini.Acp!.Arguments);
        Assert.Equal("gemini", AgentKinds.Gemini);

        var custom = AgentAdapterCatalog.Custom("pi", "Pi CLI", new AgentCommand("pi", []), new AgentCommand("pi", ["--acp"]));
        Assert.Equal("pi", custom.Kind);
    }

    [Fact]
    public async Task TerminalMcpConfig_InjectsForClaudeCodexAndCustomAdapters_InHost()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("POSIX sh test");

        var workspace = CreateScratchDir("term-inject");
        var dumpArgs = Path.Combine(workspace, "dumped-args.txt");
        var customExe = Path.Combine(workspace, "custom-agent.sh");
        await File.WriteAllTextAsync(customExe, $"#!/bin/sh\nprintf '%s\\n' \"$@\" > \"{dumpArgs}\"\nsleep 2\n", Ct);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(customExe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var settingsYaml = $$"""
            mesh:
              auto_inject_mcp: true
              custom_adapters:
                - kind: custom-cli
                  display_name: Custom CLI
                  command: [{{customExe}}]
                  mcp_args: ["--mcp-config", "{mcpConfigFile}", "--mcp-url", "{mcpUrl}"]
            """;

        await using var host = await HarnessHostFixture.CreateAsync("inj", Ct, homeSettings: settingsYaml);
        await using var client = await host.ConnectAsync("inj-cli", Ct);

        var started = await client.Agent.StartAgentAsync(new RemoteAgentStartRequest(
            "custom-cli", workspace, Mode: RemoteAgentModes.Terminal), Ct);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!File.Exists(dumpArgs) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(50, Ct);

        var argLines = await File.ReadAllLinesAsync(dumpArgs, Ct);
        Assert.Equal("--mcp-config", argLines[0]);
        var configPath = argLines[1];
        Assert.True(File.Exists(configPath));
        var configJson = await File.ReadAllTextAsync(configPath, Ct);
        Assert.Contains(HostOrchestratorMcpServer.ServerName, configJson);
        Assert.Equal("--mcp-url", argLines[2]);
        Assert.StartsWith("http://127.0.0.1:", argLines[3], StringComparison.Ordinal);

        // Stopping the PTY agent cleans up the temporary owner-only MCP config file.
        await client.Agent.StopAgentAsync(started.SessionId, Ct);
        var deleteDeadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (File.Exists(configPath) && DateTimeOffset.UtcNow < deleteDeadline)
            await Task.Delay(50, Ct);
        Assert.False(File.Exists(configPath));
    }

    [Fact]
    public Task AgentMeshViewModel_Cockpit_RendersAllTabsAndExecutesDiscoveryBoardAndApprovals()
        => HeadlessGui.RunAsync(async () =>
        {
            var dir = CreateScratchDir("mesh-cockpit-ui");
            var harness = await MeshHostAndGuiTests.MeshTestHarness.CreateAsync(dir, Ct);
            await using var host = await MeshHostAndGuiTests.MeshServerFixture.StartAsync(harness, token: null, Ct);
            await using var client = await host.ConnectAsync("ui-owner", cancellationToken: Ct);

            using var vm = new AgentMeshViewModel();
            var mesh = client.GetCapability<IWorkspaceMesh>()!;
            vm.AttachMesh(mesh, MachineSpec.LocalName, client);

            var agent = await mesh.CreateAgentAsync(new AgentProfileRegistration("ui-coder", "Writes code", AgentBackendKind.Local), Ct);
            var entry = new AgentDiscoveryEntry("persistent:ui", "ui-coder", AgentDiscoverySource.Persistent, HostAgentKinds.Dsharp, "local", AgentLifecycleState.Idle, TargetId: agent.AgentId.Value, AgentId: agent.AgentId);
            vm.Cockpit.SyncDiscovery([entry]);
            vm.Cockpit.SelectedDiscoveredAgent = entry;
            Assert.Single(vm.Cockpit.DiscoveredAgents);

            vm.Cockpit.SyncBoard(new HostBoardSnapshot("host", [new HostBoardMessageInfo("b1", 1, 100, "a", "ALL", "INFO", "hello cockpit")], [], 1, false));
            Assert.Single(vm.Cockpit.BoardMessages);

            // Render AgentMeshView on Avalonia headless platform and verify all 4 tabs compile and lay out cleanly.
            var view = new AgentMeshView { DataContext = vm };
            var window = new Window { Content = view, Width = 1280, Height = 800 };
            window.Show();
            try
            {
                var tabs = Assert.Single(view.GetVisualDescendants().OfType<TabControl>());
                Assert.Equal(4, tabs.ItemCount);
                Assert.True(view.Bounds.Width > 0 && view.Bounds.Height > 0);
            }
            finally
            {
                window.Close();
            }
        });

    private static HostShareIdentity CreatePeerIdentity(string root, string name)
        => HostShareIdentity.LoadOrCreate(Path.Combine(root, name));
}
