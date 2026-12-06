using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Core;
using Dsh.Gui.Controls;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class V050GuiVisualOverhaulTests
{
    private const int PreviewWidth = 1400;
    private const int PreviewHeight = 900;
    private static readonly string PreviewDirectory = Path.GetFullPath(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch/gui-preview"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FabricView_RendersOrbitalTopologyAndSelectsPeer_InBothThemes(bool isDark)
        => await HeadlessGui.RunAsync(() =>
        {
            var variant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            var app = Application.Current!;
            var previousTheme = app.RequestedThemeVariant;
            var stateDir = TempTree.CreateDirectory("fabric-preview");
            using var model = new FabricViewModel(stateDir);
            var (payload, spaceDetails) = BuildSampleFabricSnapshot();
            model.LoadTopologyPayload(payload, spaceDetails);

            var view = new FabricView { DataContext = model };
            var window = new Window
            {
                RequestedThemeVariant = variant,
                Width = PreviewWidth,
                Height = PreviewHeight,
                Background = Brushes.Transparent,
                Content = view,
            };

            try
            {
                app.RequestedThemeVariant = variant;
                window.Show();
                LayoutAndFlush(window);

                var canvas = view.GetVisualDescendants().OfType<FabricTopologyCanvas>().Single();
                RenderViewToPng(view, Path.Combine(PreviewDirectory, isDark ? "fabric-dark.png" : "fabric-light.png"));

                Assert.True(canvas.Bounds.Width > 500);
                Assert.True(canvas.Bounds.Height > 300);
                Assert.Equal(8, canvas.HitTargetCount);

                var peerTarget = canvas.HitTargets.First(target => target.Kind == "peer");
                ClickCanvasTarget(window, canvas, peerTarget);

                Assert.Equal(peerTarget.Id, model.SelectedTopologyNodeId);
                Assert.Equal("peer", model.SelectedDetail.Kind);
                Assert.Equal(8, model.SelectedDetail.Services.Count);
                Assert.Contains(view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(), tb => tb.Text == model.SelectedDetail.Title);

                canvas.AdvanceAnimation(0.28);
                Dispatcher.UIThread.RunJobs();
                var outputFile = Path.Combine(PreviewDirectory, isDark ? "fabric-dark.png" : "fabric-light.png");
                RenderViewToPng(view, outputFile);
                Assert.True(new FileInfo(outputFile).Length > 1024);

                model.Remote.ConfigureQuickAction(model.SelectedDetail.EndpointId, "files", "read");
                model.Remote.Fields.First(f => f.Name == "path").Text = "data:/src/Program.cs";
                Assert.True(model.Remote.HasFileBreadcrumbs);
                Assert.Equal("data", model.Remote.RemotePathRoot);
                Assert.Equal(["src", "Program.cs"], model.Remote.FileBreadcrumbs);

                model.Remote.ConfigureQuickAction(model.SelectedDetail.EndpointId, "proxy", "forward");
                Assert.True(model.Remote.ShowProxyPreview);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                app.RequestedThemeVariant = previousTheme;
                TempTree.Delete(stateDir);
            }

            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentMeshView_RendersStarMapAndContextInspector_InBothThemes(bool isDark)
        => await HeadlessGui.RunAsync(() =>
        {
            var variant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
            var app = Application.Current!;
            var previousTheme = app.RequestedThemeVariant;
            using var model = new AgentMeshViewModel();
            var (snapshot, roomMessages) = BuildSampleMeshSnapshot();
            model.LoadPreviewSnapshot(snapshot, roomMessages, "workstation-01");

            var view = new AgentMeshView { DataContext = model };
            var window = new Window
            {
                RequestedThemeVariant = variant,
                Width = PreviewWidth,
                Height = PreviewHeight,
                Background = Brushes.Transparent,
                Content = view,
            };

            try
            {
                app.RequestedThemeVariant = variant;
                window.Show();
                LayoutAndFlush(window);

                var canvas = view.GetVisualDescendants().OfType<MeshTopologyCanvas>().Single();
                var outputFile = Path.Combine(PreviewDirectory, isDark ? "mesh-dark.png" : "mesh-light.png");
                RenderViewToPng(view, outputFile);

                Assert.True(canvas.Bounds.Width > 500);
                Assert.True(canvas.Bounds.Height > 220);
                Assert.Equal(18, canvas.HitTargetCount);

                var channelTarget = canvas.HitTargets.First(target => target.Kind == "channel");
                ClickCanvasTarget(window, canvas, channelTarget);
                Assert.Equal(channelTarget.Id, model.SelectedTopologyNodeId);
                Assert.True(model.SelectedDetail.IsChannelOrTriggerSelected);
                Assert.Contains("ExternalAgent", model.SelectedDetail.SafetyNotice, StringComparison.Ordinal);
                Assert.Contains("SafetyGate", model.SelectedDetail.SafetyNotice, StringComparison.Ordinal);

                var agentTarget = canvas.HitTargets.First(target => target.Kind == "agent");
                ClickCanvasTarget(window, canvas, agentTarget);
                Assert.Equal(agentTarget.Id, model.SelectedTopologyNodeId);
                Assert.True(model.SelectedDetail.IsAgentSelected);
                Assert.Contains(view.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(), tb => tb.Text == model.SelectedDetail.Title);

                canvas.AdvanceAnimation(0.28);
                Dispatcher.UIThread.RunJobs();
                RenderViewToPng(view, outputFile);
                Assert.True(new FileInfo(outputFile).Length > 1024);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                app.RequestedThemeVariant = previousTheme;
            }

            return Task.CompletedTask;
        });

    private static void LayoutAndFlush(Window window)
    {
        window.Measure(new Size(PreviewWidth, PreviewHeight));
        window.Arrange(new Rect(0, 0, PreviewWidth, PreviewHeight));
        Dispatcher.UIThread.RunJobs();
    }

    private static void ClickCanvasTarget(Window window, Control canvas, TopologyHitTarget target)
    {
        var windowPoint = canvas.TranslatePoint(target.Center, window)
            ?? throw new InvalidOperationException($"Unable to map canvas hit target '{target.Id}' to window coordinates.");
        window.MouseDown(windowPoint, MouseButton.Left);
        window.MouseUp(windowPoint, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void RenderViewToPng(Control view, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        using var bitmap = new RenderTargetBitmap(new PixelSize(PreviewWidth, PreviewHeight), new Vector(96, 96));
        bitmap.Render(view);
        bitmap.Save(outputPath, PngBitmapEncoderOptions.Default);
    }

    private static (JsonElement Payload, IReadOnlyDictionary<string, JsonElement> SpaceDetails) BuildSampleFabricSnapshot()
    {
        const string localId = "0f1e2d3c4b5a69788796a5b4c3d2e1f00f1e2d3c4b5a69788796a5b4c3d2e1f0";
        const string peerGpuId = "aa11bb22cc33dd44ee55ff6600112233445566778899aabbccddeeff00112233";
        const string peerEdgeId = "bb22cc33dd44ee55ff6600112233445566778899aabbccddeeff001122334455";
        const string peerBuildId = "cc33dd44ee55ff6600112233445566778899aabbccddeeff0011223344556677";
        const string peerRelayId = "dd44ee55ff6600112233445566778899aabbccddeeff00112233445566778899";

        var spaceCoreId = new string('1', 64);
        var spaceGpuId = new string('2', 64);
        var spaceEdgeId = new string('3', 64);

        var payloadNode = new JsonObject
        {
            ["revision"] = 42UL,
            ["endpoint"] = new JsonObject
            {
                ["endpoint_id"] = localId,
                ["runtime_version"] = "1.0.0-dsh",
                ["online"] = true,
                ["mdns_active"] = true,
            },
            ["spaces"] = new JsonArray
            {
                new JsonObject
                {
                    ["space_id"] = spaceCoreId,
                    ["name"] = "core-cluster",
                    ["owner_endpoint_id"] = localId,
                    ["member_count"] = 3,
                    ["generation"] = 5UL,
                    ["chain_hash"] = new string('a', 64),
                    ["revoked_count"] = 0UL,
                },
                new JsonObject
                {
                    ["space_id"] = spaceGpuId,
                    ["name"] = "gpu-lab",
                    ["owner_endpoint_id"] = localId,
                    ["member_count"] = 2,
                    ["generation"] = 3UL,
                    ["chain_hash"] = new string('b', 64),
                    ["revoked_count"] = 0UL,
                },
                new JsonObject
                {
                    ["space_id"] = spaceEdgeId,
                    ["name"] = "edge-sync",
                    ["owner_endpoint_id"] = peerEdgeId,
                    ["member_count"] = 2,
                    ["generation"] = 2UL,
                    ["chain_hash"] = new string('c', 64),
                    ["revoked_count"] = 1UL,
                },
            },
            ["control_sync"] = new JsonObject
            {
                ["peer_endpoint_ids"] = new JsonArray(peerGpuId, peerEdgeId, peerBuildId, peerRelayId),
            },
            ["connections"] = new JsonArray
            {
                new JsonObject { ["endpoint_id"] = peerGpuId, ["state"] = "connected", ["path"] = "direct", ["alias"] = "A100-Node" },
                new JsonObject { ["endpoint_id"] = peerBuildId, ["state"] = "connected", ["path"] = "mdns", ["alias"] = "BuildBox-LAN" },
                new JsonObject { ["endpoint_id"] = peerRelayId, ["state"] = "connected", ["path"] = "relay", ["alias"] = "Remote-Relay" },
                new JsonObject { ["endpoint_id"] = peerEdgeId, ["state"] = "offline", ["path"] = "offline", ["alias"] = "Edge-Worker" },
            },
            ["public_relay_fallbacks"] = new JsonArray("https://relay.dsh.internal"),
            ["control_rounds"] = new JsonArray
            {
                new JsonObject
                {
                    ["timestamp_ms"] = 1733442600000L,
                    ["peer_count"] = 3,
                    ["peer_endpoint_id"] = peerGpuId,
                    ["outcome"] = "synced",
                    ["detail"] = "gen=5 verified",
                },
            },
            ["observed_relay_state"] = new JsonObject
            {
                ["private_relay_provider_running"] = false,
                ["public_relay_connected"] = true,
            },
            ["reachability"] = new JsonObject
            {
                ["state"] = "Ready",
                ["direct"] = true,
                ["relayed"] = true,
            },
            ["recent_echo_summary"] = new JsonObject
            {
                ["successes"] = 18UL,
                ["failures"] = 0UL,
            },
        };

        var coreMembers = new JsonObject
        {
            ["space_id"] = spaceCoreId,
            ["members"] = new JsonArray
            {
                MemberGrant(peerBuildId, true, true, true, true, true, true, true, true),
                MemberGrant(peerRelayId, true, false, true, false, true, false, true, true),
            },
        };
        var gpuMembers = new JsonObject
        {
            ["space_id"] = spaceGpuId,
            ["members"] = new JsonArray
            {
                MemberGrant(peerGpuId, true, true, true, true, true, true, true, true),
            },
        };
        var edgeMembers = new JsonObject
        {
            ["space_id"] = spaceEdgeId,
            ["members"] = new JsonArray
            {
                MemberGrant(peerEdgeId, true, false, false, false, false, false, true, false),
            },
        };

        using var payloadDoc = JsonDocument.Parse(payloadNode.ToJsonString());
        using var coreDoc = JsonDocument.Parse(coreMembers.ToJsonString());
        using var gpuDoc = JsonDocument.Parse(gpuMembers.ToJsonString());
        using var edgeDoc = JsonDocument.Parse(edgeMembers.ToJsonString());

        var details = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [spaceCoreId] = coreDoc.RootElement.Clone(),
            [spaceGpuId] = gpuDoc.RootElement.Clone(),
            [spaceEdgeId] = edgeDoc.RootElement.Clone(),
        };
        return (payloadDoc.RootElement.Clone(), details);
    }

    private static JsonObject MemberGrant(
        string endpointId,
        bool filesRead,
        bool filesWrite,
        bool exec,
        bool shell,
        bool proxy,
        bool process,
        bool agent,
        bool service)
        => new()
        {
            ["endpoint_id"] = endpointId,
            ["files_read"] = filesRead,
            ["files_write"] = filesWrite,
            ["exec"] = exec,
            ["shell"] = shell,
            ["proxy"] = proxy,
            ["process"] = process,
            ["agent"] = agent,
            ["service"] = service,
            ["revoked"] = false,
        };

    private static (RemoteMeshSnapshot Snapshot, IReadOnlyList<RoomMessage> Messages) BuildSampleMeshSnapshot()
    {
        var now = 1733442600000L;
        var plannerId = AgentId.Create("agent-planner-01");
        var coderId = AgentId.Create("agent-coder-02");
        var reviewerId = AgentId.Create("agent-reviewer-03");
        var fabricId = AgentId.Create("agent-fabric-04");

        List<AgentProfile> agents =
        [
            new(plannerId, "Planner-Core", "任务编排与分派", AgentBackendKind.Local, SessionId.Create("sess-plan-1"), [SessionId.Create("sess-plan-1")], AgentLifecycleState.Active, "workstation-01"),
            new(coderId, "Coder-Fleet", "并行构建与修复", AgentBackendKind.Fleet, SessionId.Create("sess-code-2"), [SessionId.Create("sess-code-2")], AgentLifecycleState.Idle, "build-box"),
            new(reviewerId, "Reviewer-A2A", "跨节点审阅", AgentBackendKind.A2a, null, [], AgentLifecycleState.Suspended, "peer-a2a"),
            new(fabricId, "Daemon-Fabric", "远端硬件探针", AgentBackendKind.Fabric, SessionId.Create("sess-fab-4"), [SessionId.Create("sess-fab-4")], AgentLifecycleState.Active, "gpu-lab"),
        ];

        List<RemoteExecutionTarget> targets =
        [
            new("local:subagent", AgentBackendKind.Local, "Subagent Sandbox"),
            new("fleet:build-box", AgentBackendKind.Fleet, "Fleet BuildBox"),
            new("a2a:peer-review", AgentBackendKind.A2a, "A2A Peer Gateway"),
            new("plugin:workflow", AgentBackendKind.Plugin, "Workflow Pipeline"),
            new("acp:ide-bridge", AgentBackendKind.Acp, "ACP Session Adapter"),
            new("fabric:gpu-lab", AgentBackendKind.Fabric, "Fabric QUIC Target"),
        ];

        var archRoomId = RoomId.Create("room-arch-council");
        var triageRoomId = RoomId.Create("room-release-triage");
        List<CollaborationRoom> rooms =
        [
            new(archRoomId, "架构审阅室", "owner-lead", new RoomPolicy(AllowCollaboratorApprovals: false),
                [
                    new("owner-lead", PrincipalKind.Human, "Owner", RoomRole.Owner, now),
                    new(plannerId.Value, PrincipalKind.Agent, "Planner-Core", RoomRole.AgentParticipant, now, AgentId: plannerId),
                    new(coderId.Value, PrincipalKind.Agent, "Coder-Fleet", RoomRole.AgentParticipant, now, AgentId: coderId),
                ],
                now,
                now),
            new(triageRoomId, "发布阻断值守", "owner-lead", new RoomPolicy(AllowCollaboratorApprovals: true),
                [
                    new(fabricId.Value, PrincipalKind.Agent, "Daemon-Fabric", RoomRole.AgentParticipant, now, AgentId: fabricId),
                ],
                now,
                now),
        ];

        List<RoomMessage> roomMessages =
        [
            new("m1", archRoomId, 1, "owner-lead", PrincipalKind.Human, "Owner", "请对 PR #156 进行无反射绑定校验。", now - 120_000),
            new("m2", archRoomId, 2, plannerId.Value, PrincipalKind.Agent, "Planner-Core", "已分派 Coder-Fleet 在独立 worktree 编译核验。", now - 60_000, TargetAgentId: coderId),
            new("m3", archRoomId, 3, coderId.Value, PrincipalKind.Agent, "Coder-Fleet", "x:CompileBindings=True 校验通过，准备输出报告。", now - 10_000),
        ];

        List<DiscoveredAgentCard> discovered =
        [
            new("card-reviewer", "RemoteReviewer", "独立代码审计节点", AgentBackendKind.A2a, "https://peer.dsh.local/a2a", ["review", "diff", "security"]),
            new("card-indexer", "SymbolIndexer", "语义索引候选节点", AgentBackendKind.Acp, "acp://10.0.4.18:7443", ["symbols", "callgraph"]),
        ];

        List<AgentTrustRecord> trust =
        [
            new("card-reviewer", "RemoteReviewer", "https://peer.dsh.local/a2a", AgentTrustStatus.Trusted,
                new AgentTrustPermissions(true, true, true, true, true, false), "owner-lead", now),
            new("card-indexer", "SymbolIndexer", "acp://10.0.4.18:7443", AgentTrustStatus.PendingApproval,
                new AgentTrustPermissions(true, false, true, false, false, false), "owner-lead", now),
        ];

        List<ChannelBinding> channels =
        [
            new("bind-gh", "github", "DeepSeek/Harness#pr", plannerId, archRoomId, SecretRef: "kv://github/webhook-hmac"),
            new("bind-slack", "slack", "#ops-alerts", fabricId, triageRoomId, SecretRef: "kv://slack/signing-secret"),
        ];

        List<AutomationTriggerRule> triggers =
        [
            new("trig-ci", "CI Failure Triage", "github", "workflow_run.failed", coderId, "定位并修复失败构建步骤", true, true, now),
            new("trig-alert", "GPU Stall Watch", "webhook", "gpu.watchdog.stall", fabricId, "采集现场栈与显存状态", true, true, now),
        ];

        var snapshot = new RemoteMeshSnapshot(
            agents,
            targets,
            rooms,
            discovered,
            trust,
            channels,
            triggers,
            ["kv://github/webhook-hmac", "kv://slack/signing-secret"]);

        return (snapshot, roomMessages);
    }
}
