using System.Runtime.CompilerServices;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Host;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Plugins.Sandbox;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Runtime.Composition;
using Dsh.Runtime.Events;
using Dsh.Tui;
using Dsh.Workspace;
using static Dsh.Tests.PluginMentionTestSupport;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class PluginMentionTests(PluginMentionLocalHostFixture localHostFixture) : IClassFixture<PluginMentionLocalHostFixture>
{
    [Fact]
    public async Task MainViewModel_AtMention_ShowsLivePluginEnabledState_AndInsertsCanonicalToken()
    {
        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        var manager = env.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        await manager.DisableAsync(TodoPackage);
        await HeadlessGui.RunAsync(async () =>
        {
            await using var vm = new MainViewModel(env.App, await env.OpenChatAsync());

            var disabled = await WaitForTodoSuggestionAsync(vm, "@dsh-tool 请检查状态", "@dsh-tool".Length, "disabled");
            vm.ConfirmSuggestionCommand.Execute(disabled);
            Assert.Equal("@[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo)  请检查状态", vm.Composer.Input);
            Assert.False(vm.IsSuggestionOpen);

            await manager.EnableAsync(TodoPackage);
            var enabled = await WaitForTodoSuggestionAsync(vm, "@dsh-tool", "@dsh-tool".Length, "enabled");
            Assert.Contains("enabled", enabled.Description, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task MainViewModel_RemoteMention_UsesCooldownOnFailure_DoesNotFallbackToLocal_AndPreservesOrdering()
    {
        var ct = TestContext.Current.CancellationToken;
        var localHost = localHostFixture.Host;
        var failingBackend = (FailingPluginsBackend?)null;
        await using var remoteHost = await HarnessHostFixture.CreateAsync("rpm-remote", ct, decorateBackend: inner => failingBackend = new FailingPluginsBackend(inner));
        var project = Path.Combine(remoteHost.Environment.App.Home.Root, "remote-mention-project");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "dsh-remote.txt"), "remote");
        var registry = remoteHost.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var sessionId = SessionId.Create($"dsh-session-{Guid.NewGuid():N}");
        var handle = await registry.Create(new CreateAgentOptions(sessionId, project, new AgentOptions("test", "test-model")), ct);
        await handle.Agent.WhenIdle();
        await remoteHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(handle.Agent.Session);

        await HeadlessGui.RunAsync(async () =>
        {
            var options = FleetConnectionTests.TestOptions with { ClientName = "remote-plugin-mention-gui" };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(localHost.Environment.App.Home), options,
                () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(remoteHost.Root, "remote")], options)));
            var chat = await HostChatSession.OpenAsync(fleet, localHost.Environment.App.Home.Root, null, ct);
            try
            {
                await chat.SwitchToAsync("remote", sessionId.Value, HostSessionKinds.Harness, ct);
                await using var vm = new MainViewModel(localHost.Environment.App, chat);
                await GuiTestEnvironment.WaitForAsync(vm.Preferences, () => vm.Preferences.Status.StartsWith("插件列表读取失败", StringComparison.Ordinal));
                var callsBeforeMention = failingBackend!.ListCalls;

                vm.Composer.Input = "@dsh-";
                vm.Composer.CaretIndex = vm.Composer.Input.Length;
                await GuiTestEnvironment.WaitForAsync(vm.Suggestions, () => vm.Suggestions.Any(item => item.Label == "@dsh-remote.txt"));
                Assert.DoesNotContain(vm.Suggestions, item => item.Label == TodoPackage || item.InsertText == PluginMentionCodec.FormatToken(TodoPackage));
                var failedCallsAfterFirst = failingBackend.ListCalls;
                Assert.Equal(callsBeforeMention + 1, failedCallsAfterFirst);

                // Second keystroke within failure cooldown must not hammer the offline Plugins RPC again.
                vm.Composer.Input = "@dsh-r";
                vm.Composer.CaretIndex = vm.Composer.Input.Length;
                await GuiTestEnvironment.PumpAsync(Task.Delay(150, ct));
                Assert.Equal(failedCallsAfterFirst, failingBackend.ListCalls);

                // Content search failure sets 5s cooldown and keeps it across same-machine Fleet.Changed events; reconnect clears cooldown and resets status on recovery.
                failingBackend.ThrowOnSearch = true;
                vm.IsSearchOpen = true;
                vm.SearchText = "alpha";
                var failSearchDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < failSearchDeadline && !vm.StatusText.Contains("内容搜索失败", StringComparison.Ordinal))
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.Contains("内容搜索失败", vm.StatusText);
                var searchCallsAfterFail = failingBackend.SearchCalls;
                Assert.Equal(1, searchCallsAfterFail);

                await using var extraClient = await remoteHost.ConnectAsync("session-change-trigger", ct);
                var extraSession = await extraClient.CreateSessionAsync(project, ct);
                await GuiTestEnvironment.WaitForAsync(fleet, () => fleet.Find("remote")?.Sessions.Any(s => s.SessionId == extraSession.Id) == true);

                vm.SearchText = "alpha-next";
                await GuiTestEnvironment.PumpAsync(Task.Delay(320, ct));
                Assert.Equal(searchCallsAfterFail, failingBackend.SearchCalls);

                var remoteMachine = fleet.Find("remote")!;
                var backendBeforeRestart = failingBackend;
                await remoteHost.StopHostAsync();
                var dropDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < dropDeadline && remoteMachine.State == MachineConnectionState.Connected)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.NotEqual(MachineConnectionState.Connected, remoteMachine.State);
                await GuiTestEnvironment.PumpAsync(Task.Delay(80, ct));

                await remoteHost.StartHostAsync(ct);
                var searchBaseline = ReferenceEquals(failingBackend, backendBeforeRestart) ? searchCallsAfterFail : 0;
                failingBackend.ThrowOnSearch = false;
                var recoverProbeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < recoverProbeDeadline)
                {
                    try
                    {
                        await using var probeClient = await remoteHost.ConnectAsync("search-recover-probe", ct);
                        break;
                    }
                    catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                    {
                        await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                    }
                }
                _ = await GuiTestEnvironment.PumpAsync(remoteMachine.WaitConnectedAsync(ct));

                var searchRecoverDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < searchRecoverDeadline && (failingBackend.SearchCalls <= searchBaseline || !string.IsNullOrEmpty(vm.StatusText)))
                    await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                Assert.True(failingBackend.SearchCalls > searchBaseline);
                Assert.Equal("", vm.StatusText);
                vm.IsSearchOpen = false;

                // When Plugins RPC is healthy on remote, candidate ordering must match local (sessions -> plugins -> files).
                failingBackend.ThrowOnList = false;
                var healthyVm = new MainViewModel(localHost.Environment.App, chat);
                await using (healthyVm)
                {
                    await remoteHost.Environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!.EnableAsync(TodoPackage);
                    healthyVm.Composer.Input = "@dsh";
                    healthyVm.Composer.CaretIndex = healthyVm.Composer.Input.Length;
                    await GuiTestEnvironment.WaitForAsync(healthyVm.Suggestions, () =>
                        healthyVm.Suggestions.Any(item => item.Label == $"@{sessionId.Value}")
                        && healthyVm.Suggestions.Any(item => item.Label == TodoPackage)
                        && healthyVm.Suggestions.Any(item => item.Label == "@dsh-remote.txt"));
                    var labels = healthyVm.Suggestions.Select(item => item.Label).ToList();
                    var sessionIdx = labels.IndexOf($"@{sessionId.Value}");
                    var pluginIdx = labels.IndexOf(TodoPackage);
                    var fileIdx = labels.IndexOf("@dsh-remote.txt");
                    Assert.True(sessionIdx >= 0 && pluginIdx > sessionIdx && fileIdx > pluginIdx);
                }
            }
            finally
            {
                chat.Dispose();
            }
        });
    }

    [Fact]
    public async Task MainViewModel_RemoteMention_OfflineCappedMachine_DoesNotReconnectOrHang()
    {
        var ct = TestContext.Current.CancellationToken;
        var localHost = localHostFixture.Host;
        var totalOfflineCalls = 0;
        await using var offlineHost = await HarnessHostFixture.CreateAsync("rpm-off", ct, decorateBackend: inner => new FailingPluginsBackend(inner, () => Interlocked.Increment(ref totalOfflineCalls)) { ThrowOnList = false });
        var offSessionId = SessionId.Create($"dsh-off-{Guid.NewGuid():N}");
        var offHandle = await offlineHost.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!.Create(new CreateAgentOptions(offSessionId, offlineHost.Environment.App.Home.Root, new AgentOptions("test", "test-model")), ct);
        await offHandle.Agent.WhenIdle();
        await offlineHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(offHandle.Agent.Session);

        await HeadlessGui.RunAsync(async () =>
        {
            var cappedOptions = FleetConnectionTests.TestOptions with
            {
                ClientName = "rpm-offline-gui",
                InitialBackoff = TimeSpan.FromMilliseconds(15),
                MaxBackoff = TimeSpan.FromMilliseconds(30),
                ReconnectMaxAttempts = 1,
                ReconnectProbeInterval = TimeSpan.Zero,
            };
            await using var cappedFleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(localHost.Environment.App.Home), cappedOptions,
                () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(offlineHost.Root, "remote-off")], cappedOptions)));
            var offChat = await HostChatSession.OpenAsync(cappedFleet, localHost.Environment.App.Home.Root, null, ct);
            var reconnectStatesWhileOffline = new List<MachineConnectionState>();
            var observeOfflineStates = false;
            var remoteMachine = cappedFleet.Find("remote-off")!;
            Action<IWorkspaceMachine> onStateChanged = machine =>
            {
                if (Volatile.Read(ref observeOfflineStates) && machine.State is MachineConnectionState.Connecting or MachineConnectionState.Reconnecting or MachineConnectionState.Connected)
                {
                    lock (reconnectStatesWhileOffline)
                        reconnectStatesWhileOffline.Add(machine.State);
                }
            };
            remoteMachine.StateChanged += onStateChanged;
            try
            {
                await offChat.SwitchToAsync("remote-off", offSessionId.Value, HostSessionKinds.Harness, ct);
                await using var offVm = new MainViewModel(localHost.Environment.App, offChat);
                await offlineHost.StopHostAsync();
                var offWaitDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < offWaitDeadline && remoteMachine.State != MachineConnectionState.Offline)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);
                Volatile.Write(ref observeOfflineStates, true);

                var callsBeforeOfflineMention = Volatile.Read(ref totalOfflineCalls);
                offVm.Composer.Input = "@dsh";
                offVm.Composer.CaretIndex = offVm.Composer.Input.Length;
                await GuiTestEnvironment.WaitForAsync(offVm.Suggestions, () => offVm.Suggestions.Any(item => item.Label == $"@{offSessionId.Value}"));
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);

                // Second keystroke and Content Search keep machine Offline without waking background reconnect; after restarting host within cooldown, cooldown still suppresses immediate ListPluginsAsync hammering.
                offVm.Composer.Input = "@dsh-o";
                offVm.Composer.CaretIndex = offVm.Composer.Input.Length;
                await GuiTestEnvironment.PumpAsync(Task.Delay(120, ct));
                offVm.IsSearchOpen = true;
                offVm.SearchText = "offline query";
                await GuiTestEnvironment.PumpAsync(Task.Delay(320, ct));
                Assert.Contains("离线", offVm.StatusText);
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);
                lock (reconnectStatesWhileOffline)
                    Assert.Empty(reconnectStatesWhileOffline);
                Volatile.Write(ref observeOfflineStates, false);

                await offlineHost.StartHostAsync(ct);
                var probeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < probeDeadline)
                {
                    try
                    {
                        await using var probe = await offlineHost.ConnectAsync("probe-ready", ct);
                        break;
                    }
                    catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                    {
                        await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                    }
                }
                _ = await GuiTestEnvironment.PumpAsync(remoteMachine.WaitConnectedAsync(ct));
                offVm.Composer.Input = "@dsh-off";
                offVm.Composer.CaretIndex = offVm.Composer.Input.Length;
                await GuiTestEnvironment.PumpAsync(Task.Delay(120, ct));
                Assert.Equal(callsBeforeOfflineMention, Volatile.Read(ref totalOfflineCalls));
            }
            finally
            {
                remoteMachine.StateChanged -= onStateChanged;
                offChat.Dispose();
            }
        });
    }

    [Fact]
    public async Task MainViewModel_ReconnectAfterOfflineDisconnect_ReplaysTimelineMetadataAndGapFill()
    {
        var ct = TestContext.Current.CancellationToken;
        var localHost = localHostFixture.Host;
        var probe = new ReplayProbeState();
        await using var remoteHost = await HarnessHostFixture.CreateAsync(
            "rpm-replay-remote",
            ct,
            decorateBackend: inner => new ReplayTrackingBackend(inner, probe));
        var remoteRegistry = remoteHost.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var sessionId = SessionId.Create($"dsh-replay-{Guid.NewGuid():N}");
        var handle = await remoteRegistry.Create(new CreateAgentOptions(sessionId, remoteHost.Environment.App.Home.Root, new AgentOptions("test", "test-model")), ct);
        await handle.Agent.WhenIdle();
        var remoteSession = handle.Agent.Session;
        remoteSession.Append(new RequestHeaderPayload(
            new EpochHeader(new LlmCallConfig(Provider: "test-provider", Model: "test-model")),
            RequestHeaderReasons.Initial));
        remoteSession.Append(new TurnStartPayload(1));
        remoteSession.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn one present-message")), new SurfaceOp.Append());
        remoteSession.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        remoteSession.Append(new TurnStartPayload(2));
        remoteSession.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn two present-message")), new SurfaceOp.Append());
        remoteSession.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
        await remoteHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(remoteSession);

        await HeadlessGui.RunAsync(async () =>
        {
            var cappedOptions = FleetConnectionTests.TestOptions with
            {
                ClientName = "rpm-replay-gui",
                InitialBackoff = TimeSpan.FromMilliseconds(15),
                MaxBackoff = TimeSpan.FromMilliseconds(30),
                ReconnectMaxAttempts = 1,
                ReconnectProbeInterval = TimeSpan.Zero,
            };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(localHost.Environment.App.Home), cappedOptions,
                () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(remoteHost.Root, "remote-replay")], cappedOptions)));
            var chat = await HostChatSession.OpenAsync(fleet, localHost.Environment.App.Home.Root, null, ct);
            var remoteMachine = fleet.Find("remote-replay")!;
            try
            {
                await chat.SwitchToAsync("remote-replay", sessionId.Value, HostSessionKinds.Harness, ct);
                await remoteHost.StopHostAsync();
                var offDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < offDeadline && remoteMachine.State != MachineConnectionState.Offline)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);

                // 1. Offline initial ShowSessionAsync skips Timeline & RememberModel metadata and auto-replays them when reconnected.
                var timelineCallsBefore = Volatile.Read(ref probe.TimelineCalls);
                var resumeCallsBefore = Volatile.Read(ref probe.ResumeCalls);
                await using var vm = new MainViewModel(localHost.Environment.App, chat);
                await GuiTestEnvironment.PumpAsync(Task.Delay(150, ct));

                Assert.Empty(vm.TimelineEntries);
                Assert.Equal(timelineCallsBefore, Volatile.Read(ref probe.TimelineCalls));
                Assert.Equal(resumeCallsBefore, Volatile.Read(ref probe.ResumeCalls));
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);

                await remoteHost.StartHostAsync(ct);
                var probeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < probeDeadline)
                {
                    try
                    {
                        await using var probeClient = await remoteHost.ConnectAsync("replay-probe", ct);
                        break;
                    }
                    catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                    {
                        await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                    }
                }
                _ = await GuiTestEnvironment.PumpAsync(remoteMachine.WaitConnectedAsync(ct));

                await GuiTestEnvironment.WaitForAsync(vm.TimelineEntries, () => vm.TimelineEntries.Count == 2);
                var resumeDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < resumeDeadline && Volatile.Read(ref probe.ResumeCalls) <= resumeCallsBefore)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.True(Volatile.Read(ref probe.TimelineCalls) > timelineCallsBefore);
                Assert.True(Volatile.Read(ref probe.ResumeCalls) > resumeCallsBefore);

                // 2. A gap recorded around disconnect defers GapFill while offline and auto-backfills upon reconnect without reopening the session.
                remoteSession.Append(new TurnStartPayload(3));
                var omittedGapSeq = remoteSession.Seq;
                probe.OmitStreamSeq = omittedGapSeq;
                probe.PauseFillSeq = omittedGapSeq;
                remoteSession.Append(new UserMessagePayload(MessageFactory.CreateUserText("turn three missing-gap-message")), new SurfaceOp.Append());
                remoteSession.Append(new TurnEndPayload(3, new TurnEndReason.Completed()));

                await GuiTestEnvironment.PumpAsync(probe.FillEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Contains("缺", vm.StatusText);

                await remoteHost.StopHostAsync();
                offDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < offDeadline && remoteMachine.State != MachineConnectionState.Offline)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);

                probe.PauseFillGate.TrySetException(new IOException("disconnected during gap fill"));
                await GuiTestEnvironment.PumpAsync(Task.Delay(80, ct));
                Assert.DoesNotContain(vm.Messages, m => m.Text.Contains("missing-gap-message", StringComparison.Ordinal));

                probe.OmitStreamSeq = null;
                probe.PauseFillSeq = null;
                await remoteHost.StartHostAsync(ct);
                probeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < probeDeadline)
                {
                    try
                    {
                        await using var probeClient = await remoteHost.ConnectAsync("replay-probe-2", ct);
                        break;
                    }
                    catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                    {
                        await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                    }
                }
                _ = await GuiTestEnvironment.PumpAsync(remoteMachine.WaitConnectedAsync(ct));

                await GuiTestEnvironment.WaitForAsync(vm.Messages, () =>
                    vm.Messages.Any(m => m.Text.Contains("missing-gap-message", StringComparison.Ordinal)));
                var gapStatusDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < gapStatusDeadline && vm.StatusText.Contains("缺", StringComparison.Ordinal))
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.DoesNotContain("缺", vm.StatusText);

                // 3. When RPC fails around disconnect and the machine already reconnected before catch executes, bounded retry still loads Timeline.
                await vm.DisposeAsync();
                var sessionId2 = SessionId.Create($"dsh-replay-race-{Guid.NewGuid():N}");
                var handle2 = await remoteHost.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!
                    .Create(new CreateAgentOptions(sessionId2, remoteHost.Environment.App.Home.Root, new AgentOptions("test", "test-model")), ct);
                await handle2.Agent.WhenIdle();
                var remoteSession2 = handle2.Agent.Session;
                remoteSession2.Append(new RequestHeaderPayload(
                    new EpochHeader(new LlmCallConfig(Provider: "test-provider", Model: "test-model")),
                    RequestHeaderReasons.Initial));
                remoteSession2.Append(new TurnStartPayload(1));
                remoteSession2.Append(new UserMessagePayload(MessageFactory.CreateUserText("race turn one")), new SurfaceOp.Append());
                remoteSession2.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
                remoteSession2.Append(new TurnStartPayload(2));
                remoteSession2.Append(new UserMessagePayload(MessageFactory.CreateUserText("race turn two")), new SurfaceOp.Append());
                remoteSession2.Append(new TurnEndPayload(2, new TurnEndReason.Completed()));
                await remoteHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(remoteSession2);

                await using var raceFleet = new FleetWorkspace(new FleetWorkspaceServices(
                    new MachineStore(localHost.Environment.App.Home), cappedOptions,
                    () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(remoteHost.Root, "remote-replay")], cappedOptions)));
                using var raceChat = await HostChatSession.OpenAsync(raceFleet, localHost.Environment.App.Home.Root, null, ct);
                var raceRemoteMachine = raceFleet.Find("remote-replay")!;
                await raceChat.SwitchToAsync("remote-replay", sessionId2.Value, HostSessionKinds.Harness, ct);
                _ = await GuiTestEnvironment.PumpAsync(raceRemoteMachine.WaitConnectedAsync(ct));
                probe.HoldNextTimelineCall = true;
                await using var raceVm = new MainViewModel(localHost.Environment.App, raceChat);
                await GuiTestEnvironment.PumpAsync(probe.TimelineEntered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct));

                await remoteHost.StopHostAsync();
                offDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < offDeadline && raceRemoteMachine.State != MachineConnectionState.Offline)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.Equal(MachineConnectionState.Offline, raceRemoteMachine.State);

                await remoteHost.StartHostAsync(ct);
                probeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < probeDeadline)
                {
                    try
                    {
                        await using var probeClient = await remoteHost.ConnectAsync("replay-probe-3", ct);
                        break;
                    }
                    catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                    {
                        await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                    }
                }
                _ = await GuiTestEnvironment.PumpAsync(raceRemoteMachine.WaitConnectedAsync(ct));
                Assert.Empty(raceVm.TimelineEntries);

                probe.HoldNextTimelineCall = false;
                probe.PauseTimelineGate.TrySetException(new IOException("late timeline failure after reconnect"));
                await GuiTestEnvironment.WaitForAsync(raceVm.TimelineEntries, () => raceVm.TimelineEntries.Count == 2);
                Assert.DoesNotContain("读取失败", raceVm.StatusText);
            }
            finally
            {
                chat.Dispose();
            }
        });
    }

    [Fact]
    public async Task SubagentPanelViewModel_ExplicitOpenWhenOffline_DoesNotReconnect_AndRespectsTimeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var localHost = localHostFixture.Host;
        HangingSubagentBackend? hangBackend = null;
        await using var remoteHost = await HarnessHostFixture.CreateAsync(
            "rpm-sub-remote",
            ct,
            decorateBackend: inner => hangBackend = new HangingSubagentBackend(inner));
        var remoteRegistry = remoteHost.Environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var remoteStore = remoteHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!;
        var parentId = SessionId.Create($"dsh-sub-parent-{Guid.NewGuid():N}");
        var handle = await remoteRegistry.Create(new CreateAgentOptions(parentId, remoteHost.Environment.App.Home.Root, new AgentOptions("test", "test-model")), ct);
        await handle.Agent.WhenIdle();
        var child = SubagentTestData.AddChild(remoteStore, parentId, "offline-child", createdAt: 1, withToolCall: true);
        await remoteStore.Flush(handle.Agent.Session);
        await remoteStore.Flush(child);

        await HeadlessGui.RunAsync(async () =>
        {
            var cappedOptions = FleetConnectionTests.TestOptions with
            {
                ClientName = "rpm-sub-gui",
                InitialBackoff = TimeSpan.FromMilliseconds(15),
                MaxBackoff = TimeSpan.FromMilliseconds(30),
                ReconnectMaxAttempts = 1,
                ReconnectProbeInterval = TimeSpan.Zero,
            };
            await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
                new MachineStore(localHost.Environment.App.Home), cappedOptions,
                () => new FleetClient([MachineSpec.Local(localHost.Root), MachineSpec.Local(remoteHost.Root, "remote-sub")], cappedOptions)));
            var chat = await HostChatSession.OpenAsync(fleet, localHost.Environment.App.Home.Root, null, ct);
            var remoteMachine = fleet.Find("remote-sub")!;
            var reconnectStatesWhileOffline = new List<MachineConnectionState>();
            var observeOffline = false;
            Action<IWorkspaceMachine> onState = machine =>
            {
                if (Volatile.Read(ref observeOffline) && machine.State is MachineConnectionState.Connecting or MachineConnectionState.Reconnecting or MachineConnectionState.Connected)
                {
                    lock (reconnectStatesWhileOffline)
                        reconnectStatesWhileOffline.Add(machine.State);
                }
            };
            remoteMachine.StateChanged += onState;
            try
            {
                await chat.SwitchToAsync("remote-sub", parentId.Value, HostSessionKinds.Harness, ct);
                using var cachedPanel = new SubagentPanelViewModel(chat);
                using var coldPanel = new SubagentPanelViewModel(chat, openRpcTimeout: TimeSpan.FromMilliseconds(150));
                var cachedFailures = new List<string>();
                var coldFailures = new List<string>();
                cachedPanel.Failed += cachedFailures.Add;
                coldPanel.Failed += coldFailures.Add;

                cachedPanel.SetRoot(parentId);
                await cachedPanel.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
                var node = Assert.Single(cachedPanel.Nodes);

                // While connected, an unresponsive child RPC must time out cleanly rather than hanging OpenAsync forever.
                hangBackend!.HangNextSnapshotRange = true;
                await coldPanel.OpenCommand.ExecuteAsync(new SubagentNodeViewModel(child.Id, parentId, 1, "one-shot", "offline-child", false))
                    .WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.False(coldPanel.IsViewing);
                Assert.Contains(coldFailures, msg => msg.Contains("超时", StringComparison.Ordinal));
                hangBackend.HangNextSnapshotRange = false;
                coldFailures.Clear();

                // While connected, a hanging projection anchor query must also respect openRpcTimeout instead of stalling OpenAsync.
                using (var anchorPanel = new SubagentPanelViewModel(chat, openRpcTimeout: TimeSpan.FromMilliseconds(150)))
                {
                    hangBackend.HangNextAnchorSnapshot = true;
                    await anchorPanel.OpenCommand.ExecuteAsync(new SubagentNodeViewModel(child.Id, parentId, 1, "one-shot", "offline-child", false))
                        .WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Assert.True(anchorPanel.IsViewing);
                    Assert.NotNull(anchorPanel.Viewing);
                    Assert.NotEmpty(anchorPanel.Viewing.Messages);
                    hangBackend.HangNextAnchorSnapshot = false;
                }

                await remoteHost.StopHostAsync().WaitAsync(TimeSpan.FromSeconds(12), ct);
                var offDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < offDeadline && remoteMachine.State != MachineConnectionState.Offline)
                    await GuiTestEnvironment.PumpAsync(Task.Delay(20, ct));
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);
                Volatile.Write(ref observeOffline, true);

                // Uncached offline open fails immediately with an offline prompt and zero reconnect transitions.
                await coldPanel.OpenCommand.ExecuteAsync(new SubagentNodeViewModel(child.Id, parentId, 1, "one-shot", "offline-child", false))
                    .WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.False(coldPanel.IsViewing);
                Assert.Contains(coldFailures, msg => msg.Contains("离线", StringComparison.Ordinal));

                // Cached offline open displays read-only cached history without crashing FollowAsync or waking reconnect.
                await cachedPanel.OpenCommand.ExecuteAsync(node).WaitAsync(TimeSpan.FromSeconds(10), ct);
                Assert.True(cachedPanel.IsViewing);
                Assert.NotNull(cachedPanel.Viewing);
                Assert.NotEmpty(cachedPanel.Viewing.Messages);
                Assert.Contains(cachedFailures, msg => msg.Contains("缓存", StringComparison.Ordinal));

                lock (reconnectStatesWhileOffline)
                    Assert.Empty(reconnectStatesWhileOffline);
                Assert.Equal(MachineConnectionState.Offline, remoteMachine.State);
                Volatile.Write(ref observeOffline, false);

                // When the host reconnects, cached offline Viewing resumes live catch-up and subscription updates automatically.
                child.Append(new UserMessagePayload(MessageFactory.CreateUserText("child-after-reconnect")), new SurfaceOp.Append());
                await remoteStore.Flush(child);
                await remoteHost.StartHostAsync(ct);
                var subProbeDeadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < subProbeDeadline)
                {
                    try
                    {
                        await using var probeClient = await remoteHost.ConnectAsync("sub-reconnect-probe", ct);
                        break;
                    }
                    catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or InvalidOperationException)
                    {
                        await GuiTestEnvironment.PumpAsync(Task.Delay(25, ct));
                    }
                }
                _ = await GuiTestEnvironment.PumpAsync(remoteMachine.WaitConnectedAsync(ct));
                await GuiTestEnvironment.WaitForAsync(cachedPanel.Viewing!.Messages, () =>
                    cachedPanel.Viewing!.Messages.Any(m => m.Text.Contains("child-after-reconnect", StringComparison.Ordinal)));

                var reloadedChild = remoteHost.Environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Get(child.Id)!;
                reloadedChild.Append(new UserMessagePayload(MessageFactory.CreateUserText("child-live-after-reconnect")), new SurfaceOp.Append());
                await GuiTestEnvironment.WaitForAsync(cachedPanel.Viewing!.Messages, () =>
                    cachedPanel.Viewing!.Messages.Any(m => m.Text.Contains("child-live-after-reconnect", StringComparison.Ordinal)));
            }
            finally
            {
                remoteMachine.StateChanged -= onState;
                chat.Dispose();
            }
        });
    }

    [Fact]
    public async Task SubagentPanelViewModel_DisconnectBetweenDescendantsAndRefresh_DoesNotCallWaitConnectedOrHang()
    {
        var ct = TestContext.Current.CancellationToken;
        var localHost = localHostFixture.Host;
        var parentId = SessionId.Create($"dsh-mid-parent-{Guid.NewGuid():N}");
        var childId = SessionId.Create($"dsh-mid-child-{Guid.NewGuid():N}");
        var localStubHost = new DisconnectMidRefreshHost(parentId, childId, static () => { });
        var localStubMachine = new TestFleetMachine(MachineSpec.Local(), localStubHost);
        DisconnectMidRefreshMachine? machine = null;
        var host = new DisconnectMidRefreshHost(parentId, childId, () => machine!.SetOffline());
        machine = new DisconnectMidRefreshMachine(MachineSpec.Local(name: "mid-drop"), host);

        await HeadlessGui.RunAsync(async () =>
        {
            await using var fleet = new FleetWorkspace(new DisconnectMidRefreshServices(
                localHost.Environment.App.Home,
                () => new TestFleetClient(localStubMachine, machine)));
            var chat = await HostChatSession.OpenAsync(fleet, localHost.Environment.App.Home.Root, null, ct);
            try
            {
                await chat.SwitchToAsync("mid-drop", parentId.Value, HostSessionKinds.Harness, ct);
                using var panel = new SubagentPanelViewModel(chat, backgroundRefreshTimeout: TimeSpan.FromMilliseconds(250));
                panel.SetRoot(parentId);
                await panel.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5), ct);

                Assert.Equal(1, Volatile.Read(ref machine.OfflineAfterListed));
                Assert.Equal(0, Volatile.Read(ref machine.WaitConnectedWhileOfflineCalls));
            }
            finally
            {
                chat.Dispose();
            }
        });
    }

    [Fact]
    public async Task MainViewModel_Submit_WithCanonicalPluginMention_InjectsRecallMetadata()
    {
        await using var env = await GuiTestEnvironment.CreateIsolatedAsync();
        env.CancelBeforeModelRequest();
        await env.App.Ctx.Get<HarnessPluginManager>("pluginManager")!.DisableAsync(TodoPackage);
        var recallCaptured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var _ = new DelegateDisposable(env.Agent.Ctx.On<SessionEventNotification>(n =>
        {
            if (ReferenceEquals(n.Session, env.Agent.Session)
                && n.Event.Is<UserMessagePayload>(out var payload)
                && payload.Message.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall })
                recallCaptured.TrySetResult();
        }));
        await HeadlessGui.RunAsync(async () =>
        {
            await using var vm = new MainViewModel(env.App, await env.OpenChatAsync());

            vm.ConfirmSuggestionCommand.Execute(await WaitForTodoSuggestionAsync(vm, "@dsh-tool", "@dsh-tool".Length));
            vm.Composer.Input += "describe";
            await vm.SubmitCommand.ExecuteAsync(null);
            await GuiTestEnvironment.PumpAsync(recallCaptured.Task);
            await GuiTestEnvironment.PumpAsync(env.Agent.WhenIdle());

            using var json = ParseReferencedPluginsJson(Assert.Single(ReadRecallTexts(env.Agent.Session)));
            var entry = Assert.Single(json.RootElement.EnumerateArray());
            Assert.Equal((TodoPackage, false), (entry.GetProperty("package").GetString(), entry.GetProperty("enabled").GetBoolean()));
        });
    }

    private static async Task<SuggestionViewModel> WaitForTodoSuggestionAsync(MainViewModel vm, string input, int caret, string? descriptionContains = null)
    {
        vm.Composer.Input = input;
        vm.Composer.CaretIndex = caret;
        await GuiTestEnvironment.WaitForAsync(vm.Suggestions, () => vm.Suggestions.Any(item =>
            item.Label == TodoPackage && (descriptionContains is null || item.Description.Contains(descriptionContains, StringComparison.OrdinalIgnoreCase))));
        return Assert.Single(vm.Suggestions, item => item.Label == TodoPackage);
    }
}

public sealed class PluginMentionRuntimeTests
{

    [Fact]
    public void PluginMentionCodec_ParsesCanonicalAndBareReferences_RespectingCap()
    {
        string[] known =
        [
            AgentPackage, TodoPackage, "@deepseek-ai/dsh-core", "@deepseek-ai/dsh-shell", "@deepseek-ai/dsh-skills",
            "@deepseek-ai/dsh-ide", "@deepseek-ai/dsh-pty", "@deepseek-ai/dsh-toon", "@deepseek-ai/dsh-checkpoints", "@deepseek-ai/dsh-memory",
        ];
        var text = string.Join(' ',
        [
            $"@[Agent Core]({PluginMentionCodec.SchemePrefix}{AgentPackage})", "@deepseek-ai/dsh-tool-todo.",
            Mention(AgentPackage), "@DEEPSEEK-AI/DSH-TOOL-TODO", "@notes.md",
            "@deepseek-ai/dsh-core", "@deepseek-ai/dsh-shell", "@deepseek-ai/dsh-skills", "@deepseek-ai/dsh-ide",
            "@deepseek-ai/dsh-pty", "@deepseek-ai/dsh-toon", Mention("@acme/not-installed"),
            "@deepseek-ai/dsh-checkpoints", "@deepseek-ai/dsh-memory",
        ]);
        var parsed = PluginMentionCodec.ParseReferences(text, PluginMentionCodec.CreateLookup(known));
        Assert.Equal(PluginMentionCodec.MaxReferencedPlugins, parsed.Count);
        Assert.Equal(known[..8], parsed);

        var colliding = PluginMentionCodec.CreateLookup(["@acme/Foo", "@acme/foo"]);
        Assert.Equal(["@acme/foo"], PluginMentionCodec.ParseReferences("check @acme/foo", colliding));
        Assert.Equal(["@acme/Foo", "@acme/foo"], PluginMentionCodec.ParseReferences("check @acme/Foo and @acme/foo", colliding));
    }

    [Fact]
    public void MentionResolver_PluginCandidates_PlacePluginsBeforeFiles_AndMatchPackageSuffix()
    {
        var dir = TempTree.CreateDirectory("mention-candidates");
        try
        {
            File.WriteAllText(Path.Combine(dir, "alpha.txt"), "a");
            MentionPluginInfo[] plugins =
            [
                new("@acme/configured-missing", "not-installed", Enabled: true, Installed: false),
                new("@acme/disabled-plugin", "Paused helper", Enabled: false),
                new("@acme/weather", "Forecast lookup", Enabled: true),
                new(TodoPackage, "active [compiled-in]", Enabled: true),
            ];
            var candidates = MentionResolver.ResolveCandidateItems("", dir, [], plugins);
            Assert.Equal(
                ["@acme/weather", TodoPackage, "@acme/disabled-plugin", "@acme/configured-missing", "@alpha.txt"],
                [.. candidates.Select(c => c.Label)]);
            Assert.Equal(("@acme/weather", "[@acme/weather](dsh-plugin:@acme/weather)"), (candidates[0].Label, candidates[0].InsertText));
            Assert.Contains("enabled", candidates[0].Description);
            Assert.Contains("disabled", candidates[2].Description);
            Assert.Equal("not-installed", candidates[3].Description);
            Assert.Equal("[@acme/weather](dsh-plugin:@acme/weather)", Assert.Single(MentionResolver.ResolveCandidateItems("@weather", dir, [], plugins)).InsertText);
        }
        finally { TempTree.Delete(dir); }
    }

    [Fact]
    public void MentionPluginCache_IsolatesScopes_Cooldowns_AndStaleFallbackAcrossEpochAndSettings()
    {
        var cache = new MentionPluginCache();
        var (itemsA, itemsB) = (
            new MentionPluginInfo[] { new("@acme/alpha", "enabled", Enabled: true) },
            new MentionPluginInfo[] { new("@acme/beta", "enabled", Enabled: true) });

        var initialEpoch = cache.Read("machine-a").Epoch;
        cache.Store(itemsA, scope: "machine-a", version: -1, epoch: initialEpoch);
        cache.Store(itemsB, scope: "machine-b", version: -1, epoch: initialEpoch);

        Assert.Null(cache.Read(scope: null, version: -1, enforceTtl: false).Items);
        var readA = cache.Read("machine-a", version: -1, enforceTtl: false);
        Assert.Equal("@acme/alpha", Assert.Single(readA.Items!).Package);
        Assert.False(readA.Stale);
        Assert.Equal("@acme/beta", Assert.Single(cache.Read("machine-b", version: -1, enforceTtl: false).Items!).Package);

        // Version mismatch marks entry stale while preserving StaleItems for fallback.
        var versionMismatch = cache.Read("machine-a", version: 42, enforceTtl: false);
        Assert.Null(versionMismatch.Items);
        Assert.True(versionMismatch.Stale);
        Assert.Equal("@acme/alpha", Assert.Single(versionMismatch.StaleItems!).Package);

        // Recording a failure starts a per-scope cooldown while keeping prior stale items intact.
        Assert.True(cache.RecordFailure("machine-a", epoch: initialEpoch));
        Assert.False(cache.RecordFailure("machine-a", epoch: initialEpoch));
        var cooling = cache.Read("machine-a", version: 42, enforceTtl: true);
        Assert.True(cooling.CoolingDown);
        Assert.Equal("@acme/alpha", Assert.Single(cooling.StaleItems!).Package);
        Assert.False(cache.Read("machine-b", version: -1, enforceTtl: false).CoolingDown);

        // Invalidation clears entries/cooldowns and bumps epoch so delayed writes cannot resurrect old state.
        cache.Invalidate();
        var afterInvalidate = cache.Read("machine-a", version: -1, enforceTtl: false);
        Assert.Null(afterInvalidate.Items);
        Assert.Null(afterInvalidate.StaleItems);
        Assert.False(afterInvalidate.CoolingDown);
        cache.Store(itemsA, scope: "machine-a", version: -1, epoch: initialEpoch);
        Assert.Null(cache.Read("machine-a", version: -1, enforceTtl: false).StaleItems);

        // Settings fallback entries must never claim Installed=true.
        var configured = MentionPluginInfo.FromSettings(new Dictionary<string, PluginSetting>
        {
            ["test/uninstalled"] = new() { Enabled = false },
        });
        var item = Assert.Single(configured);
        Assert.False(item.Installed);
        Assert.False(item.Enabled);
        Assert.Contains("configured", item.Description);
    }

    [Fact]
    public void MentionTokens_SupportDoubleAtPrefix_AndStayClosedInsideCanonicalMention()
    {
        const string doubleAt = "check @@dsh-tool";
        Assert.True(MentionResolver.TryGetActiveToken(doubleAt, doubleAt.Length, out var start, out var end));
        Assert.Equal((6, doubleAt.Length, "@dsh-tool"), (start, end, doubleAt[(start + 1)..end]));

        var (replaced, caret) = MentionResolver.ReplaceActiveToken(doubleAt, start, end, PluginMentionCodec.FormatToken(TodoPackage));
        Assert.Equal($"check @[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo) ", replaced);
        Assert.Equal(replaced.Length, caret);
        Assert.False(MentionResolver.TryGetActiveToken(replaced, caret, out _, out _));
        Assert.False(MentionResolver.TryGetActiveToken(replaced.TrimEnd(), replaced.TrimEnd().Length, out _, out _));
        Assert.False(MentionResolver.TryGetActiveToken(replaced.TrimEnd(), 12, out _, out _));
        var withPunctuation = $"{replaced.TrimEnd()}，";
        Assert.False(MentionResolver.TryGetActiveToken(withPunctuation, withPunctuation.Length, out _, out _));
        var withSuffix = $"{replaced.TrimEnd()}foo";
        Assert.False(MentionResolver.TryGetActiveToken(withSuffix, withSuffix.Length, out _, out _));

        const string unscopedDoubleAt = "@@[x](dsh-plugin:test/local)";
        Assert.False(MentionResolver.TryGetActiveToken(unscopedDoubleAt, unscopedDoubleAt.Length, out _, out _));

        var adjacentBare = $"{replaced.TrimEnd()}@";
        Assert.True(MentionResolver.TryGetActiveToken(adjacentBare, adjacentBare.Length, out var adjStart, out var adjEnd));
        Assert.Equal((replaced.TrimEnd().Length, adjacentBare.Length), (adjStart, adjEnd));
        Assert.Equal(
            "@[alpha](dsh-plugin:@acme/alpha)alpha",
            MentionResolver.ExpandMentions("@[alpha](dsh-plugin:@acme/alpha)alpha", [new("acme/alpha)alpha", "acme/alpha)alpha", null)]));

        var nextPrompt = $"{replaced}@";
        Assert.True(MentionResolver.TryGetActiveToken(nextPrompt, nextPrompt.Length, out var nextStart, out var nextEnd));
        Assert.Equal((replaced.Length, nextPrompt.Length), (nextStart, nextEnd));
        Assert.Equal(
            $"{replaced}inspect",
            MentionResolver.ExpandMentions($"{replaced}inspect", [new("deepseek-ai/dsh-tool-todo)", "deepseek-ai/dsh-tool-todo)", null)]));
        var expandedTrailing = MentionResolver.ExpandMentions(
            $"{replaced}@inspect",
            [new("deepseek-ai/dsh-tool-todo)", "deepseek-ai/dsh-tool-todo)", null), new("inspect", "inspect", null)]);
        Assert.StartsWith(replaced, expandedTrailing, StringComparison.Ordinal);
        Assert.Contains("[session inspect]", expandedTrailing, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_InjectsSafeMetadataRecallWithoutSecrets_AndEnforcesCap()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("agent-plugin-mention", ct);
        var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
        Assert.Contains("removed", await scope.Manager.RemoveAsync("test/local"));
        Assert.Contains("activated", await scope.Manager.AddAsync(pluginPath, cancellationToken: ct));
        await scope.Manager.DisableAsync(TodoPackage);
        await HarnessSettings.UpdatePluginAsync(scope.Home, "test/local", existing => (existing ?? new PluginSetting()) with
        {
            Enabled = true,
            Parameters = new Dictionary<string, object?> { ["apiKey"] = FixtureConfigValueA, ["token"] = FixtureConfigValueB },
        });
        await scope.Manager.SynchronizeWithDiskAsync(ct, discoverArtifacts: false);

        var agent = await scope.CreateAgentAsync(ct);
        using var _ = new DelegateDisposable(agent.Ctx.OnWaterfall<AgentRequestNotification>((_, next) => { agent.Cancel(new AgentCancelCause.User()); return next(); }));

        agent.Followup(MessageFactory.CreateUserText($"Inspect {Mention("test/local")} and {TodoPackage}"));
        await agent.WhenIdle();

        var recallText = Assert.Single(ReadRecallTexts(agent.Session));
        Assert.Contains("<system-reminder>", recallText);
        Assert.Contains("untrusted reference context", recallText);
        Assert.DoesNotContain(FixtureConfigValueA, recallText);
        Assert.DoesNotContain(FixtureConfigValueB, recallText);
        Assert.DoesNotContain("apiKey", recallText);

        using var firstDoc = ParseReferencedPluginsJson(recallText);
        var items = firstDoc.RootElement;
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(("test/local", true, true), (items[0].GetProperty("package").GetString(), items[0].GetProperty("installed").GetBoolean(), items[0].GetProperty("enabled").GetBoolean()));
        Assert.Contains("Dsh.ManagedPluginSample", items[0].GetProperty("installDirectory").GetString());
        Assert.Contains("Dsh.ManagedPluginSample.dll", items[0].GetProperty("artifactPath").GetString());
        Assert.EndsWith("Dsh.ManagedPluginSample.deps.json", items[0].GetProperty("manifestPath").GetString());
        Assert.Equal((TodoPackage, true, false), (items[1].GetProperty("package").GetString(), items[1].GetProperty("installed").GetBoolean(), items[1].GetProperty("enabled").GetBoolean()));

        agent.Followup(MessageFactory.CreateUserText("Summarize current repository layout without mentioning plugins"));
        await agent.WhenIdle();
        Assert.Single(ReadRecallTexts(agent.Session));

        agent.Followup(MessageFactory.CreateUserText(string.Join(' ', scope.Manager.PackageNames.Take(10).Select(Mention))));
        await agent.WhenIdle();
        using var cappedDoc = ParseReferencedPluginsJson(ReadRecallTexts(agent.Session).Last());
        Assert.Equal(PluginMentionCodec.MaxReferencedPlugins, cappedDoc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_HandlesCaseCollidingPackages_AndInvalidatesOnStateChange()
    {
        var ct = TestContext.Current.CancellationToken;
        const string yaml = "logging:\n  file: false\nplugins:\n  \"@acme/Foo\": true\n  \"@acme/foo\": false\n";
        await using var scope = await MentionTestScope.CreateAsync("agent-mention-collision", ct, yaml);
        var agent = await scope.CreateAgentAsync(ct);

        var emailMessage = MessageFactory.CreateUserText("contact admin@example.com for details");
        Assert.DoesNotContain((await RunPreStepAsync(agent, [emailMessage], ct)).Messages, m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall });

        var collidingPrompt = MessageFactory.CreateUserText("check @acme/foo");
        AssertSingleRecall(await RunPreStepAsync(agent, [emailMessage, collidingPrompt], ct), "@acme/foo", expectedInstalled: false, expectedEnabled: false);

        var updatedPrompt = collidingPrompt with { Content = [new TextBlock("check @acme/Foo")] };
        AssertSingleRecall(await RunPreStepAsync(agent, [updatedPrompt], ct), "@acme/Foo", expectedInstalled: false, expectedEnabled: true);

        var versionBefore = scope.Manager.StateVersion;
        await scope.Manager.EnableAsync("@acme/foo");
        Assert.NotEqual(versionBefore, scope.Manager.StateVersion);
        AssertSingleRecall(await RunPreStepAsync(agent, [collidingPrompt], ct), "@acme/foo", expectedInstalled: false, expectedEnabled: true);
    }

    [Fact]
    public async Task AgentPreStep_ReferencedPlugins_MarksUninstalledNotInstalled_AndRedactsActivationFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("agent-mention-safety", ct);
        var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
        Assert.Contains("removed", await scope.Manager.RemoveAsync("test/local"));
        Assert.Contains("activated", await scope.Manager.AddAsync(pluginPath, cancellationToken: ct));
        Assert.Contains("removed", await scope.Manager.RemoveAsync("test/local"));
        await scope.Manager.SynchronizeWithDiskAsync(ct, discoverArtifacts: false);

        var uninstalledMeta = scope.Manager.TryGetPluginMetadata("test/local");
        Assert.NotNull(uninstalledMeta);
        Assert.False(uninstalledMeta.Installed);
        Assert.Equal("not-installed", uninstalledMeta.Status);
        Assert.Null(uninstalledMeta.ArtifactPath);
        Assert.Equal("not-installed", scope.Manager.Describe("test/local"));
        var uninstalledSummary = Assert.Single(scope.Manager.GetPluginSummaries(), s => s.Package == "test/local");
        Assert.False(uninstalledSummary.Installed);
        Assert.Equal("not-installed", uninstalledSummary.Description);
        Assert.Equal("not-installed", Assert.Single(MentionResolver.ResolvePluginCandidates("test/local", MentionPluginInfo.FromManager(scope.Manager))).Description);

        var agent = await scope.CreateAgentAsync(ct);
        var enter = await RunPreStepAsync(agent, [MessageFactory.CreateUserText("inspect @test/local")], ct);
        var entry = AssertSingleRecall(enter, "test/local", expectedInstalled: false, expectedEnabled: false);
        Assert.Equal("not-installed", entry.GetProperty("status").GetString());

        const string secretError = "FixtureActivationSecret=sk-secret-activation-999";
        const string failingPkg = "@acme/failing-plugin";
        await using var failScope = await MentionTestScope.CreateLightweightAsync(
            "plugin-fail-recall",
            ct,
            (host, _) => host.Catalog.Register(PluginDescriptor.For(failingPkg, PluginForm.CompiledIn), () => new ThrowingActivationPlugin(secretError)),
            withAgentLoop: true);
        var failManager = failScope.Manager;
        Assert.Contains("failed to activate", await failManager.EnableAsync(failingPkg));
        Assert.Contains(secretError, failManager.Describe(failingPkg), StringComparison.Ordinal);

        var redactedMeta = failManager.TryGetPluginMetadata(failingPkg);
        Assert.NotNull(redactedMeta);
        Assert.True(redactedMeta.Installed);
        Assert.Equal("failed [compiled-in]", redactedMeta.Status);

        var failAgent = await failScope.CreateAgentAsync(ct);
        var failEnter = await RunPreStepAsync(failAgent, [MessageFactory.CreateUserText($"inspect {failingPkg}")], ct);
        var failEntry = AssertSingleRecall(failEnter, failingPkg, expectedInstalled: true, expectedEnabled: true);
        Assert.Equal("failed [compiled-in]", failEntry.GetProperty("status").GetString());
        var failRecall = Assert.Single(failEnter.Messages, m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall });
        Assert.DoesNotContain(secretError, string.Concat(failRecall.Content.OfType<TextBlock>().Select(b => b.Text)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task HarnessPluginManager_CachesSummariesByVersion_AndSupportsConcurrentReads()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("plugin-summary-cache", ct);
        var manager = scope.Manager;
        var backend = new HarnessRemotePluginsBackend(manager);

        var v0 = manager.StateVersion;
        var first = manager.GetPluginSummaries();
        Assert.Same(first, manager.GetPluginSummaries());
        Assert.Contains(first, item => item.Package == TodoPackage && item.Enabled);

        await manager.DisableAsync(TodoPackage);
        Assert.NotEqual(v0, manager.StateVersion);
        var afterDisable = manager.GetPluginSummaries();
        Assert.NotSame(first, afterDisable);
        Assert.Contains(afterDisable, item => item.Package == TodoPackage && !item.Enabled);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var readerTask = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                _ = manager.PackageNames;
                _ = manager.GetPluginSummaries();
                _ = manager.TryGetPluginMetadata(TodoPackage);
            }
        }, ct);
        await manager.EnableAsync(TodoPackage);
        await manager.DisableAsync(TodoPackage);
        await manager.EnableAsync(TodoPackage);
        await cts.CancelAsync();
        await readerTask;

        // External edits on disk must not tear backend/summary state until SynchronizeWithDiskAsync reconciles them.
        var beforeExternal = manager.GetPluginSummaries();
        await HarnessSettings.UpdatePluginAsync(scope.Home, TodoPackage, existing => (existing ?? new PluginSetting()) with { Enabled = false });
        Assert.Same(beforeExternal, manager.GetPluginSummaries());
        var remoteBefore = Assert.Single(await backend.ListPluginsAsync(ct), item => item.Package == TodoPackage);
        Assert.True(remoteBefore.Enabled);
        Assert.Contains("active", remoteBefore.Description);

        await manager.SynchronizeWithDiskAsync(ct, discoverArtifacts: false);
        Assert.NotSame(beforeExternal, manager.GetPluginSummaries());
        var remoteAfter = Assert.Single(await backend.ListPluginsAsync(ct), item => item.Package == TodoPackage);
        Assert.False(remoteAfter.Enabled);
        Assert.Contains("disabled", remoteAfter.Description);
    }

    [Fact]
    public async Task HarnessPluginManager_GetPluginSummaries_InvalidatesOnSandboxAndNativeFaults()
    {
        var ct = TestContext.Current.CancellationToken;
        const string sandboxPkg = "@acme/sandbox-fault";
        await using var sandboxScope = await MentionTestScope.CreateLightweightAsync(
            "plugin-fault-sandbox",
            ct,
            (host, sandbox) =>
            {
                sandbox!.RecordEntry(new(null, PluginDescriptor.For(sandboxPkg, PluginForm.CompiledIn), PluginExecution.Sandbox, null));
                host.Catalog.Register(PluginDescriptor.For(sandboxPkg, PluginForm.CompiledIn), () => new NoopPlugin());
            },
            withSandbox: true);

        var initial = sandboxScope.Manager.GetPluginSummaries();
        var v0 = sandboxScope.Manager.StateVersion;
        sandboxScope.Sandbox!.SetFailure(sandboxPkg, "worker crashed");
        Assert.NotEqual(v0, sandboxScope.Manager.StateVersion);
        var faulted = sandboxScope.Manager.GetPluginSummaries();
        Assert.NotSame(initial, faulted);
        Assert.Contains(faulted, item => item.Package == sandboxPkg && item.Description!.Contains("faulted [sandbox]", StringComparison.Ordinal));

        sandboxScope.Sandbox.ClearFailures();
        Assert.DoesNotContain(sandboxScope.Manager.GetPluginSummaries(), item => item.Package == sandboxPkg && item.Description!.Contains("faulted [sandbox]", StringComparison.Ordinal));

        var native = new FaultingNativePlugin();
        await using var nativeScope = await MentionTestScope.CreateLightweightAsync(
            "plugin-fault-native",
            ct,
            (host, _) => host.Catalog.Register(PluginDescriptor.For(native.Package, PluginForm.NativeLibrary), () => new NoopPlugin()),
            nativePlugins: [native]);
        var beforeNative = nativeScope.Manager.GetPluginSummaries();
        var vn0 = nativeScope.Manager.StateVersion;
        native.RecordFault("boom");
        Assert.NotEqual(vn0, nativeScope.Manager.StateVersion);
        var afterNative = nativeScope.Manager.GetPluginSummaries();
        Assert.NotSame(beforeNative, afterNative);
        Assert.Contains(afterNative, item => item.Package == native.Package && item.Description!.Contains("faulted [native-library]", StringComparison.Ordinal));
    }

    private static Type? s_leakedPluginType;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(long VersionWithLeak, IReadOnlyList<InstalledPluginSummary> LeakedSummaries)> AddAndLeakSampleAsync(
        HarnessPluginManager manager,
        string pluginPath,
        CancellationToken ct)
    {
        _ = await manager.RemoveAsync("test/local");
        Assert.Contains("activated", await manager.AddAsync(pluginPath, cancellationToken: ct));
        s_leakedPluginType = AppDomain.CurrentDomain.GetAssemblies().Last(assembly => assembly.GetName().Name == "Dsh.ManagedPluginSample").GetTypes()[0];
        _ = await manager.RemoveAsync("test/local");
        return (manager.StateVersion, manager.GetPluginSummaries());
    }

    [Fact]
    public async Task HarnessPluginManager_GetPluginSummaries_InvalidatesOnLeakedContextLifecycle()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("plugin-leak-cache", ct);
        var pluginPath = Path.Combine(AppContext.BaseDirectory, "Dsh.ManagedPluginSample.dll");
        try
        {
            var (leakedVersion, leakedSummaries) = await AddAndLeakSampleAsync(scope.Manager, pluginPath, ct);
            var leaked = Assert.Single(leakedSummaries, item => item.Package == "test/local");
            Assert.Contains("leaked", leaked.Description, StringComparison.Ordinal);

            s_leakedPluginType = null;
            var settled = false;
            for (var attempt = 0; attempt < 20 && !settled; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                settled = scope.Manager.StateVersion != leakedVersion;
                if (!settled)
                    await Task.Delay(25, ct);
            }
            Assert.True(settled, "Expected clearing the external reference to drop leak count and bump StateVersion.");
            var afterGc = Assert.Single(scope.Manager.GetPluginSummaries(), item => item.Package == "test/local");
            Assert.DoesNotContain("leaked", afterGc.Description ?? "", StringComparison.Ordinal);
        }
        finally { s_leakedPluginType = null; }
    }

    [Fact]
    public async Task HarnessPluginManager_SnapshotBuilders_RetryPastConcurrentVersionChangesUntilCoherent()
    {
        var ct = TestContext.Current.CancellationToken;
        var natives = Enumerable.Range(1, 4).Select(i => new FaultingNativePlugin($"@acme/native-fault-{i}")).ToArray();
        var flips = 0;
        var armFaultFlips = false;
        await using var scope = await MentionTestScope.CreateLightweightAsync(
            "plugin-concurrent-coherent",
            ct,
            (host, _) =>
            {
                foreach (var item in natives)
                    host.Catalog.Register(PluginDescriptor.For(item.Package, PluginForm.NativeLibrary), () => new NoopPlugin());
            },
            nativePlugins: natives,
            beforeSnapshotCacheCommit: () =>
            {
                if (!Volatile.Read(ref armFaultFlips))
                    return;
                var step = Interlocked.Increment(ref flips);
                if (step <= natives.Length)
                    natives[step - 1].RecordFault($"flip-{step}");
            });
        var manager = scope.Manager;

        // Lightweight PackageNames resolves coherently on its own snapshot path without building full summaries.
        var packageNames = manager.GetPackageNames(ct);
        Assert.Equal([.. natives.Select(item => item.Package).OrderBy(name => name, StringComparer.Ordinal)], packageNames);
        Assert.Same(packageNames, manager.PackageNames);

        // Inject 4 consecutive native fault transitions at commit time (more than any fixed 3-retry cap).
        Volatile.Write(ref armFaultFlips, true);
        var summaries = manager.GetPluginSummaries(ct);
        Assert.Contains(summaries, item => item.Package == natives[^1].Package && item.Description!.Contains("faulted", StringComparison.Ordinal));
        Assert.Equal(5, flips);
        Assert.Same(summaries, manager.GetPluginSummaries(ct));

        // Same coherent retry guarantee on ActivePackageIdentities() across >3 catalog version bumps, plus CancellationToken exit under sustained writes.
        var toggleFlips = 0;
        PluginHost? identHost = null;
        await using var identScope = await MentionTestScope.CreateLightweightAsync(
            "plugin-ident-coherent",
            ct,
            (host, _) =>
            {
                identHost = host;
                host.Catalog.Register(PluginDescriptor.For("@acme/base", PluginForm.CompiledIn), () => new NoopPlugin());
            },
            beforeSnapshotCacheCommit: () =>
            {
                var step = Interlocked.Increment(ref toggleFlips);
                if (step <= 4)
                    identHost!.Catalog.Register(PluginDescriptor.For($"@acme/flip-{step}", PluginForm.CompiledIn), () => new NoopPlugin());
            });
        var identities = identScope.Manager.ActivePackageIdentities(ct);
        Assert.Equal(5, toggleFlips);
        Assert.Same(identities, identScope.Manager.ActivePackageIdentities(ct));

        using var spinCts = new CancellationTokenSource();
        var spinStep = 0;
        PluginHost? spinHost = null;
        await using var spinScope = await MentionTestScope.CreateLightweightAsync(
            "plugin-ident-cancel",
            ct,
            (host, _) =>
            {
                spinHost = host;
                host.Catalog.Register(PluginDescriptor.For("@acme/spin-base", PluginForm.CompiledIn), () => new NoopPlugin());
            },
            beforeSnapshotCacheCommit: () =>
            {
                var step = Interlocked.Increment(ref spinStep);
                spinHost!.Catalog.Register(PluginDescriptor.For($"@acme/spin-{step}", PluginForm.CompiledIn), () => new NoopPlugin());
                if (step >= 2)
                    spinCts.Cancel();
            });
        Assert.Throws<OperationCanceledException>(() => spinScope.Manager.ActivePackageIdentities(spinCts.Token));
        Assert.Throws<OperationCanceledException>(() => spinScope.Manager.GetPluginSummaries(spinCts.Token));
        Assert.Throws<OperationCanceledException>(() => spinScope.Manager.GetPackageNames(spinCts.Token));
    }

    [Fact]
    public async Task ProductionPluginSnapshotCallers_PropagateCancellationToken_UnderSustainedCatalogChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        CancellationTokenSource? activeCts = null;
        var step = 0;
        PluginHost? spinHost = null;
        await using var scope = await MentionTestScope.CreateLightweightAsync(
            "plugin-prod-cancel",
            ct,
            (host, _) =>
            {
                spinHost = host;
                host.Catalog.Register(PluginDescriptor.For("@acme/prod-base", PluginForm.CompiledIn), () => new NoopPlugin());
            },
            withAgentLoop: true,
            beforeSnapshotCacheCommit: () =>
            {
                var next = Interlocked.Increment(ref step);
                spinHost!.Catalog.Register(PluginDescriptor.For($"@acme/prod-{next}", PluginForm.CompiledIn), () => new NoopPlugin());
                if (activeCts is not null)
                    activeCts.Cancel();
            });
        var manager = scope.Manager;
        await manager.EnableAsync("@acme/prod-base");

        using (var rpcCts = new CancellationTokenSource())
        {
            activeCts = rpcCts;
            var rpcBackend = new HarnessRemotePluginsBackend(manager);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rpcBackend.ListPluginsAsync(rpcCts.Token));
        }
        using (var mentionCts = new CancellationTokenSource())
        {
            activeCts = mentionCts;
            Assert.Throws<OperationCanceledException>(() => MentionPluginInfo.FromManager(manager, mentionCts.Token));
        }
        using (var cmdCts = new CancellationTokenSource())
        {
            activeCts = cmdCts;
            var ctx = new Context();
            ctx.Provide("pluginManager", manager);
            var commands = new CommandsService(ctx);
            using var _ = PluginCommand.Register(ctx, spinHost!.Catalog);
            var cmdAgent = await scope.CreateAgentAsync(ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => commands.Execute(cmdAgent, "/plugins list", cmdCts.Token));
        }
        using (var extCts = new CancellationTokenSource())
        {
            activeCts = extCts;
            var extCtx = new Context();
            extCtx.Provide("pluginManager", manager);
            using var _ = DeepSeekBuiltInExtensions.Register(extCtx);
            var registry = extCtx.Get<DeepSeekRequestExtensionRegistry>(DeepSeekRequestExtensionRegistry.ServiceName)!;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.PrepareAsync(
                new DeepSeekExtensionFieldRequest("api.deepseek.com", null, GeneratePurpose.SessionTitle, new System.Text.Json.Nodes.JsonObject(), extCts.Token)));
        }

        // Uncancelled callers under sustained concurrent writes must still complete boundedly instead of livelocking forever.
        activeCts = null;
        var boundedSummaries = manager.GetPluginSummaries();
        var boundedIdentities = manager.ActivePackageIdentities();
        Assert.NotEmpty(boundedSummaries);
        Assert.NotEmpty(boundedIdentities);
    }
}

[Collection("TuiTheme")]
public sealed class PluginMentionTuiTests
{
    [Fact]
    public async Task TuiChatPane_AtMention_RendersEnabledState_AndInsertsCanonicalToken()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var scope = await MentionTestScope.CreateAsync("tui-plugin-mention", ct);
        await scope.Manager.DisableAsync(TodoPackage);
        using var chat = new ChatWindow(scope.App.Ctx, await scope.CreateAgentAsync(ct), scope.Home);

        Type(chat, "@dsh-tool-todo");
        var disabledFrame = DrawFrame(chat);
        Assert.Contains(TodoPackage, disabledFrame);
        Assert.Contains("disabled", disabledFrame);

        chat.HandleKey(new ConsoleKeyInfo('\0', ConsoleKey.Enter, false, false, false));
        Assert.Equal("@[@deepseek-ai/dsh-tool-todo](dsh-plugin:@deepseek-ai/dsh-tool-todo) ", chat.InputPane.Input);
        Assert.False(chat.InputPane.HasOverlay);

        await scope.Manager.EnableAsync(TodoPackage);
        chat.InputPane.Input = "";
        chat.InputPane.Cursor = 0;
        Type(chat, "@dsh-tool-todo");
        var enabledFrame = DrawFrame(chat);
        Assert.Contains(TodoPackage, enabledFrame);
        Assert.Contains("enabled", enabledFrame);
    }

    [Fact]
    public async Task TuiChatWindow_UsesHostPluginState_InvalidatesPrefetchCleanly_AndHandlesFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        // 1. Composed TUI app with its own local pluginManager must prefer the connected WorkspaceHost and sync /plugins enable, disable, and permission mutations.
        await using var hostFixture = await HarnessHostFixture.CreateAsync("tui-host-plugins", ct);
        var hostManager = hostFixture.Environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        await hostManager.DisableAsync(TodoPackage);

        await using var tuiScope = await MentionTestScope.CreateAsync("tui-composed-plugins", ct, isTui: true);
        var hostClient = await hostFixture.ConnectAsync("tui-client", ct);
        tuiScope.App.Ctx.SetOwn(WorkspaceHostProp.Name, hostClient);

        var tuiAgents = new RemoteTuiAgents(hostClient, tuiScope.App.Ctx);
        var remoteAgent = await tuiAgents.CreateAsync(tuiScope.Home.Root, new AgentOptions("test", "test-model"), ct);
        await remoteAgent.WhenIdle();
        var realTuiSessions = new RemoteTuiSessions(hostClient, tuiScope.App.Ctx);

        async Task RunTuiCommandAndWaitAsync(ChatWindow targetChat, string cmd, Func<Task<bool>> predicate)
        {
            targetChat.InputPane.Input = "";
            targetChat.InputPane.Cursor = 0;
            Type(targetChat, cmd);
            targetChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            var cmdDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < cmdDeadline)
            {
                targetChat.DrainUi();
                if (await predicate())
                    break;
                await Task.Delay(20, ct);
            }
        }

        using (var hostBackedChat = new ChatWindow(tuiScope.App.Ctx, remoteAgent, tuiScope.Home, sessions: realTuiSessions))
        {
            Type(hostBackedChat, "@dsh-tool-todo");
            var hostDisabledFrame = await WaitForFrameAsync(
                hostBackedChat,
                frame => frame.Contains(TodoPackage, StringComparison.Ordinal) && frame.Contains("disabled", StringComparison.Ordinal),
                ct);
            Assert.Contains("disabled", hostDisabledFrame);

            // /plugins enable through TUI must mutate the Host manager and invalidate TUI mention cache.
            await RunTuiCommandAndWaitAsync(hostBackedChat, $"/plugins enable {TodoPackage}",
                async () => (await hostClient.Plugins.ListPluginsAsync(ct)).Any(p => p.Package == TodoPackage && p.Enabled));
            Assert.True(Assert.Single(await hostClient.Plugins.ListPluginsAsync(ct), p => p.Package == TodoPackage).Enabled);
            hostBackedChat.InputPane.Input = "";
            hostBackedChat.InputPane.Cursor = 0;
            Type(hostBackedChat, "@dsh-tool-todo");
            var hostEnabledFrame = await WaitForFrameAsync(
                hostBackedChat,
                frame => frame.Contains(TodoPackage, StringComparison.Ordinal) && frame.Contains("enabled", StringComparison.Ordinal),
                ct);
            Assert.Contains("enabled", hostEnabledFrame);
        }

        // /plugins ban_read, enable_read, and disable on a TUI sharing Home with Host must detach and synchronize local manager state via SynchronizeWithDiskAsync.
        await using var sharedTuiScope = await MentionTestScope.CreateAsync("tui-shared-plugins", ct, isTui: true, sharedHome: hostFixture.Environment.App.Home);
        sharedTuiScope.App.Ctx.SetOwn(WorkspaceHostProp.Name, hostClient);
        using (var sharedHostChat = new ChatWindow(sharedTuiScope.App.Ctx, remoteAgent, sharedTuiScope.Home, sessions: new RemoteTuiSessions(hostClient, sharedTuiScope.App.Ctx)))
        {
            await RunTuiCommandAndWaitAsync(sharedHostChat, $"/plugins ban_read {TodoPackage}",
                async () => (await hostClient.Plugins.ListPluginsAsync(ct)).Any(p => p.Package == TodoPackage && !p.ReadAllowed)
                    && sharedTuiScope.Manager.GetPluginSummaries().Any(p => p.Package == TodoPackage && p.Permissions?.Read == false));
            Assert.False(HarnessSettings.Load(hostFixture.Environment.App.Home).Plugins.GetValueOrDefault(TodoPackage)?.Permissions?.Read ?? true);
            Assert.False(Assert.Single(sharedTuiScope.Manager.GetPluginSummaries(), p => p.Package == TodoPackage).Permissions?.Read ?? true);

            await RunTuiCommandAndWaitAsync(sharedHostChat, $"/plugins enable_read {TodoPackage}",
                async () => (await hostClient.Plugins.ListPluginsAsync(ct)).Any(p => p.Package == TodoPackage && p.ReadAllowed)
                    && sharedTuiScope.Manager.GetPluginSummaries().Any(p => p.Package == TodoPackage && (p.Permissions?.Read ?? true)));
            Assert.True(HarnessSettings.Load(hostFixture.Environment.App.Home).Plugins.GetValueOrDefault(TodoPackage)?.Permissions?.Read ?? true);
            Assert.True(Assert.Single(sharedTuiScope.Manager.GetPluginSummaries(), p => p.Package == TodoPackage).Permissions?.Read ?? true);

            await RunTuiCommandAndWaitAsync(sharedHostChat, $"/plugins disable {TodoPackage}",
                async () => (await hostClient.Plugins.ListPluginsAsync(ct)).Any(p => p.Package == TodoPackage && !p.Enabled)
                    && sharedTuiScope.Manager.GetPluginSummaries().Any(p => p.Package == TodoPackage && !p.Enabled));
            Assert.False(Assert.Single(sharedTuiScope.Manager.GetPluginSummaries(), p => p.Package == TodoPackage).Enabled);
        }

        // Missing SessionEditing capability must still present Host plugin state read-only in @ and /plugins list (aligned with Host recall) and refuse mutations instead of touching local plugins.
        await using var limitedHost = await HarnessHostFixture.CreateAsync("tui-no-editing", ct, hiddenCapabilities: [SessionEditingProtocol.Capability]);
        var limitedHostMgr = limitedHost.Environment.App.Ctx.Get<HarnessPluginManager>("pluginManager")!;
        await limitedHostMgr.DisableAsync(TodoPackage);
        var limitedClient = await limitedHost.ConnectAsync("tui-limited-client", ct);
        tuiScope.App.Ctx.SetOwn(WorkspaceHostProp.Name, limitedClient);
        var limitedAgents = new RemoteTuiAgents(limitedClient, tuiScope.App.Ctx);
        var limitedRemoteAgent = await limitedAgents.CreateAsync(tuiScope.Home.Root, new AgentOptions("test", "test-model"), ct);
        await limitedRemoteAgent.WhenIdle();
        using (var limitedChat = new ChatWindow(tuiScope.App.Ctx, limitedRemoteAgent, tuiScope.Home, sessions: new RemoteTuiSessions(limitedClient, tuiScope.App.Ctx)))
        {
            Assert.True(Assert.Single(tuiScope.Manager.GetPluginSummaries(), p => p.Package == TodoPackage).Enabled);
            Type(limitedChat, "@dsh-tool-todo");
            var limitedMentionFrame = await WaitForFrameAsync(
                limitedChat,
                frame => frame.Contains(TodoPackage, StringComparison.Ordinal) && frame.Contains("disabled", StringComparison.Ordinal),
                ct);
            Assert.Contains("disabled", limitedMentionFrame);
            limitedChat.HandleKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
            limitedChat.InputPane.Input = "";
            limitedChat.InputPane.Cursor = 0;

            Type(limitedChat, "/plugins list");
            limitedChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            if (limitedChat.InputPane.CommandMenu?.IsActive == true)
                limitedChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            var limitedListFrame = await WaitForFrameAsync(
                limitedChat,
                frame => frame.Contains(TodoPackage, StringComparison.Ordinal)
                    && frame.Contains("disabled", StringComparison.Ordinal)
                    && frame.Contains("session.editing", StringComparison.Ordinal),
                ct);
            Assert.Contains("session.editing", limitedListFrame);
            Assert.Contains("disabled", limitedListFrame);
            limitedChat.HandleKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
            limitedChat.DrainUi();

            Type(limitedChat, $"/plugins enable {TodoPackage}");
            limitedChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            if (limitedChat.InputPane.CommandMenu?.IsActive == true)
                limitedChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            var limitedMutateFrame = await WaitForFrameAsync(
                limitedChat,
                frame => frame.Contains("不支持", StringComparison.Ordinal) && frame.Contains("session.editing", StringComparison.Ordinal),
                ct);
            Assert.Contains("session.editing", limitedMutateFrame);
            Assert.True(Assert.Single(tuiScope.Manager.GetPluginSummaries(), p => p.Package == TodoPackage).Enabled);
            Assert.False((await limitedClient.Plugins.ListPluginsAsync(ct)).Single(p => p.Package == TodoPackage).Enabled);
        }

        // 2. Async prefetch non-blocking UI, mid-flight InvalidatePluginInfos re-run, finally concurrency guard, non-mutating command skip, bounded Dispose, and cooldown settlement.
        var gate = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var chat = CreatePrefetchWindowWithCtx(tuiScope, await tuiScope.CreateAgentAsync(ct), new DelayedPluginsWorkspaceHost(gate.Task)).Chat)
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            Type(chat, "@dsh-tool-todo");
            elapsed.Stop();
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(1), $"Type blocked UI thread for {elapsed.Elapsed}");

            gate.TrySetResult([new RemotePluginInfo(TodoPackage, "disabled", Enabled: false, true, true, true, null)]);
            var frame = await WaitForFrameAsync(chat, f => f.Contains(TodoPackage, StringComparison.Ordinal) && f.Contains("disabled", StringComparison.Ordinal), ct);
            Assert.Contains("disabled", frame);
        }

        // Mid-flight invalidation during a failing fetch must re-fetch rather than storing stale/empty cache into the new epoch.
        var firstFetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailingFetch = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondFetchGate = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sequencingHost = new SequencePluginsWorkspaceHost([
            _ =>
            {
                firstFetchStarted.TrySetResult();
                return releaseFailingFetch.Task;
            },
            _ => secondFetchGate.Task,
            _ => Task.FromResult<IReadOnlyList<RemotePluginInfo>>([new RemotePluginInfo(TodoPackage, "active", Enabled: true, true, true, true, null)]),
        ]);
        using (var seqChat = CreatePrefetchWindowWithCtx(tuiScope, await tuiScope.CreateAgentAsync(ct), sequencingHost).Chat)
        {
            await firstFetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            seqChat.InvalidatePluginInfos();
            releaseFailingFetch.TrySetException(new InvalidOperationException("transient error"));
            // Wait briefly for step 2 to start, then call InvalidatePluginInfos + CurrentPlugins concurrently: must NOT launch a 3rd overlapping RPC while step 2 is active, and runs step 3 sequentially once step 2 settles.
            var start2Deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < start2Deadline && sequencingHost.Calls < 2)
                await Task.Delay(10, ct);
            seqChat.InvalidatePluginInfos();
            _ = seqChat.CurrentPlugins();
            await Task.Delay(30, ct);
            Assert.Equal(2, sequencingHost.Calls);
            secondFetchGate.TrySetResult([new RemotePluginInfo(TodoPackage, "disabled", Enabled: false, true, true, true, null)]);
            Type(seqChat, "@dsh-tool-todo");
            var recovered = await WaitForFrameAsync(seqChat, f => f.Contains(TodoPackage, StringComparison.Ordinal) && f.Contains("enabled", StringComparison.Ordinal), ct);
            Assert.Contains("enabled", recovered);
            Assert.Equal(3, sequencingHost.Calls);

            // Non-plugin commands must not invalidate cached Host plugin list or emit extra ListPluginsAsync RPCs.
            seqChat.InputPane.Input = "";
            seqChat.InputPane.Cursor = 0;
            Type(seqChat, "/help");
            seqChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
            await Task.Delay(50, ct);
            seqChat.DrainUi();
            Assert.Equal(3, sequencingHost.Calls);
        }

        // Bounded Dispose when host RPC ignores cancellation; the detached RPC task itself stays uncancelled externally.
        var stalled = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledAgent = await tuiScope.CreateAgentAsync(ct);
        var (stalledChat, stalledCtx) = CreatePrefetchWindowWithCtx(tuiScope, stalledAgent, new DelayedPluginsWorkspaceHost(stalled.Task, honorCancellation: false));
        var askTask = stalledCtx.Waterfall(
            new UserQuestionsRequestNotification(new AskUserQuestionRequest([new("confirm", "Proceed")], stalledAgent), ct),
            () => ValueTask.FromResult<object?>(null)).AsTask();
        stalledChat.DrainUi();
        Type(stalledChat, "@dsh");
        var disposeWatch = System.Diagnostics.Stopwatch.StartNew();
        stalledChat.Dispose();
        disposeWatch.Stop();
        Assert.True(disposeWatch.Elapsed < TimeSpan.FromSeconds(6), $"Dispose blocked too long: {disposeWatch.Elapsed}");
        Assert.True(Assert.IsType<AskUserQuestionAnswer>(await askTask.WaitAsync(TimeSpan.FromSeconds(2), ct)).IsDismissed);

        // Failure branch must settle cooldown before returning empty list so repeated lookups stay at Calls == 1.
        var failingHost = new SequencePluginsWorkspaceHost([_ => Task.FromException<IReadOnlyList<RemotePluginInfo>>(new InvalidOperationException("remote down"))]);
        using var failingChat = CreatePrefetchWindowWithCtx(tuiScope, await tuiScope.CreateAgentAsync(ct), failingHost).Chat;
        var failDeadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < failDeadline && failingHost.Calls == 0)
            await Task.Delay(10, ct);
        Type(failingChat, "@dsh");
        for (var i = 0; i < 10; i++)
        {
            failingChat.DrainUi();
            _ = failingChat.CurrentPlugins();
            await Task.Delay(15, ct);
        }
        Assert.Empty(failingChat.CurrentPlugins());
        Assert.Equal(1, failingHost.Calls);

        // Read-only /plugins list against an unresponsive legacy host (missing SessionEditing) must time out cleanly instead of hanging.
        var stalledReadOnlyGate = new TaskCompletionSource<IReadOnlyList<RemotePluginInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledReadOnlyHost = new DelayedPluginsWorkspaceHost(stalledReadOnlyGate.Task, honorCancellation: true, supportsEditing: false);
        tuiScope.App.Ctx.SetOwn(WorkspaceHostProp.Name, stalledReadOnlyHost);
        using var stalledListChat = new ChatWindow(
            tuiScope.App.Ctx,
            await tuiScope.CreateAgentAsync(ct),
            tuiScope.Home,
            sessions: new RemoteTuiSessions(stalledReadOnlyHost, tuiScope.App.Ctx),
            pluginRpcTimeout: TimeSpan.FromMilliseconds(150));
        Type(stalledListChat, "/plugins list");
        stalledListChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        if (stalledListChat.InputPane.CommandMenu?.IsActive == true)
            stalledListChat.HandleKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
        var timedOutFrame = await WaitForFrameAsync(
            stalledListChat,
            frame => frame.Contains("超时", StringComparison.Ordinal),
            ct);
        Assert.Contains("超时", timedOutFrame);
    }
}

public sealed class PluginMentionLocalHostFixture : IAsyncLifetime
{
    internal HarnessHostFixture Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
        => Host = await HarnessHostFixture.CreateAsync("rpm-local-shared", CancellationToken.None, homeSettings: ReplayModelSettings);

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
            await Host.DisposeAsync();
    }
}

internal static class PluginMentionTestSupport
{
    public const string TodoPackage = "@deepseek-ai/dsh-tool-todo";
    public const string AgentPackage = "@deepseek-ai/dsh-agent";
    public const string FixtureConfigValueA = "fixture-setting-alpha";
    public const string FixtureConfigValueB = "fixture-setting-beta";
    public const string ReplayModelSettings = """
        logging:
          file: false
        global_default_model: test-provider/test-model
        """;

    public static async Task<PreStepDecision.Enter> RunPreStepAsync(AgentLoopAgent agent, List<UserMessage> messages, CancellationToken ct)
        => Assert.IsType<PreStepDecision.Enter>(await agent.Ctx.Waterfall(new AgentPreStepNotification(new PreStepPayload(agent, messages, 1, 1, ct)), () => ValueTask.FromResult<object?>(new PreStepDecision.Enter(messages))));

    public static string Mention(string package) => $"@{PluginMentionCodec.FormatToken(package)}";

    public static JsonElement AssertSingleRecall(PreStepDecision.Enter enter, string expectedPackage, bool expectedInstalled, bool expectedEnabled)
    {
        var recall = Assert.Single(enter.Messages, m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall });
        using var doc = ParseReferencedPluginsJson(string.Concat(recall.Content.OfType<TextBlock>().Select(b => b.Text)));
        var entry = Assert.Single(doc.RootElement.EnumerateArray()).Clone();
        Assert.Equal((expectedPackage, expectedInstalled, expectedEnabled),
            (entry.GetProperty("package").GetString(), entry.GetProperty("installed").GetBoolean(), entry.GetProperty("enabled").GetBoolean()));
        return entry;
    }

    public static IReadOnlyList<string> ReadRecallTexts(Session session)
        => [.. session.SnapshotEvents().Select(i => i.Data).OfType<UserMessagePayload>().Select(p => p.Message)
            .Where(m => m.Source is PluginMessageSource { Plugin: AgentPackage, Form: ContextForms.Recall })
            .Select(m => string.Concat(m.Content.OfType<TextBlock>().Select(b => b.Text)))];

    public static JsonDocument ParseReferencedPluginsJson(string recallText)
    {
        const string startTag = "<referenced-plugins>", endTag = "</referenced-plugins>";
        var start = recallText.IndexOf(startTag, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing {startTag} in: {recallText}");
        var contentStart = start + startTag.Length;
        var end = recallText.IndexOf(endTag, contentStart, StringComparison.Ordinal);
        Assert.True(end > contentStart, $"Missing {endTag} in: {recallText}");
        return JsonDocument.Parse(recallText[contentStart..end].Trim());
    }

    public static void Type(ChatWindow chat, string text)
    {
        foreach (var ch in text)
            chat.HandleKey(new ConsoleKeyInfo(ch, ConsoleKey.NoName, false, false, false));
    }

    public static string DrawFrame(ChatWindow chat)
    {
        var grid = new CellGrid(120, 30);
        chat.Draw(grid, LayoutEngine.Calculate(120, 30));
        return string.Join('\n', Enumerable.Range(0, grid.Height).Select(y =>
            new string([.. Enumerable.Range(0, grid.Width).Select(x => grid[x, y].Character)]).Replace("\0", "")));
    }

    public sealed class MentionTestScope(
        string? ownedDir,
        HarnessHome home,
        HarnessApp? app,
        HarnessPluginManager manager,
        PluginSandboxHost? sandbox,
        AgentRegistry? agents,
        Action? disposeLightweight) : IAsyncDisposable
    {
        private readonly List<IDisposable> _disposables = [];
        public HarnessHome Home { get; } = home;
        public HarnessApp App => app ?? throw new InvalidOperationException("Scope was created in lightweight mode without HarnessApp.");
        public HarnessPluginManager Manager { get; } = manager;
        public PluginSandboxHost? Sandbox { get; } = sandbox;

        public static async Task<MentionTestScope> CreateAsync(string prefix, CancellationToken ct, string? settingsYaml = null, bool isTui = false, HarnessHome? sharedHome = null)
        {
            var createdDir = sharedHome is null ? TempTree.CreateDirectory(prefix) : null;
            try
            {
                var home = sharedHome ?? HarnessHome.Resolve(createdDir!);
                if (sharedHome is null)
                    await File.WriteAllTextAsync(home.SettingsFile, settingsYaml ?? GuiTestEnvironment.HomeSettings, ct);
                var app = await ConfigBoot.Compose(
                    new HarnessOptions(
                        home,
                        Cwd: home.Root,
                        PluginsDirectory: Path.Combine(home.Root, "plugins"),
                        IsTui: isTui,
                        OwnsSessions: !isTui,
                        Client: isTui ? HarnessClientKinds.Tui : null),
                    global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
                return new(createdDir, home, app, app.Ctx.Get<HarnessPluginManager>("pluginManager")!, null, app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!, null);
            }
            catch
            {
                if (createdDir is not null) TempTree.Delete(createdDir);
                throw;
            }
        }

        public static async Task<MentionTestScope> CreateLightweightAsync(
            string prefix,
            CancellationToken ct,
            Action<PluginHost, PluginSandboxHost?>? configure = null,
            bool withAgentLoop = false,
            bool withSandbox = false,
            IReadOnlyList<INativePlugin>? nativePlugins = null,
            Action? beforeSnapshotCacheCommit = null)
        {
            var dir = TempTree.CreateDirectory(prefix);
            try
            {
                var (home, pluginsDir, settings) = (HarnessHome.Resolve(dir), Path.Combine(dir, "plugins"), new HarnessSettings());
                await File.WriteAllTextAsync(home.SettingsFile, "logging:\n  file: false\n", ct);
                var ctx = new Context();
                AgentRegistry? agents = null;
                if (withAgentLoop)
                {
                    _ = new SessionStore(ctx);
                    agents = new AgentRegistry(ctx);
                    _ = new AgentLoop(ctx);
                }
                PluginCapabilityFactory? caps = null;
                PluginSandboxHost? sandbox = null;
                if (withSandbox)
                {
                    caps = new PluginCapabilityFactory(ctx, new(home, settings, dir));
                    sandbox = new PluginSandboxHost(ctx, new(home, settings, dir), pluginsDir, null, caps);
                }
                var host = sandbox ?? new PluginHost();
                configure?.Invoke(host, sandbox);
                var composition = await Composition.StartAsync(ctx, []);
                var manager = new HarnessPluginManager(
                    host, composition, home, settings, [], nativePlugins ?? [], [], null, pluginsDir, sandbox, beforeSnapshotCacheCommit);
                ctx.Provide("pluginManager", manager);
                return new(dir, home, null, manager, sandbox, agents, () =>
                {
                    manager.Dispose();
                    sandbox?.Dispose();
                    caps?.Dispose();
                });
            }
            catch { TempTree.Delete(dir); throw; }
        }

        public async Task<AgentLoopAgent> CreateAgentAsync(CancellationToken ct)
        {
            var handle = await agents!.Create(new CreateAgentOptions(SessionId.Create($"session-{Guid.NewGuid():N}"), Home.Root, new AgentOptions("test", "test-model")), ct);
            var agent = (AgentLoopAgent)handle.Agent;
            _disposables.Add(handle.Dispose);
            _disposables.Add(agent);
            await agent.WhenIdle();
            return agent;
        }

        public ValueTask DisposeAsync()
        {
            for (var i = _disposables.Count - 1; i >= 0; i--) _disposables[i].Dispose();
            app?.Dispose();
            disposeLightweight?.Invoke();
            if (ownedDir is not null) TempTree.Delete(ownedDir);
            return ValueTask.CompletedTask;
        }
    }

    public sealed class DelayedPluginsWorkspaceHost(
        Task<IReadOnlyList<RemotePluginInfo>> pending,
        bool honorCancellation = true,
        bool supportsEditing = true) : InMemoryWorkspaceHost, IWorkspacePlugins
    {
        public override bool Supports(string capability)
            => capability == PluginsProtocol.Capability || supportsEditing && capability == SessionEditingProtocol.Capability;
        public override IWorkspacePlugins Plugins => this;
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken = default)
            => honorCancellation ? pending.WaitAsync(cancellationToken) : pending;
        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken = default) => Task.FromResult("ok");
    }

    public sealed class NoopPlugin : IDshPlugin
    {
        public string[] Inject => [];
        public IDisposable Apply(Context ctx, object? config) => new DelegateDisposable(() => true);
    }

    public sealed class ThrowingActivationPlugin(string secretMessage) : IDshPlugin
    {
        public string[] Inject => [];
        public IDisposable Apply(Context ctx, object? config) => throw new InvalidOperationException(secretMessage);
    }

    public sealed class FaultingNativePlugin(string package = "@acme/native-fault") : INativePlugin
    {
        public string Package { get; } = package;
        public NativePluginState State { get; private set; } = NativePluginState.Active;
        public string ConfigJson => "";
        public void Configure(string configJson) { }
        public void Activate(INativePluginHost host) { }
        public void Deactivate() { }
        public void RecordFault(string reason) => State = NativePluginState.Faulted;
        public void Dispose() { }
    }

    public static (ChatWindow Chat, Context Ctx) CreatePrefetchWindowWithCtx(MentionTestScope scope, IAgent agent, IWorkspaceHost host)
    {
        var tuiCtx = new Context();
        tuiCtx.Provide(AgentRegistry.ServiceName, scope.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!);
        tuiCtx.Provide(ISessionPersistence.ServiceName, scope.App.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName)!);
        tuiCtx.SetOwn(WorkspaceHostProp.Name, host);
        return (new ChatWindow(tuiCtx, agent, scope.Home), tuiCtx);
    }

    public static async Task<string> WaitForFrameAsync(ChatWindow chat, Func<string, bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var frame = "";
        while (DateTime.UtcNow < deadline)
        {
            chat.DrainUi();
            frame = DrawFrame(chat);
            if (predicate(frame))
                return frame;
            await Task.Delay(10, ct);
        }
        return frame;
    }

    public sealed class SequencePluginsWorkspaceHost(IReadOnlyList<Func<CancellationToken, Task<IReadOnlyList<RemotePluginInfo>>>> steps)
        : InMemoryWorkspaceHost, IWorkspacePlugins
    {
        public int Calls { get; private set; }
        public override bool Supports(string capability) => capability is PluginsProtocol.Capability or SessionEditingProtocol.Capability;
        public override IWorkspacePlugins Plugins => this;
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken = default)
        {
            var index = Math.Min(Calls++, steps.Count - 1);
            return steps[index](cancellationToken);
        }
        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken = default) => Task.FromResult("ok");
    }

    public sealed class FailingPluginsBackend(IRemoteHostBackend inner, Action? onList = null)
        : DelegatingRemoteHostBackend(inner), IRemotePluginsBackend, IRemoteSessionEditingBackend
    {
        private int _searchCalls;
        public bool ThrowOnList { get; set; } = true;
        public bool ThrowOnSearch { get; set; }
        public int SearchCalls => Volatile.Read(ref _searchCalls);
        public int ListCalls { get; private set; }
        public override IRemotePluginsBackend? Plugins => this;
        public override IRemoteSessionEditingBackend? SessionEditing => this;
        public Task<IReadOnlyList<RemotePluginInfo>> ListPluginsAsync(CancellationToken cancellationToken)
        {
            ListCalls++;
            onList?.Invoke();
            return ThrowOnList
                ? throw new InvalidOperationException("plugins rpc offline")
                : Inner.Plugins!.ListPluginsAsync(cancellationToken);
        }
        public Task<string> SetPluginPermissionAsync(string package, string permission, bool allowed, CancellationToken cancellationToken)
            => ThrowOnList
                ? throw new InvalidOperationException("plugins rpc offline")
                : Inner.Plugins!.SetPluginPermissionAsync(package, permission, allowed, cancellationToken);
        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken ct) => Inner.SessionEditing!.ExecuteSessionCommandAsync(sessionId, line, ct);
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken ct) => Inner.SessionEditing!.ListSessionCommandsAsync(sessionId, ct);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken ct) => Inner.SessionEditing!.RenameSessionAsync(sessionId, title, ct);
        public Task DeleteSessionAsync(string sessionId, CancellationToken ct) => Inner.SessionEditing!.DeleteSessionAsync(sessionId, ct);
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken ct) => Inner.SessionEditing!.SetSessionApprovalPolicyAsync(sessionId, policy, ct);
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken ct) => Inner.SessionEditing!.ListSubagentsAsync(rootSessionId, ct);
        public Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken ct) => Inner.SessionEditing!.ListSessionTimelineAsync(sessionId, ct);
        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken ct)
        {
            Interlocked.Increment(ref _searchCalls);
            return ThrowOnSearch
                ? throw new InvalidOperationException("search rpc offline")
                : Inner.SessionEditing!.SearchSessionsAsync(query, limit, ct);
        }
    }

    public sealed class ReplayProbeState
    {
        public long? OmitStreamSeq { get; set; }
        public long? PauseFillSeq { get; set; }
        public bool HoldNextTimelineCall { get; set; }
        public int TimelineCalls;
        public int ResumeCalls;
        public TaskCompletionSource FillEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PauseFillGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource TimelineEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PauseTimelineGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class ReplayTrackingBackend(IRemoteHostBackend inner, ReplayProbeState state)
        : DelegatingRemoteHostBackend(inner), IRemoteSessionBackend, IRemoteSessionEditingBackend
    {
        public override IRemoteSessionBackend Session => this;
        public override IRemoteSessionEditingBackend? SessionEditing => this;

        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken ct) => Inner.Session.ListSessionsAsync(ct);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => Inner.Session.CreateSessionAsync(cwd, route, provider, ct);
        public async Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct)
        {
            if (route is not null)
                Interlocked.Increment(ref state.ResumeCalls);
            return await Inner.Session.ResumeSessionAsync(sessionId, route, provider, ct);
        }
        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken ct)
        {
            if (state.PauseFillSeq is { } pause && fromEvent == pause)
            {
                state.FillEntered.TrySetResult();
                await state.PauseFillGate.Task.WaitAsync(ct);
            }
            return await Inner.Session.GetSessionSnapshotAsync(sessionId, fromEvent, maxEvents, ct);
        }
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken ct) => Inner.Session.SendMessageAsync(sessionId, text, images, ct);
        public Task InterruptAsync(string sessionId, CancellationToken ct) => Inner.Session.InterruptAsync(sessionId, ct);
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken ct) => Inner.Session.ListToolsAsync(sessionId, ct);
        public async Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken ct)
        {
            var stream = await Inner.Session.SubscribeAsync(sessionId, fromSeq, ct);
            return new RemoteHostStream<RemoteSessionEvent>(FilterStream(stream, ct), stream.DisposeAsync);
        }
        private async IAsyncEnumerable<RemoteSessionEvent> FilterStream(
            IAsyncEnumerable<RemoteSessionEvent> stream,
            [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var item in stream.WithCancellation(ct))
            {
                if (state.OmitStreamSeq is { } skip && item.Event?.Seq == skip)
                    continue;
                yield return item;
            }
        }
        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken ct) => Inner.SessionEditing!.ExecuteSessionCommandAsync(sessionId, line, ct);
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken ct) => Inner.SessionEditing!.ListSessionCommandsAsync(sessionId, ct);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken ct) => Inner.SessionEditing!.RenameSessionAsync(sessionId, title, ct);
        public Task DeleteSessionAsync(string sessionId, CancellationToken ct) => Inner.SessionEditing!.DeleteSessionAsync(sessionId, ct);
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken ct) => Inner.SessionEditing!.SetSessionApprovalPolicyAsync(sessionId, policy, ct);
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken ct) => Inner.SessionEditing!.ListSubagentsAsync(rootSessionId, ct);
        public async Task<IReadOnlyList<RemoteTimelineEntry>> ListSessionTimelineAsync(string sessionId, CancellationToken ct)
        {
            Interlocked.Increment(ref state.TimelineCalls);
            if (state.HoldNextTimelineCall)
            {
                state.TimelineEntered.TrySetResult();
                await state.PauseTimelineGate.Task.WaitAsync(ct);
            }
            return await Inner.SessionEditing!.ListSessionTimelineAsync(sessionId, ct);
        }
        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken ct) => Inner.SessionEditing!.SearchSessionsAsync(query, limit, ct);
    }

    public sealed class HangingSubagentBackend(IRemoteHostBackend inner)
        : DelegatingRemoteHostBackend(inner), IRemoteSessionBackend
    {
        public bool HangNextSnapshotRange { get; set; }
        public bool HangNextAnchorSnapshot { get; set; }
        public override IRemoteSessionBackend Session => this;
        public Task<IReadOnlyList<RemoteSessionSummary>> ListSessionsAsync(CancellationToken ct) => Inner.Session.ListSessionsAsync(ct);
        public Task<RemoteSessionSummary> CreateSessionAsync(string cwd, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => Inner.Session.CreateSessionAsync(cwd, route, provider, ct);
        public Task<RemoteSessionSummary> ResumeSessionAsync(string sessionId, RemoteModelRoute? route, RemoteProviderSpec? provider, CancellationToken ct) => Inner.Session.ResumeSessionAsync(sessionId, route, provider, ct);
        public async Task<RemoteSessionSnapshot> GetSessionSnapshotAsync(string sessionId, long fromEvent, int maxEvents, CancellationToken ct)
        {
            if (HangNextSnapshotRange || (HangNextAnchorSnapshot && maxEvents == 1 && fromEvent > 0))
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            return await Inner.Session.GetSessionSnapshotAsync(sessionId, fromEvent, maxEvents, ct);
        }
        public Task SendMessageAsync(string sessionId, string text, IReadOnlyList<RemoteImageBlock> images, CancellationToken ct) => Inner.Session.SendMessageAsync(sessionId, text, images, ct);
        public Task InterruptAsync(string sessionId, CancellationToken ct) => Inner.Session.InterruptAsync(sessionId, ct);
        public Task<IReadOnlyList<string>> ListToolsAsync(string sessionId, CancellationToken ct) => Inner.Session.ListToolsAsync(sessionId, ct);
        public Task<RemoteHostStream<RemoteSessionEvent>> SubscribeAsync(string sessionId, long fromSeq, CancellationToken ct) => Inner.Session.SubscribeAsync(sessionId, fromSeq, ct);
    }

    public sealed class DisconnectMidRefreshHost : InMemoryWorkspaceHost, IWorkspaceSessionEditing
    {
        private readonly SessionId _parentId;
        private readonly SessionId _childId;
        private readonly Action _onListed;

        public DisconnectMidRefreshHost(SessionId parentId, SessionId childId, Action onListed)
        {
            _parentId = parentId;
            _childId = childId;
            _onListed = onListed;
            Summaries.Add(new RemoteSessionSummary(parentId.Value, "/tmp/mid", HostSessionStatuses.Idle, 0, "mid", null, 0));
            Events[parentId.Value] = [new SessionEvent { Type = SessionEventTypes.TurnStart, Seq = 0, Time = 0, Data = new TurnStartPayload(1) }];
            Events[childId.Value] = [new SessionEvent { Type = SessionEventTypes.UserMessage, Seq = 0, Time = 0, Data = new UserMessagePayload(MessageFactory.CreateUserText("child")) }];
        }

        public override bool Supports(string capability) => capability is SessionEditingProtocol.Capability or PluginsProtocol.Capability;
        public override IWorkspaceSessionEditing SessionEditing => this;

        public Task<RemoteCommandResult> ExecuteSessionCommandAsync(string sessionId, string line, CancellationToken cancellationToken = default)
            => Task.FromResult(new RemoteCommandResult(true, "ok", null));
        public Task<IReadOnlyList<RemoteCommandDescriptor>> ListSessionCommandsAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteCommandDescriptor>>([]);
        public Task RenameSessionAsync(string sessionId, string title, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetSessionApprovalPolicyAsync(string sessionId, string policy, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<RemoteSubagentInfo>> ListSubagentsAsync(string rootSessionId, CancellationToken cancellationToken = default)
        {
            _onListed();
            return Task.FromResult<IReadOnlyList<RemoteSubagentInfo>>([
                new RemoteSubagentInfo(_childId.Value, _parentId.Value, 1, "one-shot", "mid-child", false, false, 1),
            ]);
        }
        public Task<IReadOnlyList<RemoteTimelineEntry>> SessionTimelineAsync(string sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteTimelineEntry>>([]);
        public Task<IReadOnlyList<RemoteSessionSearchHit>> SearchSessionsAsync(string query, int limit, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RemoteSessionSearchHit>>([]);
    }

    public sealed class DisconnectMidRefreshMachine(MachineSpec spec, IWorkspaceHost host) : IWorkspaceMachine
    {
        private volatile int _offline;
        public int OfflineAfterListed;
        public int WaitConnectedWhileOfflineCalls;

        public MachineSpec Machine { get; } = spec;
        public MachineConnectionState State => _offline == 0 ? MachineConnectionState.Connected : MachineConnectionState.Offline;
        public string? Detail => _offline == 0 ? null : "offline";
        public HostInfo? Info => new(HostProtocol.Version, "1.0.0", "linux", "/tmp/mid");
        public HostHelloResponse? Hello => host.Hello;
        public IReadOnlyList<RemoteSessionSummary> Sessions => [];
        public RemotePendingList Pending => new([], []);
        public RemoteNotifyPage? Notifications => null;
        public int UnreadNotifications => 0;
        public IWorkspaceMachineNetwork Network => throw new NotSupportedException();
        public IWorkspaceHost? CurrentClient => _offline == 0 ? host : null;
        public event Action<IWorkspaceMachine>? StateChanged;
        public event Action<IWorkspaceMachine>? SessionsChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? SubagentsChanged { add { } remove { } }
        public event Action<IWorkspaceMachine>? PendingChanged { add { } remove { } }
        public event Action<IWorkspaceMachine, RemoteNotificationChange?>? NotificationsChanged { add { } remove { } }
        public void Start() { }
        public void RequestReconnect() { }
        public void SetOffline()
        {
            Interlocked.Exchange(ref _offline, 1);
            Interlocked.Exchange(ref OfflineAfterListed, 1);
            StateChanged?.Invoke(this);
        }
        public Task WaitSettledAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<WorkspaceHostLease> WaitConnectedAsync(CancellationToken cancellationToken)
        {
            if (_offline != 0)
            {
                Interlocked.Increment(ref WaitConnectedWhileOfflineCalls);
                throw new InvalidOperationException("background refresh must not wait on offline machine");
            }
            return Task.FromResult(new WorkspaceHostLease(host, cancellationToken, Task.CompletedTask));
        }
        public IAsyncEnumerable<RemoteSessionEvent> SubscribeAsync(string sessionId, long fromSeq, CancellationToken cancellationToken)
            => host.SubscribeAsync(sessionId, fromSeq, cancellationToken);
        public Task AttachPtyAsync(string ptyId, Stream input, Stream output, CancellationToken cancellationToken,
            Func<IWorkspaceHost, CancellationToken, Task>? prepare = null) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public sealed class DisconnectMidRefreshServices(HarnessHome home, Func<IWorkspaceClient> factory) : IWorkspaceServices
    {
        private readonly FleetWorkspaceServices _inner = new(new MachineStore(home), FleetConnectionTests.TestOptions with { AutoReconnect = false, StartLocalHost = null });
        public HarnessHome? LocalHome => _inner.LocalHome;
        public IMachineCatalog Store => _inner.Store;
        public IMachineAdministration Administration => _inner.Administration;
        public IWorkspaceClient CreateClient() => factory();
        public IWorkspaceProxyProbe CreateProxyProbe() => _inner.CreateProxyProbe();
        public Task SelectBorrowedOutboundAsync(string? machine, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ProxyProbeResult> ProbeBorrowedOutboundAsync(string machine, Guid operationId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    public sealed class DelegateDisposable(Func<bool> unregister) : IDisposable { public void Dispose() => unregister(); }
}
