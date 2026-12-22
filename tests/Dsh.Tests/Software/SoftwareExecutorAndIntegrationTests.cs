using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Safety;
using Dsh.WebBridge;
using Dsh.Software;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Execution;
using Dsh.Software.Gui;
using Dsh.Software.Platform;
using Dsh.Software.Serialization;
using Dsh.Software.Storage;
using Dsh.Software.Tools;
using Dsh.Subprocess;
using Dsh.Transport;
using Dsh.Workspace;

namespace Dsh.Tests;

/** End-to-end tests for real ProcessCommandRunner/SubprocessService, SoftwareExecutor, SafetyBoundary spawn gates, RPC, and GUI view models. */
public sealed class SoftwareExecutorAndIntegrationTests : IDisposable
{
    private readonly string _root = TempTree.CreateDirectory("software-int");

    public void Dispose() => TempTree.Delete(_root);

    [Fact]
    public async Task SoftwareService_RealSubprocessExecutesOverlayInstallVerifiesBinaryAndScrubsAndRedactsSecrets()
    {
        var binDir = Path.Combine(_root, "bin");
        Directory.CreateDirectory(binDir);
        var markerScript = OperatingSystem.IsWindows()
            ? Path.Combine(binDir, "demo-real.cmd")
            : Path.Combine(binDir, "demo-real");

        var overlayPath = Path.Combine(_root, "real-overlay.yaml");
        var redactedToken = string.Concat("ghp_", "0123456789abcdefghijklmnopqrstuvwxyz");
        var installCmd = OperatingSystem.IsWindows()
            ? $"echo SECRET={redactedToken}; Set-Content -Path '{markerScript}' -Value '@echo off`r`necho demo-real 3.1.4'"
            : $"echo SECRET={redactedToken}; printf '#!/bin/sh\\necho demo-real 3.1.4\\n' > '{markerScript}' && chmod +x '{markerScript}'";
        File.WriteAllText(overlayPath, $$"""
            env:
              path:
                - "{{binDir.Replace("\\", "/", StringComparison.Ordinal)}}"
            tools:
              demo-real:
                desc: "Real subprocess test CLI"
                detect:
                  cmd: "demo-real --version"
                  version: 'demo-real (\S+)'
                install:
                  - { run: {{JsonSerializer.Serialize(installCmd)}} }
            """);

        var home = new HarnessHome(Path.Combine(_root, "dsh-home"));
        using var service = new SoftwareService(
            home,
            new SoftwareOptions { CatalogOverlayPaths = [overlayPath] },
            homeDirOverride: _root);

        var before = await service.ExplainAsync("demo-real", TestContext.Current.CancellationToken);
        Assert.Equal("demo-real", before.Item.Id);
        Assert.False(before.Item.Present);

        List<SoftwareRunEvent> events = [];
        var plan = await service.PlanAsync("install", ["demo-real"], cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(plan.PlanId);
        var run = await service.RunAsync(
            "run-real-1",
            "install",
            ["demo-real"],
            planId: plan.PlanId,
            onEvent: ev => events.Add(ev),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(run.Succeeded);
        Assert.Equal((1, 1, 0), (run.Ok, run.Total, run.Failed));
        Assert.Contains(events, e => e.Event == "unit_done" && e.Outcome == "ok" && e.Version == "3.1.4");
        Assert.DoesNotContain(events, e => e.Line is not null && e.Line.Contains("0123456789", StringComparison.Ordinal));

        var after = await service.ExplainAsync("demo-real", TestContext.Current.CancellationToken);
        Assert.True(after.Item.Present);
        Assert.Equal("3.1.4", after.Item.Version);
        Assert.Equal("managed", after.Item.Ownership);

        // Consuming the same single-use planId a second time must fail fast rather than silently re-planning.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RunAsync("run-real-2", "install", ["demo-real"], planId: plan.PlanId, cancellationToken: TestContext.Current.CancellationToken));

        var doctor = service.Doctor();
        Assert.Equal(SoftwareService.EngineVersion, doctor.EngineVersion);
        Assert.Empty(doctor.Warnings);
        Assert.False(doctor.StateDir.StartsWith(home.CachePath, StringComparison.OrdinalIgnoreCase));

        // Durable state.json (managed ownership + Seen) must survive clearing the cache directory.
        Assert.True(after.Item.Seen);
        if (Directory.Exists(home.CachePath))
            Directory.Delete(home.CachePath, recursive: true);
        service.InvalidateCache();
        var afterCacheClear = await service.QuerySnapshotAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(afterCacheClear.Items.Single(i => i.Status.Id == "ripgrep").Status.Seen);
        var retained = Assert.Single(afterCacheClear.Items, i => i.Status.Id == "demo-real");
        Assert.Equal("managed", retained.Status.Ownership);
        Assert.True(retained.Status.Seen);
    }

    [Fact]
    public async Task AgentTools_PlanOnceRunOnceAndEnforceProcessSpawnSafetyBoundary()
    {
        var home = new HarnessHome(Path.Combine(_root, "tools-home"));
        var overlayPath = Path.Combine(_root, "tool-overlay.json");
        File.WriteAllText(overlayPath, """
            {
              "tools": {
                "sample-pkg": {
                  "desc": "Sample pkg",
                  "detect": { "cmd": "sample-pkg --version", "version": "v(\\S+)" },
                  "install": [{ "run": "install sample-pkg" }]
                },
                "fresh-pkg": {
                  "desc": "Fresh pkg",
                  "detect": { "cmd": "fresh-pkg --version", "version": "v(\\S+)" },
                  "install": [{ "run": "install fresh-pkg" }]
                }
              }
            }
            """);

        var currentSafety = new SafetySettings { AutoApprove = false };
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var runtime = new ToolRuntime(ctx);
        _ = new LlmRuntime(ctx);
        _ = new SafetyPolicySource(ctx, () => new HarnessSettings { Safety = currentSafety });
        _ = ApprovalService.Register(ctx);
        var sessionId = SessionId.Create(Guid.NewGuid().ToString("N"));
        var session = Session.Create(sessionId, null, new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = sessionId,
            Cwd = _root,
            CreatedAt = 0,
            IsSeeded = false,
        });
        session.Append(new TurnStartPayload(1));
        using var agent = new AgentLoopAgent(ctx, sessionId, new AgentOptions(), session, _ => 0);

        var countingRunner = new CountingScriptedRunner();
        using var service = new SoftwareService(home, new SoftwareOptions { CatalogOverlayPaths = [overlayPath] }, ctx, homeDirOverride: _root, runnerOverride: countingRunner);
        using var tools = new SoftwareTools(service).Register(ctx);

        var statusTool = runtime.Get("software_status")!;
        var installTool = runtime.Get("software_install")!;
        Assert.True(statusTool.IsConcurrencySafe?.Invoke(JsonDocument.Parse("{}").RootElement));
        Assert.True(installTool.MediatesFileAccess);

        // 0. software_plan omits plan_id, and ExplainAsync reuses cached snapshot probes.
        using (ApprovalAnswerers.AutoApprove(ctx))
        {
            var planResult = await runtime.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Name = "software_plan",
                Arguments = JsonDocument.Parse("""{"items":["sample-pkg"]}""").RootElement,
                Agent = agent,
                Signal = TestContext.Current.CancellationToken,
            });
            var planSuccess = Assert.IsType<ToolExecutionResult.Success>(planResult);
            Assert.False(planSuccess.Value.TryGetProperty("plan_id", out _));
        }
        Assert.Equal(1, countingRunner.ProbeCount("sample-pkg"));
        Assert.Equal(1, countingRunner.ProbeCount("fresh-pkg"));

        _ = await service.ExplainAsync("sample-pkg", TestContext.Current.CancellationToken);
        Assert.Equal(1, countingRunner.ProbeCount("sample-pkg"));

        // Editing an overlay file must invalidate SoftwareService's probe cache immediately without waiting for TTL expiry.
        File.WriteAllText(overlayPath, """
            {
              "tools": {
                "sample-pkg": {
                  "desc": "Sample pkg",
                  "detect": { "cmd": "sample-pkg --version", "version": "v(\\S+)" },
                  "install": [{ "run": "install sample-pkg" }]
                },
                "fresh-pkg": {
                  "desc": "Fresh pkg",
                  "detect": { "cmd": "fresh-pkg --version", "version": "v(\\S+)" },
                  "install": [{ "run": "install fresh-pkg" }]
                },
                "overlay-added-pkg": {
                  "desc": "Added after edit",
                  "install": [{ "run": "install overlay-added-pkg" }]
                }
              }
            }
            """);
        var afterOverlayEdit = await service.QuerySnapshotAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains(afterOverlayEdit.Items, item => item.Status.Id == "overlay-added-pkg");

        // 1. User denial rejects software_install before running.
        using (ApprovalAnswerers.DenyAll(ctx))
        {
            var denied = await runtime.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Name = "software_install",
                Arguments = JsonDocument.Parse("""{"items":["sample-pkg"]}""").RootElement,
                Agent = agent,
                Signal = TestContext.Current.CancellationToken,
            });
            Assert.True(denied.IsError);
        }

        // 2. A blacklist rule matching intent "spawn" must block software_install even with AutoApprove = true.
        currentSafety = new SafetySettings
        {
            AutoApprove = true,
            Blacklist = new Dictionary<string, PermissionMatcher>(StringComparer.Ordinal)
            {
                ["deny-software-spawn"] = new PermissionMatcher { Tool = ["software_install"], Intent = "spawn" },
            },
        };
        var blacklisted = await runtime.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
            Name = "software_install",
            Arguments = JsonDocument.Parse("""{"items":["sample-pkg"]}""").RootElement,
            Agent = agent,
            Signal = TestContext.Current.CancellationToken,
        });
        Assert.True(blacklisted.IsError);

        // Both failed runs share the 30s probe cache so each tool in the catalog was probed only once after overlay edit.
        Assert.Equal(2, countingRunner.ProbeCount("sample-pkg"));
        Assert.Equal(2, countingRunner.ProbeCount("fresh-pkg"));

        // 3. Approved install reuses cached Plan probes and verifies post-install once (2 + 1 = 3 total).
        currentSafety = new SafetySettings { AutoApprove = false };
        using (ApprovalAnswerers.AutoApprove(ctx))
        {
            var approved = await runtime.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
                Name = "software_install",
                Arguments = JsonDocument.Parse("""{"items":["fresh-pkg"]}""").RootElement,
                Agent = agent,
                Signal = TestContext.Current.CancellationToken,
            });
            var success = Assert.IsType<ToolExecutionResult.Success>(approved);
            Assert.False(success.IsError);
            Assert.True(success.Value.GetProperty("succeeded").GetBoolean());
            Assert.Equal(3, countingRunner.ProbeCount("fresh-pkg"));
        }

        // 4. Cold cache ExplainAsync probes once and caches for repeat ExplainAsync calls; Plan -> Run reuses it and verifies once.
        var coldHome = new HarnessHome(Path.Combine(_root, "tools-cold-home"));
        var coldRunner = new CountingScriptedRunner();
        var coldCtx = new Context();
        _ = new SystemPrompt(coldCtx, new SystemPromptConfig());
        var coldRuntime = new ToolRuntime(coldCtx);
        _ = new LlmRuntime(coldCtx);
        _ = new SafetyPolicySource(coldCtx, () => new HarnessSettings { Safety = new SafetySettings { AutoApprove = true } });
        _ = ApprovalService.Register(coldCtx);
        using var coldAgent = new AgentLoopAgent(coldCtx, sessionId, new AgentOptions(), session, _ => 0);
        using var coldService = new SoftwareService(coldHome, new SoftwareOptions { CatalogOverlayPaths = [overlayPath] }, coldCtx, homeDirOverride: _root, runnerOverride: coldRunner);
        using var coldTools = new SoftwareTools(coldService).Register(coldCtx);
        _ = await coldService.ExplainAsync("sample-pkg", TestContext.Current.CancellationToken);
        _ = await coldService.ExplainAsync("sample-pkg", TestContext.Current.CancellationToken);
        Assert.Equal(1, coldRunner.ProbeCount("sample-pkg"));
        Assert.Equal(0, coldRunner.ProbeCount("fresh-pkg"));
        var coldExec = await coldRuntime.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create(Guid.NewGuid().ToString("N")),
            Name = "software_install",
            Arguments = JsonDocument.Parse("""{"items":["sample-pkg"]}""").RootElement,
            Agent = coldAgent,
            Signal = TestContext.Current.CancellationToken,
        });
        var coldSuccess = Assert.IsType<ToolExecutionResult.Success>(coldExec);
        Assert.False(coldSuccess.IsError);
        Assert.True(coldSuccess.Value.GetProperty("succeeded").GetBoolean());
        Assert.Equal(2, coldRunner.ProbeCount("sample-pkg"));
    }

    [Fact(Timeout = 180000)]
    public async Task HostRpc_RoundTripsSoftwareStatusAndExplain()
    {
        await using var host = await HarnessHostFixture.CreateAsync("swr", TestContext.Current.CancellationToken);
        await using var client = await host.ConnectAsync("software-client", TestContext.Current.CancellationToken);

        Assert.True(client.Supports(SoftwareProtocol.Capability));

        var snapshot = await client.Software.StatusAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(snapshot.Available);
        Assert.NotEmpty(snapshot.Items);

        var explain = await client.Software.ExplainAsync("ripgrep", TestContext.Current.CancellationToken);
        Assert.Equal("ripgrep", explain.Item.Id);

        // Disabling @deepseek-ai/dsh-software removes backend Software and stops advertising software.manage.
        var manager = host.Environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        _ = await manager.DisableAsync("@deepseek-ai/dsh-software");
        Assert.Null(host.Backend.Software);
        _ = await client.InfoAsync(TestContext.Current.CancellationToken);
        Assert.False(client.Supports(SoftwareProtocol.Capability));
        await Assert.ThrowsAsync<StreamJsonRpc.RemoteMethodNotFoundException>(() => client.Software.StatusAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using var disabledClient = await host.ConnectAsync("software-disabled-client", TestContext.Current.CancellationToken);
        Assert.False(disabledClient.Supports(SoftwareProtocol.Capability));
        await Assert.ThrowsAsync<StreamJsonRpc.RemoteMethodNotFoundException>(() => disabledClient.Software.StatusAsync(cancellationToken: TestContext.Current.CancellationToken));

        using var guiVm = new SoftwarePageViewModel(
            (_, _) => Task.FromResult<IWorkspaceHost>(disabledClient),
            ["local"],
            "local",
            autoLoad: false);
        await guiVm.RefreshAsync();
        Assert.False(guiVm.IsCapabilityAvailable);
        Assert.Empty(guiVm.Items);

        _ = await manager.EnableAsync("@deepseek-ai/dsh-software");
        Assert.NotNull(host.Backend.Software);

        // Existing client and GUI page opened while plugin was disabled pick up the live capability and load snapshots without reconnecting.
        await guiVm.RefreshAsync();
        Assert.True(disabledClient.Supports(SoftwareProtocol.Capability));
        Assert.True(guiVm.IsCapabilityAvailable);
        Assert.NotEmpty(guiVm.Items);
        guiVm.SelectedCategory = SoftwarePageViewModel.CategoryRecommended;
        guiVm.SearchText = "ripgrep";
        guiVm.OnlyMissing = true;

        // Disabling at runtime revokes the client's cached capability on refresh and returns the GUI to unsupported state.
        _ = await manager.DisableAsync("@deepseek-ai/dsh-software");
        Assert.Null(host.Backend.Software);
        await guiVm.RefreshAsync();
        Assert.False(disabledClient.Supports(SoftwareProtocol.Capability));
        Assert.False(guiVm.IsCapabilityAvailable);
        Assert.Empty(guiVm.Items);
        Assert.Empty(guiVm.LogLines);
        Assert.Equal(0, guiVm.PendingLogCount);
        Assert.Equal([SoftwarePageViewModel.CategoryAll, SoftwarePageViewModel.CategoryRecommended], guiVm.Categories);
        Assert.Equal(SoftwarePageViewModel.CategoryAll, guiVm.SelectedCategory);
        Assert.Equal("", guiVm.SearchText);
        Assert.False(guiVm.OnlyMissing);
        await Assert.ThrowsAsync<StreamJsonRpc.RemoteMethodNotFoundException>(() => disabledClient.Software.StatusAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 180000)]
    public async Task MachineConnection_AndWebBridge_SyncCapabilitiesOnRuntimePluginToggle()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("swb", ct);
        await using var bridge = WebBridgeServer.Start(new WebBridgeOptions(host.Root, 0));
        var access = new BridgeAccess(bridge.Port, LocalEndpointToken.Read(WebBridgeEndpoint.PortFile(host.Root))!);
        await access.WaitForMachinesAsync(states => states.Values.All(state => state == "Connected"), TimeSpan.FromSeconds(10), ct);
        var cookies = await access.LoginAsync(ct);
        using var rpcSocket = await access.ConnectWebSocketAsync(cookies, access.Origin, ct);
        using var viewSocket = await access.ConnectWebSocketAsync(cookies, access.Origin, ct);
        _ = await WebSocketRpc.ReceiveUntilAsync(viewSocket, message =>
            HasBridgeViewWithCapability(message, SoftwareProtocol.Capability, expected: true));

        await using var fleet = new FleetClient(
            [MachineSpec.Local(host.Root, "swm")],
            new FleetOptions { ClientName = "sw-fleet-cap", AutoReconnect = false });
        fleet.Start();
        await fleet.WaitSettledAsync(ct);
        var machine = Assert.Single(fleet.Machines);
        Assert.Contains(SoftwareProtocol.Capability, machine.Hello!.Capabilities!);
        var stateChangedCount = 0;
        machine.StateChanged += _ => Interlocked.Increment(ref stateChangedCount);

        var initialHello = await WebSocketRpc.RequestAsync(rpcSocket, 1, HostProtocol.MethodHello, null);
        Assert.Contains(SoftwareProtocol.Capability, CapabilitiesFrom(initialHello));

        var manager = host.Environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        _ = await manager.DisableAsync("@deepseek-ai/dsh-software");

        var disabledInfo = await WebSocketRpc.RequestAsync(rpcSocket, 2, HostProtocol.MethodInfo, null);
        Assert.DoesNotContain(SoftwareProtocol.Capability, CapabilitiesFrom(disabledInfo));
        var disabledHello = await WebSocketRpc.RequestAsync(rpcSocket, 3, HostProtocol.MethodHello, null);
        Assert.DoesNotContain(SoftwareProtocol.Capability, CapabilitiesFrom(disabledHello));
        _ = await WebSocketRpc.ReceiveUntilAsync(viewSocket, message =>
            HasBridgeViewWithCapability(message, SoftwareProtocol.Capability, expected: false));

        var lease = await ((IWorkspaceMachine)machine).WaitConnectedAsync(ct);
        _ = await lease.Client.InfoAsync(ct);
        Assert.True(Volatile.Read(ref stateChangedCount) > 0);
        Assert.DoesNotContain(SoftwareProtocol.Capability, machine.Hello!.Capabilities!);
        Assert.DoesNotContain(SoftwareProtocol.Capability, machine.Info!.Capabilities!);

        _ = await manager.EnableAsync("@deepseek-ai/dsh-software");
        var enabledInfo = await WebSocketRpc.RequestAsync(rpcSocket, 4, HostProtocol.MethodInfo, null);
        Assert.Contains(SoftwareProtocol.Capability, CapabilitiesFrom(enabledInfo));
        var enabledHello = await WebSocketRpc.RequestAsync(rpcSocket, 5, HostProtocol.MethodHello, null);
        Assert.Contains(SoftwareProtocol.Capability, CapabilitiesFrom(enabledHello));
        _ = await WebSocketRpc.ReceiveUntilAsync(viewSocket, message =>
            HasBridgeViewWithCapability(message, SoftwareProtocol.Capability, expected: true));

        _ = await lease.Client.InfoAsync(ct);
        Assert.Contains(SoftwareProtocol.Capability, machine.Hello!.Capabilities!);
        Assert.Contains(SoftwareProtocol.Capability, machine.Info!.Capabilities!);
        return;

        static bool HasBridgeViewWithCapability(JsonElement message, string capability, bool expected)
        {
            if (!message.TryGetProperty("method", out var method) || method.GetString() != BridgeProtocol.NotificationView)
                return false;
            var view = message.GetProperty("params");
            var helloCaps = CapabilitiesFrom(view.GetProperty("Hello"));
            var infoCaps = CapabilitiesFrom(view.GetProperty("Info"));
            return helloCaps.Contains(capability, StringComparer.Ordinal) == expected
                && infoCaps.Contains(capability, StringComparer.Ordinal) == expected;
        }

        static List<string> CapabilitiesFrom(JsonElement element)
            => element.ValueKind == JsonValueKind.Object && element.TryGetProperty("Capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
                ? [.. caps.EnumerateArray().Select(item => item.GetString() ?? "")]
                : [];
    }

    [Fact]
    public async Task SoftwarePageViewModel_AndNewSessionViewModel_ManageRecommendedAndOptionalAgentTools()
    {
        var fakeHost = new FakeWorkspaceHost();
        using var vm = new SoftwarePageViewModel(
            (_, _) => Task.FromResult<IWorkspaceHost>(fakeHost),
            ["local"],
            "local",
            autoLoad: false);

        await vm.RefreshAsync();
        Assert.Equal(2, vm.Items.Count);
        Assert.True(vm.IsCapabilityAvailable);

        vm.OnlyMissing = true;
        var missing = Assert.Single(vm.Items);
        Assert.Equal("ripgrep", missing.Id);

        await vm.InstallSelectedAsync();
        Assert.Contains(vm.LogLines, line => line.Contains("ripgrep", StringComparison.Ordinal));
        Assert.True(fakeHost.SoftwareDomain.RipgrepInstalled);
        Assert.NotNull(fakeHost.SoftwareDomain.LastRunPlanId);

        // Optional external ACP/CLI coding agents resolve via RemoteAgentCatalogEntry.SoftwareItemId inside NewSessionViewModel.
        await using var host = await HarnessHostFixture.CreateAsync(
            "sws",
            TestContext.Current.CancellationToken,
            decorateBackend: backend =>
            {
                var installed = false;
                return new CatalogSwappingBackend(backend, () => installed, () => installed = true);
            });
        var fleetOptions = new FleetOptions();
        await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
            new MachineStore(new HarnessHome(host.Root)),
            fleetOptions,
            () => new FleetClient([MachineSpec.Local(host.Root, MachineSpec.LocalName)], fleetOptions)));
        var fleetActions = new FleetSessionActions(fleet);
        using var newSession = new NewSessionViewModel(fleet, fleetActions, MachineSpec.LocalName, _root);
        fleet.Start();

        for (var i = 0; i < 60 && !newSession.HasInstallableMissingAgents; i++)
            await Task.Delay(50, TestContext.Current.CancellationToken);

        var installAction = Assert.Single(newSession.InstallableMissingAgents);
        Assert.Equal("codex", installAction.CatalogId);

        await newSession.InstallMissingAgentCommand.ExecuteAsync(installAction);
        Assert.Empty(newSession.InstallableMissingAgents);
        Assert.True(newSession.Agents.Single(a => a.Entry.AgentKind == "codex").IsAvailable);
    }

    [Fact]
    public async Task ProcessCommandRunner_FastPathsSimpleCommandsPreservesShellOperatorsAndScrubsSecrets()
    {
        Assert.NotNull(SoftwareShell.TryParseSimpleCommand("rg --version", "linux"));
        Assert.NotNull(SoftwareShell.TryParseSimpleCommand("winget list --id BurntSushi.ripgrep --exact", "windows"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("echo a | cat", "linux"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("foo && bar", "linux"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("PATH=\"$PATH:/sbin\" lspci --version", "linux"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("test -d \"$HOME\"", "linux"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("command -v git", "linux"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("Get-Command git", "windows"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("pwsh -NoProfile -Command echo", "windows"));

        var hostFacts = SoftwareFacts.Probe(homeDirOverride: _root);
        var winFacts = hostFacts with { Os = "windows" };
        using var runner = new ProcessCommandRunner();

        // Missing simple binary returns 127 immediately without spawning a shell.
        var started = System.Diagnostics.Stopwatch.StartNew();
        var missing = await runner.CaptureAsync(
            "definitely-missing-software-probe-xyz --version",
            winFacts,
            _root,
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        started.Stop();
        Assert.Equal(127, missing.ExitCode);
        Assert.Contains("not found", missing.Stderr, StringComparison.OrdinalIgnoreCase);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(2), $"Missing binary probe took {started.Elapsed.TotalMilliseconds:0}ms");

        // Shell operators execute via SubprocessService and redact emitted credentials.
        var hostPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        var piped = await runner.CaptureAsync(
            "echo fast-path-one; echo sk-0123456789abcdefghij",
            hostFacts,
            hostPath,
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, piped.ExitCode);
        Assert.Contains("fast-path-one", piped.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-0123456789abcdefghij", piped.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryParseSimpleCommand_SupportsQuotedPathsAndExecutesSpacedPaths()
    {
        var winSpaced = SoftwareShell.TryParseSimpleCommand("'C:\\Program Files\\Git\\cmd\\git.exe' --version", "windows");
        Assert.NotNull(winSpaced);
        Assert.Equal(@"C:\Program Files\Git\cmd\git.exe", winSpaced.Value.Executable);
        Assert.Equal(["--version"], winSpaced.Value.Arguments);

        var winDouble = SoftwareShell.TryParseSimpleCommand("\"C:\\Program Files\\Git\\cmd\\git.exe\" --version", "windows");
        Assert.NotNull(winDouble);
        Assert.Equal(@"C:\Program Files\Git\cmd\git.exe", winDouble.Value.Executable);
        Assert.Equal(["--version"], winDouble.Value.Arguments);

        var winEscapedSingle = SoftwareShell.TryParseSimpleCommand("'C:\\Users\\O''Brien\\App Data\\tool.exe' --flag \"hello world\"", "windows");
        Assert.NotNull(winEscapedSingle);
        Assert.Equal(@"C:\Users\O'Brien\App Data\tool.exe", winEscapedSingle.Value.Executable);
        Assert.Equal(["--flag", "hello world"], winEscapedSingle.Value.Arguments);

        var posixEscaped = SoftwareShell.TryParseSimpleCommand("'/opt/my tools/O'\\''Brien/rg' --version", "linux");
        Assert.NotNull(posixEscaped);
        Assert.Equal("/opt/my tools/O'Brien/rg", posixEscaped.Value.Executable);
        Assert.Equal(["--version"], posixEscaped.Value.Arguments);

        var dpkg = SoftwareShell.TryParseSimpleCommand("dpkg-query -W -f='${Version}\\n' git", "linux");
        Assert.NotNull(dpkg);
        Assert.Equal("dpkg-query", dpkg.Value.Executable);
        Assert.Equal(["-W", "-f=${Version}\\n", "git"], dpkg.Value.Arguments);

        Assert.Null(SoftwareShell.TryParseSimpleCommand("'C:\\Program Files\\git.exe --version", "windows"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("'' --version", "windows"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("'C:\\Program Files\\PowerShell\\7\\pwsh.exe' -Command echo", "windows"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("\"%ProgramFiles%\\git.exe\" --version", "windows"));
        Assert.Null(SoftwareShell.TryParseSimpleCommand("\"$env:ProgramFiles\\git.exe\" --version", "windows"));

        var hostFacts = SoftwareFacts.Probe(homeDirOverride: _root);
        var spacedDir = Path.Combine(_root, "dir with spaces");
        Directory.CreateDirectory(spacedDir);
        using var runner = new ProcessCommandRunner();

        if (OperatingSystem.IsWindows())
        {
            var batchPath = Path.Combine(spacedDir, "probe tool.cmd");
            File.WriteAllText(batchPath, "@echo off\r\necho spaced-ok %1\r\n");
            var cmd = $"{SoftwareShell.Quote(batchPath, hostFacts.Os)} --version";
            var res = await runner.CaptureAsync(cmd, hostFacts, spacedDir, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("spaced-ok --version", res.Stdout, StringComparison.Ordinal);
        }
        else
        {
            var scriptPath = Path.Combine(spacedDir, "probe tool");
            File.WriteAllText(scriptPath, "#!/bin/sh\necho \"spaced-ok $1\"\n");
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var cmd = $"{SoftwareShell.Quote(scriptPath, hostFacts.Os)} --version";
            var res = await runner.CaptureAsync(cmd, hostFacts, spacedDir, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(0, res.ExitCode);
            Assert.Contains("spaced-ok --version", res.Stdout, StringComparison.Ordinal);
        }
    }

    [Fact(Timeout = 30000)]
    public async Task ProcessCommandRunner_TimeoutKillsTreeAndDoesNotHangOnLeakedPipeHandles()
    {
        var hostFacts = SoftwareFacts.Probe(homeDirOverride: Path.GetTempPath());
        var hostPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        var pidFile = Path.Combine(_root, "grandchild.pid");
        using var runner = new ProcessCommandRunner();

        var timeout = OperatingSystem.IsWindows() ? TimeSpan.FromMilliseconds(1500) : TimeSpan.FromMilliseconds(400);
        var maxElapsed = OperatingSystem.IsWindows() ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(4);
        var cmd = OperatingSystem.IsWindows()
            ? "Write-Output before-hang; cmd /c \"start /b ping -n 10 127.0.0.1\"; Start-Sleep -Seconds 10"
            : $"echo before-hang; ( sh -c 'echo $$ >> \"$1\"; exec sleep 10' _ {SoftwareShell.QuotePosix(pidFile)} </dev/null & ); sleep 10";

        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var output = await runner.CaptureAsync(cmd, hostFacts, hostPath, timeout, TestContext.Current.CancellationToken);
            sw.Stop();

            Assert.True(output.TimedOut);
            Assert.Equal(-1, output.ExitCode);
            Assert.Contains("before-hang", output.Stdout, StringComparison.Ordinal);
            Assert.True(sw.Elapsed < maxElapsed, $"CaptureAsync hung for {sw.Elapsed.TotalMilliseconds:0}ms after timeout");

            List<string> streamed = [];
            var streamSw = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() => runner.StreamAsync(
                cmd, hostFacts, hostPath, Path.GetTempPath(), timeout, line =>
                {
                    lock (streamed)
                        streamed.Add(line);
                }, TestContext.Current.CancellationToken));
            streamSw.Stop();
            Assert.Contains(streamed, line => line.Contains("before-hang", StringComparison.Ordinal));
            Assert.True(streamSw.Elapsed < maxElapsed, $"StreamAsync hung for {streamSw.Elapsed.TotalMilliseconds:0}ms after timeout");
        }
        finally
        {
            if (File.Exists(pidFile))
            {
                foreach (var line in File.ReadAllLines(pidFile))
                {
                    if (int.TryParse(line.Trim(), out var pid))
                    {
                        try
                        {
                            using var proc = System.Diagnostics.Process.GetProcessById(pid);
                            if (!proc.HasExited)
                                proc.Kill(entireProcessTree: true);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            }
        }
    }

    [Fact]
    public async Task ProcessCommandRunner_StreamAsyncDrainsAndFlushesTrailingOutputWithoutNewline()
    {
        var hostFacts = SoftwareFacts.Probe(homeDirOverride: _root);
        var hostPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        using var runner = new ProcessCommandRunner();
        var cmd = OperatingSystem.IsWindows()
            ? "[Console]::Out.Write(\"first-line`ntrailing-no-newline\")"
            : "printf 'first-line\\ntrailing-no-newline'";

        List<string> lines = [];
        var code = await runner.StreamAsync(cmd, hostFacts, hostPath, _root, TimeSpan.FromSeconds(10), line =>
        {
            lock (lines)
                lines.Add(line);
        }, TestContext.Current.CancellationToken);

        Assert.Equal(0, code);
        Assert.Contains("first-line", lines);
        Assert.Contains("trailing-no-newline", lines);
    }

    [Fact]
    public async Task SoftwarePageViewModel_CancelRunAsyncCancelsInFlightRunWithoutDisposalRace()
    {
        var fakeHost = new FakeWorkspaceHost();
        fakeHost.SoftwareDomain.RunStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeHost.SoftwareDomain.BlockRunUntilCancelled = true;
        using var vm = new SoftwarePageViewModel(
            (_, _) => Task.FromResult<IWorkspaceHost>(fakeHost),
            ["local"],
            "local",
            autoLoad: false);

        await vm.RefreshAsync();
        vm.OnlyMissing = true;
        var runTask = vm.InstallSelectedAsync();
        await fakeHost.SoftwareDomain.RunStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await vm.CancelRunAsync();
        await runTask;

        Assert.True(fakeHost.SoftwareDomain.CancelCalled);
        Assert.False(vm.IsRunning);
    }

    [Fact]
    public async Task Round3Fixes_PreservePartialCacheUtf8BoundaryAndOwnershipBoundary()
    {
        // 1. Overlay editing dsh-recommended updates SoftwareCatalogRegistry.IsRecommended(catalog, id).
        var customDoc = CatalogLoader.LoadFromTexts(("rec.yaml", """
            bundles:
              dsh-recommended:
                items: ["officecli"]
            tools:
              officecli:
                install: [{ run: "echo officecli" }]
            """)).Document;
        Assert.True(SoftwareCatalogRegistry.IsRecommended(customDoc, "officecli"));

        // 2. Partial invalidation after installing one tool preserves cached probes for unrelated tools.
        var home = new HarnessHome(Path.Combine(_root, "partial-home"));
        var overlayPath = Path.Combine(_root, "partial-overlay.json");
        File.WriteAllText(overlayPath, """
            {
              "tools": {
                "sample-pkg": {
                  "detect": { "cmd": "sample-pkg --version", "version": "v(\\S+)" },
                  "install": [{ "run": "install sample-pkg" }]
                },
                "fresh-pkg": {
                  "detect": { "cmd": "fresh-pkg --version", "version": "v(\\S+)" },
                  "install": [{ "run": "install fresh-pkg" }]
                }
              }
            }
            """);
        var runner = new CountingScriptedRunner();
        using var service = new SoftwareService(home, new SoftwareOptions { CatalogOverlayPaths = [overlayPath] }, homeDirOverride: _root, runnerOverride: runner);
        _ = await service.QuerySnapshotAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, runner.ProbeCount("sample-pkg"));
        Assert.Equal(1, runner.ProbeCount("fresh-pkg"));

        _ = await service.RunAsync("partial-run-1", "install", ["sample-pkg"], cancellationToken: TestContext.Current.CancellationToken);
        _ = await service.QuerySnapshotAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, runner.ProbeCount("fresh-pkg"));

        // 3. ClassifyOwnership rejects sibling home directory prefixes (e.g. /home/user2/bin/tool for /home/user).
        var fakeHome = Path.Combine(_root, "user");
        var siblingBin = Path.Combine(_root, "user2", "bin", OperatingSystem.IsWindows() ? "ripgrep.exe" : "ripgrep");
        Directory.CreateDirectory(fakeHome);
        Directory.CreateDirectory(Path.GetDirectoryName(siblingBin)!);
        File.WriteAllText(siblingBin, "stub");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(siblingBin, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var siblingFacts = new SoftwareFacts("linux", "x86_64", "user", fakeHome, Path.Combine(_root, "state"), Path.Combine(_root, "config"));
        var statusList = await SoftwareStatusProbe.ProbeSnapshotAsync(
            CatalogLoader.LoadFromTexts(("probe.yaml", $$"""
                tools:
                  sibling-pkg:
                    bins: [{{JsonSerializer.Serialize(siblingBin)}}]
                    install:
                      - run: "echo install"
                """)).Document,
            new SoftwareState(),
            siblingFacts,
            Path.GetDirectoryName(siblingBin)!,
            runner,
            LatestFetchMode.CacheOnly,
            stateStore: null,
            concurrency: 1,
            TestContext.Current.CancellationToken);
        var siblingStatus = Assert.Single(statusList, s => s.Id == "sibling-pkg");
        Assert.Equal("external", siblingStatus.Ownership);

        // 4. StreamAsync holds back incomplete trailing UTF-8 multibyte bytes until completion.
        if (!OperatingSystem.IsWindows())
        {
            using var utf8Runner = new ProcessCommandRunner();
            List<string> lines = [];
            var cmd = """printf '\346\210\220\345\212'; sleep 0.08; printf '\237\345\256\211\350\243\205\n'""";
            var exitCode = await utf8Runner.StreamAsync(
                cmd,
                siblingFacts,
                Environment.GetEnvironmentVariable("PATH") ?? "",
                _root,
                TimeSpan.FromSeconds(10),
                lines.Add,
                TestContext.Current.CancellationToken);
            Assert.Equal(0, exitCode);
            var decoded = Assert.Single(lines);
            Assert.DoesNotContain('\uFFFD', decoded);
            Assert.Equal("成功安装", decoded);
        }

        // 5. ExecutableLookup on Windows prefers .cmd shim over extensionless sibling when includeExtensionlessFallback is true.
        var shimDir = Path.Combine(_root, "win-shim");
        Directory.CreateDirectory(shimDir);
        var bareShim = Path.Combine(shimDir, "fixture-cli");
        var cmdShim = Path.Combine(shimDir, "fixture-cli.cmd");
        File.WriteAllText(bareShim, "#!/bin/sh\n");
        File.WriteAllText(cmdShim, "@echo fixture");
        var winResolved = ExecutableLookup.ResolveFile(bareShim, windows: true, osOverride: "windows", requireExecuteBit: false, includeExtensionlessFallback: true);
        Assert.Equal(cmdShim, winResolved);
    }

    [Fact]
    public async Task Round4Fixes_HandleWindowsCmdWithoutDetectCmd_SinglePathScan_AndLargeGuiLogBatch()
    {
        // 1. Default version probe without detect.cmd handles Windows .cmd scripts cleanly and CaptureArgvAsync wraps scripts via shell.
        using var runner = new ProcessCommandRunner();
        if (OperatingSystem.IsWindows())
        {
            var winBinDir = Path.Combine(_root, "win-probe-bin");
            Directory.CreateDirectory(winBinDir);
            var cmdToolPath = Path.Combine(winBinDir, "cmdprobe.cmd");
            File.WriteAllText(cmdToolPath, "@echo off\r\necho cmdprobe 2.4.1\r\n");

            var winCatalog = CatalogLoader.LoadFromTexts(("win-cmd.yaml", """
                tools:
                  cmdprobe:
                    bins: ["cmdprobe"]
                    install:
                      - run: "echo install"
                """)).Document;
            var winFacts = SoftwareFacts.Probe(homeDirOverride: _root);
            var winProbe = await SoftwareStatusProbe.ProbeToolAsync(
                "cmdprobe",
                winCatalog.Tools["cmdprobe"],
                winCatalog,
                winFacts,
                winBinDir,
                runner,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(winProbe.Present);
            Assert.Equal("2.4.1", winProbe.Version);
            Assert.Equal(cmdToolPath, winProbe.Path);
        }
        else
        {
            var probeBinDir = Path.Combine(_root, "posix-probe-bin");
            Directory.CreateDirectory(probeBinDir);
            var toolPath = Path.Combine(probeBinDir, "myprobe");
            File.WriteAllText(toolPath, "#!/bin/sh\necho \"myprobe 2.4.1 $1\"\n");
            File.SetUnixFileMode(toolPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var posixFacts = new SoftwareFacts("linux", "x86_64", "user", _root, Path.Combine(_root, "st"), Path.Combine(_root, "cfg"));
            var catalog = CatalogLoader.LoadFromTexts(("posix-probe.yaml", """
                tools:
                  myprobe:
                    bins: ["myprobe"]
                    install:
                      - run: "echo install"
                """)).Document;
            var probe = await SoftwareStatusProbe.ProbeToolAsync(
                "myprobe",
                catalog.Tools["myprobe"],
                catalog,
                posixFacts,
                probeBinDir,
                runner,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(probe.Present);
            Assert.Equal("2.4.1", probe.Version);

            // CaptureAsync with pre-resolved executable does not scan effectivePath again via Which.
            var preResolved = await runner.CaptureAsync(
                "unlisted-tool --flag",
                resolvedExecutable: toolPath,
                posixFacts,
                effectivePath: Path.Combine(_root, "empty-path"),
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken);
            Assert.Equal(0, preResolved.ExitCode);
            Assert.Contains("2.4.1 --flag", preResolved.Stdout, StringComparison.Ordinal);

            // ProbeToolAsync with detect.cmd forwards FindFirstBinary result via 6-arg CaptureAsync so PATH is scanned once.
            var trackingRunner = new ResolvedTrackingRunner(runner);
            var detectCatalog = CatalogLoader.LoadFromTexts(("posix-detect.yaml", """
                tools:
                  myprobe:
                    bins: ["myprobe"]
                    detect:
                      cmd: "myprobe --version"
                      version: "myprobe\\s+(\\S+)"
                    install:
                      - run: "echo install"
                """)).Document;
            var trackedProbe = await SoftwareStatusProbe.ProbeToolAsync(
                "myprobe",
                detectCatalog.Tools["myprobe"],
                detectCatalog,
                posixFacts,
                probeBinDir,
                trackingRunner,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(trackedProbe.Present);
            Assert.Equal("2.4.1", trackedProbe.Version);
            Assert.Equal(toolPath, trackingRunner.LastResolvedExecutable);

            // ResolveExecutionArgv for Windows routes .cmd/.bat/.ps1 through PowerShell rather than direct CreateProcess.
            var fakeWinDir = Path.Combine(_root, "fake-win-bin");
            Directory.CreateDirectory(fakeWinDir);
            File.WriteAllText(Path.Combine(fakeWinDir, "npmtool.cmd"), "@echo npmtool 1.0.0\r\n");
            var fakeWinFacts = new SoftwareFacts("windows", "x86_64", "user", _root, Path.Combine(_root, "st"), Path.Combine(_root, "cfg"));
            var winArgv = ProcessCommandRunner.ResolveExecutionArgv("npmtool --version", fakeWinFacts, fakeWinDir);
            Assert.True(
                Path.GetFileName(winArgv[0]) is "powershell.exe" or "pwsh.exe" or "pwsh",
                $"unexpected shell executable: {winArgv[0]}");
            Assert.Contains("-EncodedCommand", winArgv);
        }

        // 2. Single FlushPendingLogs batch exceeding MaxLogLines keeps only trailing MaxLogLines lines,
        //    and switching to an unsupported machine clears logs and filter/category state.
        var burstHost = new FakeWorkspaceHost();
        var unsupportedHost = new FakeWorkspaceHost { SoftwareSupported = false };
        var totalLines = SoftwarePageViewModel.MaxLogLines + 250;
        burstHost.SoftwareDomain.BurstLogCount = totalLines;
        Queue<Action> uiQueue = new();
        using var vm = new SoftwarePageViewModel(
            (machine, _) => Task.FromResult<IWorkspaceHost>(machine == "unsupported" ? unsupportedHost : burstHost),
            ["local", "unsupported"],
            "local",
            autoLoad: false,
            dispatch: uiQueue.Enqueue);

        var refreshTask = vm.RefreshAsync();
        while (uiQueue.Count > 0)
            uiQueue.Dequeue()();
        await refreshTask;

        vm.SelectedCategory = "base";
        vm.SearchText = "rip";
        vm.OnlyMissing = true;
        Assert.Contains("base", vm.Categories);

        vm.SelectedItem = Assert.Single(vm.Items, item => item.Id == "ripgrep");
        var installTask = vm.InstallSelectedAsync();
        await installTask;
        Assert.Equal(SoftwarePageViewModel.MaxLogLines, vm.PendingLogCount);
        while (uiQueue.Count > 0)
            uiQueue.Dequeue()();

        Assert.Equal(SoftwarePageViewModel.MaxLogLines, vm.LogLines.Count);
        // FakeSoftwareDomain appends one unit_done event after the burst lines, shifting the retained window by 1.
        Assert.Contains($"burst-{totalLines - SoftwarePageViewModel.MaxLogLines + 1}", vm.LogLines[0], StringComparison.Ordinal);
        Assert.Contains($"burst-{totalLines - 1}", vm.LogLines[^2], StringComparison.Ordinal);
        Assert.Contains("ripgrep", vm.LogLines[^1], StringComparison.Ordinal);

        vm.SelectedMachine = "unsupported";
        while (uiQueue.Count > 0)
            uiQueue.Dequeue()();
        await vm.RefreshAsync();
        while (uiQueue.Count > 0)
            uiQueue.Dequeue()();
        Assert.False(vm.IsCapabilityAvailable);
        Assert.Empty(vm.LogLines);
        Assert.Equal(0, vm.PendingLogCount);
        Assert.Equal([SoftwarePageViewModel.CategoryAll, SoftwarePageViewModel.CategoryRecommended], vm.Categories);
        Assert.Equal(SoftwarePageViewModel.CategoryAll, vm.SelectedCategory);
        Assert.Equal("", vm.SearchText);
        Assert.False(vm.OnlyMissing);
    }

    [Fact]
    public async Task SwitchingMachines_CancelsAndIgnoresSlowPreviousSnapshotLoad()
    {
        var ct = TestContext.Current.CancellationToken;
        var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aCancelled = false;

        var hostA = new FakeWorkspaceHost();
        hostA.SoftwareDomain.CustomStatus = new RemoteSoftwareSnapshot(
            true,
            true,
            "1.0-A",
            [new RemoteSoftwareItem("tool-from-a", "tool", "base", "installed", true, "1.0.0", "managed")]);
        var hostB = new FakeWorkspaceHost();
        hostB.SoftwareDomain.CustomStatus = new RemoteSoftwareSnapshot(
            true,
            true,
            "2.0-B",
            [new RemoteSoftwareItem("tool-from-b", "tool", "base", "installed", true, "2.0.0", "managed")]);

        async Task<IWorkspaceHost> ResolveAsync(string machine, CancellationToken token)
        {
            if (machine == "A")
            {
                token.Register(() => aCancelled = true);
                aStarted.TrySetResult();
                await aRelease.Task.WaitAsync(ct);
                return hostA;
            }
            bStarted.TrySetResult();
            await bRelease.Task.WaitAsync(token);
            return hostB;
        }

        using var vm = new SoftwarePageViewModel(ResolveAsync, ["A", "B"], "A", autoLoad: false);
        var bFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SoftwarePageViewModel.IsLoading) && vm.SelectedMachine == "B" && !vm.IsLoading)
                bFinished.TrySetResult();
        };

        var loadA = vm.RefreshAsync();
        await aStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(vm.IsLoading);

        vm.SelectedMachine = "B";
        await bStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(aCancelled);
        Assert.True(vm.IsLoading);

        // Even if host A resolves after cancellation while B is still loading, A must not overwrite B or clear IsLoading.
        aRelease.SetResult();
        await loadA;
        Assert.Empty(vm.Items);
        Assert.Null(vm.EngineVersion);
        Assert.True(vm.IsLoading);

        bRelease.SetResult();
        await bFinished.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var itemB = Assert.Single(vm.Items);
        Assert.Equal("tool-from-b", itemB.Id);
        Assert.Equal("engine 2.0-B", vm.EngineVersion);
        Assert.True(vm.IsCapabilityAvailable);
        Assert.False(vm.IsLoading);
    }

    private sealed class CountingScriptedRunner : ISoftwareCommandRunner
    {
        private readonly HashSet<string> _installed = new(StringComparer.Ordinal);
        private int _sampleProbeCount;
        private int _freshProbeCount;

        public int ProbeCount(string toolId) => toolId switch
        {
            "sample-pkg" => Volatile.Read(ref _sampleProbeCount),
            "fresh-pkg" => Volatile.Read(ref _freshProbeCount),
            _ => 0,
        };

        public void Reset()
        {
            Interlocked.Exchange(ref _sampleProbeCount, 0);
            Interlocked.Exchange(ref _freshProbeCount, 0);
        }

        public int RecommendedConcurrency(int requestedJobs) => requestedJobs;

        public Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken)
        {
            foreach (var toolId in new[] { "sample-pkg", "fresh-pkg" })
            {
                if (!command.Contains($"{toolId} --version", StringComparison.Ordinal))
                    continue;
                if (toolId == "sample-pkg")
                    Interlocked.Increment(ref _sampleProbeCount);
                else
                    Interlocked.Increment(ref _freshProbeCount);
                return Task.FromResult(_installed.Contains(toolId)
                    ? new CommandOutput(0, "v1.0.0", "")
                    : new CommandOutput(127, "", "not found"));
            }
            return Task.FromResult(new CommandOutput(1, "", ""));
        }

        public Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken, ToolRunContext? runContext = null)
        {
            foreach (var toolId in new[] { "sample-pkg", "fresh-pkg" })
            {
                if (!command.Contains(toolId, StringComparison.Ordinal))
                    continue;
                _installed.Add(toolId);
                onLine($"installing {toolId}...");
            }
            return Task.FromResult(0);
        }

        public Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken)
            => Task.FromResult(new HttpQueryResult(404, ""));

        public Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private sealed class FakeWorkspaceHost : IWorkspaceHost
    {
        public bool SoftwareSupported { get; set; } = true;
        public HostHelloResponse Hello => new(true, HostProtocol.Version, HostProtocol.ReleaseVersion, null, SoftwareSupported ? [SoftwareProtocol.Capability] : []);
        public bool Supports(string capability) => SoftwareSupported && capability == SoftwareProtocol.Capability;
        public Task<long> PingAsync(CancellationToken cancellationToken = default) => Task.FromResult(1L);
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new HostInfo(HostProtocol.Version, HostProtocol.ReleaseVersion, "linux", "/tmp"));
        public Task<bool> ShutdownAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
        public IWorkspaceAgents Agent => throw new NotSupportedException();
        public T? GetCapability<T>() where T : class => null;
        public IWorkspaceFiles Files => throw new NotSupportedException();
        public IWorkspaceGit Git => throw new NotSupportedException();
        public IWorkspaceNotifications Notifications => throw new NotSupportedException();
        public IWorkspaceSessionEditing SessionEditing => throw new NotSupportedException();
        public IWorkspacePlugins Plugins => throw new NotSupportedException();
        public IWorkspaceNetwork Network => throw new NotSupportedException();
        public IWorkspaceTerminals Pty => throw new NotSupportedException();
        public FakeSoftwareDomain SoftwareDomain { get; } = new();
        public IWorkspaceSoftware Software => SoftwareDomain;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, CancellationToken cancellationToken = default, RemoteModelRoute? route = null, RemoteProviderSpec? provider = null) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteSessionSnapshot> GetSessionSnapshotFromAsync(string sessionId, long fromEvent, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task InterruptAsync(string sessionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public IAsyncEnumerable<RemotePendingChange> PendingChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> RespondApprovalAsync(string requestId, bool allow, string? reason = null, CancellationToken cancellationToken = default, bool rememberForSession = false, bool cancelled = false) => throw new NotSupportedException();
        public Task<bool> RespondQuestionAsync(string requestId, IReadOnlyList<RemoteQuestionAnswerItem> answers, CancellationToken cancellationToken = default, string status = "answered", string? reason = null) => throw new NotSupportedException();
        public Task<RemotePendingList> ListPendingAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<RemoteSessionSummary>> ListHostSessionsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteSessionSummary>>([]);
        public IAsyncEnumerable<RemoteSessionChange> HostSessionChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<RemoteSubagentChange> SubagentChangesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeSoftwareDomain : IWorkspaceSoftware
    {
        public bool RipgrepInstalled { get; private set; }
        public string? LastRunPlanId { get; private set; }
        public bool BlockRunUntilCancelled { get; set; }
        public int BurstLogCount { get; set; }
        public TaskCompletionSource? RunStarted { get; set; }
        public bool CancelCalled { get; private set; }
        public RemoteSoftwareSnapshot? CustomStatus { get; set; }

        public Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest = false, CancellationToken cancellationToken = default)
            => Task.FromResult(CustomStatus ?? new RemoteSoftwareSnapshot(
                true,
                true,
                "1.0.0",
                [
                    new RemoteSoftwareItem("gh", "tool", "base", "installed", true, "2.67.0", "managed", Description: "GitHub CLI", IsRecommended: true),
                    new RemoteSoftwareItem("ripgrep", "tool", "base", RipgrepInstalled ? "installed" : "missing", RipgrepInstalled, RipgrepInstalled ? "14.1.0" : null, RipgrepInstalled ? "managed" : null, Description: "Fast recursive grep (with PCRE2)", IsRecommended: true),
                ]));

        public Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwarePlan(
                [new RemoteSoftwarePlanUnit("ripgrep", "tool", operation, "winget", "user", [new RemoteSoftwarePlanStep("install", "winget install --id BurntSushi.ripgrep.MSVC --exact --silent --accept-package-agreements --accept-source-agreements --scope user")], [], "requested")],
                [],
                PlanId: "fake-plan-id"));

        public async Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force = false, Action<RemoteSoftwareEvent>? onEvent = null, string? planId = null, CancellationToken cancellationToken = default)
        {
            LastRunPlanId = planId;
            if (BlockRunUntilCancelled)
            {
                RunStarted?.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            RipgrepInstalled = true;
            if (BurstLogCount > 0)
            {
                for (var i = 0; i < BurstLogCount; i++)
                    onEvent?.Invoke(new RemoteSoftwareEvent(runId, "line", 0, "ripgrep", Line: $"burst-{i}"));
            }
            else
            {
                onEvent?.Invoke(new RemoteSoftwareEvent(runId, "line", 0, "ripgrep", Line: "installed ripgrep"));
            }
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "unit_done", 0, "ripgrep", Outcome: "ok", Version: "14.1.0"));
            return new RemoteSoftwareRunResult(runId, true, 1, 1, 0);
        }

        public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken = default)
        {
            CancelCalled = true;
            return Task.FromResult(true);
        }

        public Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteSoftwareExplain(
                new RemoteSoftwareItem(itemId, "tool", "base", "ripgrep", RipgrepInstalled),
                "Fast recursive grep (with PCRE2)",
                "rg --version",
                RipgrepInstalled ? 0 : 1,
                RipgrepInstalled ? "ripgrep 14.1.0" : "not found"));
    }

    private sealed class CatalogSwappingBackend(
        IRemoteHostBackend inner,
        Func<bool> isInstalled,
        Action markInstalled) : IRemoteHostBackend, IRemoteAgentBackend, IRemoteSoftwareBackend
    {
        public HostPendingDecisions Pending => inner.Pending;
        public HostSessionRegistry Sessions => inner.Sessions;
        public Task<HostInfo> InfoAsync(CancellationToken cancellationToken) => inner.InfoAsync(cancellationToken);
        public IRemoteSessionBackend Session => inner.Session;
        public IRemoteAgentBackend Agent => this;
        public IRemotePtyBackend? Pty => inner.Pty;
        public HostFileSystem? Files => inner.Files;
        public HostGitService? Git => inner.Git;
        public HostNotificationCenter? Notifications => inner.Notifications;
        public IRemoteSessionEditingBackend? SessionEditing => inner.SessionEditing;
        public IRemotePluginsBackend? Plugins => inner.Plugins;
        public IRemoteNetworkBackend? Network => inner.Network;
        public IRemoteSoftwareBackend Software => this;
        public IRemoteEditorBackend? Editor => inner.Editor;

        public Task<IReadOnlyList<RemoteAgentCatalogEntry>> AgentCatalogAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<RemoteAgentCatalogEntry>>(
            [
                new RemoteAgentCatalogEntry(HostAgentKinds.Dsharp, "DSH", HostSessionKinds.Harness, true, false, false, true, false),
                new RemoteAgentCatalogEntry("codex", "Codex", "codex", isInstalled(), true, true, true, false, SoftwareItemId: "codex"),
            ]);

        public Task<RemoteSessionSummary> StartAgentAsync(RemoteAgentStartRequest request, CancellationToken cancellationToken)
            => inner.Agent!.StartAgentAsync(request, cancellationToken);
        public Task PromptAgentAsync(string sessionId, string text, MessageAttribution? attribution, CancellationToken cancellationToken)
            => inner.Agent!.PromptAgentAsync(sessionId, text, attribution, cancellationToken);
        public Task CancelAgentAsync(string sessionId, CancellationToken cancellationToken)
            => inner.Agent!.CancelAgentAsync(sessionId, cancellationToken);
        public Task StopAgentAsync(string sessionId, CancellationToken cancellationToken)
            => inner.Agent!.StopAgentAsync(sessionId, cancellationToken);
        public Task<RemoteSessionSummary> ResumeAgentAsync(string sessionId, CancellationToken cancellationToken)
            => inner.Agent!.ResumeAgentAsync(sessionId, cancellationToken);

        public Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwareSnapshot(true, true, "1.0.0", []));
        public Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwarePlan([], []));
        public Task<RemoteSoftwareRunResult> RunAsync(string runId, string operation, IReadOnlyList<string> items, bool force, Action<RemoteSoftwareEvent>? onEvent, string? planId = null, CancellationToken cancellationToken = default)
        {
            markInstalled();
            onEvent?.Invoke(new RemoteSoftwareEvent(runId, "line", 0, "codex", Line: "codex installed"));
            return Task.FromResult(new RemoteSoftwareRunResult(runId, true, 1, 1, 0));
        }
        public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken)
            => Task.FromResult(new RemoteSoftwareExplain(new RemoteSoftwareItem(itemId, "tool", "ai-agents", itemId, isInstalled())));
    }

    private sealed class ResolvedTrackingRunner(ISoftwareCommandRunner inner) : ISoftwareCommandRunner
    {
        public string? LastResolvedExecutable { get; private set; }
        public int RecommendedConcurrency(int requestedJobs) => inner.RecommendedConcurrency(requestedJobs);
        public Task<CommandOutput> CaptureAsync(string command, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken)
            => inner.CaptureAsync(command, facts, effectivePath, timeout, cancellationToken);
        public Task<CommandOutput> CaptureAsync(string command, string? resolvedExecutable, SoftwareFacts facts, string effectivePath, TimeSpan timeout, CancellationToken cancellationToken)
        {
            LastResolvedExecutable = resolvedExecutable;
            return inner.CaptureAsync(command, resolvedExecutable, facts, effectivePath, timeout, cancellationToken);
        }
        public Task<int> StreamAsync(string command, SoftwareFacts facts, string effectivePath, string workingDirectory, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken, ToolRunContext? runContext = null)
            => inner.StreamAsync(command, facts, effectivePath, workingDirectory, timeout, onLine, cancellationToken, runContext);
        public Task<HttpQueryResult> HttpGetAsync(string url, CancellationToken cancellationToken) => inner.HttpGetAsync(url, cancellationToken);
        public Task<HttpDownloadResult> HttpDownloadToTempAsync(string url, string targetDirectory, CancellationToken cancellationToken) => inner.HttpDownloadToTempAsync(url, targetDirectory, cancellationToken);
    }
}
