using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Boot;
using Dsh.Fabric;
using Dsh.Fabric.Runtime;
using Dsh.Fabric.Services;
using Dsh.Host;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class FabricGuiTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Platform", "UnixOnly")]
    public async Task ChangingTheAttachmentCancelsAQuietPeer(bool changeDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("The control socket fixture uses a Unix domain socket.");
            return;
        }
        var directory = TempTree.CreateCompactSocketDirectory();
        try
        {
            await HeadlessGui.RunAsync(async () =>
            {
                var control = Directory.CreateDirectory(Path.Combine(directory, "run-v1"));
                var socketPath = Path.Combine(control.FullName, "control.sock");
                TempTree.AssertFitsMacOsSocketLimit(socketPath);
                using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                listener.Bind(new UnixDomainSocketEndPoint(socketPath));
                listener.Listen(1);
                using var model = new FabricViewModel { StateDirectory = directory };
                var cancellationToken = TestContext.Current.CancellationToken;
                var connecting = model.ConnectCommand.ExecuteAsync(null);
                using var accepted = await listener.AcceptAsync(cancellationToken);
                using var stream = new NetworkStream(accepted);
                Assert.Equal(1, await stream.ReadAsync(new byte[1], cancellationToken));
                Assert.False(connecting.IsCompleted);

                if (changeDirectory) model.StateDirectory = Path.Combine(directory, "replacement");
                else model.DisconnectCommand.Execute(null);

                await connecting.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
                Assert.True(model.ConnectCommand.CanExecute(null));
                Assert.False(model.Connected);
            });
        }
        finally { TempTree.Delete(directory); }
    }

    [Fact]
    public async Task NativeManagementForms_RenderNestedAgentInput_AndArrayRemovalWorks()
    {
        await HeadlessGui.RunAsync(() =>
        {
            using var model = new FabricViewModel();
            model.SelectedGroup = "Agents / 任务";
            model.SelectedCommand = model.Commands.Single(command => command.Operation == "agent_define");
            var arguments = model.Fields.Single(field => field.Name == "args");
            arguments.AddItemCommand.Execute(null);
            arguments.Items[0].Text = "--stdio";
            var view = new FabricView { DataContext = model };
            var window = new Window { Content = view, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                view.GetVisualDescendants().OfType<TabControl>().Single().SelectedIndex = 1;
                window.Measure(new Size(1200, 800));
                window.Arrange(new Rect(0, 0, 1200, 800));
                Dispatcher.UIThread.RunJobs();
                var remove = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "移除"));
                Assert.NotNull(remove.Command);
                remove.Command.Execute(remove.CommandParameter);
                Assert.Empty(arguments.Items);
                Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "max tasks");
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("public_relay_configure", "url")]
    public void RelayForms_EnforceRuntimeUrlByteLimit(string operation, string fieldName)
    {
        const int runtimeUrlLimit = 512;
        const string prefix = "https://relay.example/";
        var field = FabricCommandCatalog.Commands.Single(command => command.Operation == operation)
            .CreateFields().Single(field => field.Name == fieldName);
        field.Text = $"{prefix}{new string('a', runtimeUrlLimit - prefix.Length)}";
        Assert.Equal(field.Text, field.BuildValue()!.GetValue<string>());

        field.Text += "a";
        Assert.Throws<InvalidOperationException>(() => field.BuildValue());
    }

    [Fact]
    public void NativeGrantForm_ProducesAllEightIndependentPermissions()
    {
        using var model = new FabricViewModel();
        model.SelectedGroup = "Spaces / 授权";
        model.SelectedCommand = model.Commands.Single(command => command.Operation == "space_grant");
        model.Fields.Single(field => field.Name == "space_id").Text = new string('a', 64);
        model.Fields.Single(field => field.Name == "peer_endpoint_id").Text = new string('b', 64);
        model.Fields.Single(field => field.Name == "files_read").Checked = true;
        model.Fields.Single(field => field.Name == "process").Checked = true;

        var values = model.Fields.ToDictionary(field => field.Name, field => field.BuildValue());

        Assert.Equal(10, values.Count);
        Assert.True(values["files_read"]!.GetValue<bool>());
        Assert.True(values["process"]!.GetValue<bool>());
        Assert.False(values["files_write"]!.GetValue<bool>());
        Assert.False(values["agent"]!.GetValue<bool>());
        Assert.DoesNotContain("request_id", values.Keys);
    }

    [Fact]
    public void NativeForms_KeepUnusedExposureFieldsNull_AndRejectNoncanonicalIdentity()
    {
        using var model = new FabricViewModel();
        model.SelectedGroup = "资源暴露 / 托管服务";
        model.SelectedCommand = model.Commands.Single(command => command.Operation == "service_expose");
        var space = model.Fields.Single(field => field.Name == "space_id");
        space.Text = new string('A', 64);
        Assert.Throws<InvalidOperationException>(() => space.BuildValue());
        space.Text = new string('a', 64);
        model.Fields.Single(field => field.Name == "kind").Text = "exec";

        Assert.NotNull(space.BuildValue());
        Assert.All(model.Fields.Where(field => field.IsNullable), field => Assert.Null(field.BuildValue()));
    }

    [Fact]
    public void NativeForms_ValidateNestedCollections_WithoutRawJsonInput()
    {
        var command = FabricCommandCatalog.Commands.Single(command => command.Operation == "agent_task_submit");
        var message = command.CreateFields().Single(field => field.Name == "message");
        var part = Assert.Single(message.Children.Single(field => field.Name == "parts").Items);
        part.Children.Single(field => field.Name == "content").Text = "Inspect the authorized root.";

        var value = message.BuildValue()!;

        Assert.Equal("user", value["role"]!.GetValue<string>());
        Assert.Equal("text", value["parts"]![0]!["kind"]!.GetValue<string>());
        Assert.Equal("Inspect the authorized root.", value["parts"]![0]!["content"]!.GetValue<string>());
    }

    [Fact]
    public async Task RemoteServicePage_RendersEveryNativeFamily_AndUsesTypedOperationFields()
    {
        await HeadlessGui.RunAsync(() =>
        {
            using var model = new FabricViewModel();
            var expected = new[] { "agent", "exec", "files", "process", "proxy", "service", "shell", "transfer" };
            Assert.Equal(expected, model.Remote.Operations.Select(operation => operation.Family).Distinct().Order().ToArray());
            var view = new FabricRemoteView { DataContext = model.Remote };
            var window = new Window { Content = view, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                model.Remote.SelectedOperation = model.Remote.Operations.Single(operation => operation.Name == "call");
                Dispatcher.UIThread.RunJobs();
                view.GetVisualDescendants().OfType<Expander>().Single(expander => Equals(expander.Header, "托管服务流交互")).IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(model.Remote.Fields, field => field.Name == "body_hex" && field.IsString);
                Assert.Contains(model.Remote.Fields, field => field.Name == "version" && field.IsNumber);
                Assert.Contains(model.Remote.Fields, field => field.Name == "keep_input_open" && field.IsBoolean);
                Assert.Contains(view.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "发送控制"));
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("submit")]
    [InlineData("send")]
    public void RemoteAgentMessage_UsesTheNativeUtf8ByteBoundary(string name)
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == "agent" && item.Name == name);
        var message = operation.Fields.Single(field => field.Name == "message");
        message.Text = new string('界', FabricServiceRequests.MaximumAgentMessageBytes / Encoding.UTF8.GetByteCount("界"));

        Assert.Equal(FabricServiceRequests.MaximumAgentMessageBytes, Encoding.UTF8.GetByteCount(message.BuildValue()!.GetValue<string>()));
        message.Text += "a";
        Assert.Throws<InvalidOperationException>(() => message.BuildValue());
    }

    [Fact]
    public void HostedInlineBody_UsesTheNativeBinaryBoundary()
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == "service" && item.Name == "call");
        var body = operation.Fields.Single(field => field.Name == "body_hex");
        body.Text = Convert.ToHexStringLower(new byte[FabricServiceRequests.MaximumHostedCallBodyBytes]);
        operation.Fields.Single(field => field.Name == "version").Number = 1;
        operation.Fields.Single(field => field.Name == "service").Text = "example";
        operation.Fields.Single(field => field.Name == "operation").Text = "echo";

        Assert.NotNull(operation.Prepare().Body);
        body.Text += "00";
        Assert.Throws<InvalidOperationException>(() => body.BuildValue());
    }

    [Theory]
    [InlineData(null, "00", true)]
    [InlineData("payload.bin", "", true)]
    [InlineData("payload.bin", "00", false)]
    [InlineData("", "", false)]
    [InlineData(" ", "", false)]
    public void HostedInputFile_IsOptionalAndExclusiveWithInlineInput(string? path, string hex, bool valid)
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == "service" && item.Name == "call");
        var file = operation.Fields.Single(field => field.Name == "input_file");
        Assert.True(file.IsNullable && file.IsNull);
        file.Text = path ?? "";
        file.IsNull = path is null;
        operation.Fields.Single(field => field.Name == "service").Text = "example";
        operation.Fields.Single(field => field.Name == "operation").Text = "pipe";
        operation.Fields.Single(field => field.Name == "version").Number = 2;
        operation.Fields.Single(field => field.Name == "input_hex").Text = hex;
        if (valid)
        {
            var prepared = operation.Prepare();
            Assert.NotNull(prepared.Body);
            Assert.NotNull(Assert.IsType<FabricServiceOperations.StreamIntent>(prepared.Intent).SendInputAsync);
        }
        else Assert.Throws<ArgumentException>(() => operation.Prepare());
    }

    [Theory]
    [InlineData("service", "call", "input_hex", true)]
    [InlineData("process", "process stdin", "input", false)]
    public void StreamInput_PreservesPayloadsLargerThanOneNativeFrame(string family, string name, string fieldName, bool hex)
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == family && item.Name == name);
        var field = operation.Fields.Single(item => item.Name == fieldName);
        var payload = new string('界', FabricServiceSession.MaximumDataLength);
        field.Text = hex ? Convert.ToHexStringLower(Encoding.UTF8.GetBytes(payload)) : payload;

        Assert.Equal(field.Text, field.BuildValue()!.GetValue<string>());
        Assert.True(Encoding.UTF8.GetByteCount(payload) > FabricServiceSession.MaximumDataLength);
    }

    [Theory]
    [InlineData("files", "list", "path")]
    [InlineData("files", "stat", "path")]
    [InlineData("files", "mkdir", "path")]
    [InlineData("files", "read", "path")]
    [InlineData("files", "write", "path")]
    [InlineData("files", "rename", "from")]
    [InlineData("files", "rename", "to")]
    [InlineData("files", "remove", "path")]
    [InlineData("transfer", "download", "path")]
    [InlineData("transfer", "upload", "path")]
    public void RemotePaths_KeepTheRootAndSeparatorsOutsideTheComponentByteBudget(string family, string name, string fieldName)
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == family && item.Name == name);
        var field = operation.Fields.Single(item => item.Name == fieldName);
        field.Text = $"{new string('a', 64)}:/{string.Join('/', Enumerable.Repeat(new string('b', 64), 64))}";

        Assert.Equal(FabricServiceRequests.MaximumRemotePathTextBytes, Encoding.UTF8.GetByteCount(field.BuildValue()!.GetValue<string>()));
        Assert.NotNull(FabricServiceRequests.Path(field.Text));
        field.Text += "b";
        Assert.Throws<InvalidOperationException>(() => field.BuildValue());
    }

    [Fact]
    public void FilesRead_PreservesTheNativeZeroLengthRequest()
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == "files" && item.Name == "read");
        var length = operation.Fields.Single(field => field.Name == "length");
        operation.Fields.Single(field => field.Name == "path").Text = "data:/file";
        Assert.Equal((ulong)FabricServiceRequests.MaximumInlineFileBytes, length.BuildValue()!.GetValue<ulong>());
        length.Number = FabricServiceRequests.MaximumInlineFileBytes + 1;
        Assert.Throws<InvalidOperationException>(() => length.BuildValue());
        length.Number = 0;

        Assert.Equal(0U, operation.Prepare().Body![3]!.GetValue<uint>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProcessAttach_UsesTheRequestedStdinModeForBothTheWireAndTerminal(bool enableInput)
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == "process" && item.Name == "process attach");
        operation.Fields.Single(field => field.Name == "process_id").Text = new string('1', 32);
        operation.Fields.Single(field => field.Name == "stdin").Checked = enableInput;

        var prepared = operation.Prepare();

        var terminal = Assert.IsType<FabricServiceOperations.TerminalIntent>(prepared.Intent);
        Assert.Equal(enableInput, terminal.AllowsInput);
        Assert.Equal(enableInput, prepared.Body![3]!.GetValue<bool>());
        Assert.False(terminal.SupportsResize);
    }

    [Theory]
    [InlineData("transfer", "upload")]
    [InlineData("transfer", "download")]
    [InlineData("agent", "artifact")]
    public void LocalTransferPaths_AreValidatedByTheLocalFilesystem(string family, string name)
    {
        var operation = FabricRemoteOperation.Create().Single(item => item.Family == family && item.Name == name);
        var field = operation.Fields.Single(item => item.Name == "local_path");
        field.Text = new string('p', 4097);

        Assert.Equal(field.Text, field.BuildValue()!.GetValue<string>());
    }

    [Fact]
    public void ResultTree_RetainsDistinctConnectivityAndAuthorizationFields()
    {
        using var value = JsonDocument.Parse("""{"connections":[{"state":"connected"}],"spaces":[{"files_read":false}],"reachability":{"direct":true}}""");
        var nodes = FabricResultNode.ChildrenOf(value.RootElement);

        Assert.Equal(["connections", "spaces", "reachability"], nodes.Select(node => node.Label));
        Assert.Equal("state: connected", Assert.Single(Assert.Single(nodes[0].Children).Children).Label);
        Assert.Equal("files read: False", Assert.Single(Assert.Single(nodes[1].Children).Children).Label);
    }

    [Fact]
    public void ResultTree_DisplaysEquivalentValuesAndDetectsChangedTelemetry()
    {
        using var snapshot = JsonDocument.Parse("""{"peer_status":[{"peer_name":"peer \"A\"\nready"},true,false,null,18446744073709551615,[]]}""");
        var response = new JsonArray(new JsonObject { ["peer_name"] = "peer \"A\"\nready" }, true, false, null, ulong.MaxValue, new JsonArray());
        var responseBody = new JsonObject { ["peer_status"] = response };
        var snapshotTree = Assert.Single(FabricResultNode.ChildrenOf(snapshot.RootElement));
        var responseTree = Assert.Single(FabricResultNode.ChildrenOf(responseBody));

        Assert.Equal("peer status", snapshotTree.Label);
        Assert.Equal(["[0]", "[1]: True", "[2]: False", "[3]: ", "[4]: 18446744073709551615", "[5]"],
            snapshotTree.Children.Select(node => node.Label));
        Assert.Equal("peer name: peer \"A\"\nready", Assert.Single(snapshotTree.Children[0].Children).Label);
        Assert.Empty(snapshotTree.Children[5].Children);
        Assert.True(snapshotTree.HasSameContent(responseTree));

        response[1] = false;
        Assert.False(snapshotTree.HasSameContent(Assert.Single(FabricResultNode.ChildrenOf(responseBody))));
    }

    [Theory]
    [InlineData("null", "value: ")]
    [InlineData("false", "value: False")]
    [InlineData("\"peer A\"", "value: peer A")]
    public void ResultTree_DisplaysRootScalars(string json, string label)
    {
        using var value = JsonDocument.Parse(json);
        Assert.Equal(label, Assert.Single(FabricResultNode.ChildrenOf(value.RootElement)).Label);
        Assert.Equal(label, Assert.Single(FabricResultNode.ChildrenOf(JsonNode.Parse(json))).Label);
    }

    [Fact]
    public async Task FailedMutation_RetainsRequestIdentity_AndNeedsExplicitReconciliation()
    {
        var state = TempTree.CreateSocketDirectory("fabricg");
        try
        {
            using var model = new FabricViewModel { StateDirectory = state };
            model.SelectedGroup = "Spaces / 授权";
            model.SelectedCommand = model.Commands.Single(command => command.Operation == "space_create");
            model.Fields.Single(field => field.Name == "name").Text = "gui-request-identity";
            model.Confirmed = true;

            await model.ExecuteCommand.ExecuteAsync(null);
            var request = model.RequestId;
            Assert.True(model.HasPending);
            Assert.Equal(32, request.Length);

            await model.RetryCommand.ExecuteAsync(null);
            Assert.True(model.HasPending);
            Assert.Equal(request, model.RequestId);
            model.SelectedCommand = model.Commands.Single(command => command.Operation == "space_list");
            Assert.True(model.CanExecuteSelected);
            await model.ExecuteCommand.ExecuteAsync(null);
            Assert.True(model.HasPending);
            Assert.Equal(request, model.RequestId);
            model.Confirmed = false;
            model.AcknowledgePendingCommand.Execute(null);
            Assert.True(model.HasPending);
            model.Confirmed = true;
            model.AcknowledgePendingCommand.Execute(null);
            Assert.False(model.HasPending);
        }
        finally { TempTree.Delete(state); }
    }

    [Fact]
    public void NativeManagementCatalog_OmitsStandaloneGracefulShutdown_AndDefaultsToHarnessHomeFabricPath()
    {
        Assert.DoesNotContain(FabricCommandCatalog.Commands, command => command.Operation == "graceful_shutdown");
        var customHome = HarnessHome.Resolve(Path.Combine(Path.GetTempPath(), $"dsh-fabric-home-{Guid.NewGuid():N}"));
        using var model = new FabricViewModel(customHome.FabricPath);
        Assert.Equal(customHome.FabricPath, model.StateDirectory);
    }

    [Fact]
    public async Task HarnessEntrypoint_DoesNotExposeStandaloneFabricCli()
    {
        var exitCode = await HarnessEntrypoint.RunAsync(["fabric", "--state-dir", Path.GetTempPath(), "status"]);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public async Task HarnessRemoteHostBackend_EmbedsIsolatedFabricPerHost_AndDisposesWithHost()
    {
        var rootA = TempTree.CreateCompactSocketDirectory();
        var rootB = TempTree.CreateCompactSocketDirectory();
        var fabricA = TempTree.CreateCompactSocketDirectory();
        var fabricB = TempTree.CreateCompactSocketDirectory();
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            if (!OperatingSystem.IsWindows())
            {
                TempTree.AssertFitsMacOsSocketLimit(Path.Combine(fabricA, "run-v1", "control.sock"));
                TempTree.AssertFitsMacOsSocketLimit(Path.Combine(fabricB, "run-v1", "control.sock"));
            }

            var homeA = HarnessHome.Resolve(rootA);
            var homeB = HarnessHome.Resolve(rootB);
            using var appA = await ConfigBoot.Compose(
                new HarnessOptions(homeA, rootA, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            using var appB = await ConfigBoot.Compose(
                new HarnessOptions(homeB, rootB, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            appA.Ctx.SetOwn("fabricStateDirectory", fabricA);
            appB.Ctx.SetOwn("fabricStateDirectory", fabricB);

            await using (var hostA = await HarnessRemoteHostBackend.CreateAsync(appA, cancellationToken: cancellationToken))
            await using (var hostB = await HarnessRemoteHostBackend.CreateAsync(appB, cancellationToken: cancellationToken))
            {
                Assert.Equal(fabricA, appA.Ctx.GetProp("fabricStateDirectory"));
                Assert.Equal(fabricB, appB.Ctx.GetProp("fabricStateDirectory"));
                Assert.True(FabricRuntimeHost.IsTransportAvailable);

                var controlA = Assert.IsType<FabricHostControl>(appA.Ctx.GetProp(FabricHostControl.PropName));
                Assert.Same(controlA, hostA.FabricControl);
                Assert.Equal("Running", controlA.State);

                Assert.NotNull(hostA.Fabric);
                Assert.NotNull(hostB.Fabric);
                Assert.Equal(fabricA, hostA.Fabric.StateDirectory);
                Assert.Equal(fabricB, hostB.Fabric.StateDirectory);
                Assert.NotEqual(hostA.Fabric.EndpointId, hostB.Fabric.EndpointId);

                var infoA = await new FabricClient(fabricA).CallAsync(
                    new JsonObject { ["operation"] = "endpoint_info" }, cancellationToken);
                var infoB = await new FabricClient(fabricB).CallAsync(
                    new JsonObject { ["operation"] = "endpoint_info" }, cancellationToken);
                var payloadA = infoA.GetProperty("result").GetProperty("payload");
                Assert.Equal(hostA.Fabric.EndpointId, payloadA.GetProperty("endpoint_id").GetString());
                Assert.False(string.IsNullOrWhiteSpace(payloadA.GetProperty("transport").GetProperty("mode").GetString()));
                Assert.Equal(hostB.Fabric.EndpointId, infoB.GetProperty("result").GetProperty("payload").GetProperty("endpoint_id").GetString());
            }

            await Assert.ThrowsAnyAsync<Exception>(() => new FabricClient(fabricA).CallAsync(
                new JsonObject { ["operation"] = "status" }, cancellationToken));
        }
        finally
        {
            TempTree.Delete(rootA);
            TempTree.Delete(rootB);
            TempTree.Delete(fabricA);
            TempTree.Delete(fabricB);
        }
    }

    [Fact]
    public async Task FabricViewModel_ControlsHostLifecycle_AndTracksTransportStatus()
    {
        var root = TempTree.CreateCompactSocketDirectory();
        var fabricDir = TempTree.CreateCompactSocketDirectory();
        try
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            if (!OperatingSystem.IsWindows())
                TempTree.AssertFitsMacOsSocketLimit(Path.Combine(fabricDir, "run-v1", "control.sock"));

            var home = HarnessHome.Resolve(root);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(home, root, IsTui: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            app.Ctx.SetOwn("fabricStateDirectory", fabricDir);

            await using var host = await HarnessRemoteHostBackend.CreateAsync(app, cancellationToken: cancellationToken);
            using var model = new FabricViewModel(host.FabricControl.StateDirectory, host.FabricControl);

            Assert.True(model.CanControlHostLifecycle);
            Assert.Equal("Running", model.LifecycleStatus);
            Assert.False(model.StartHostCommand.CanExecute(null));
            Assert.True(model.StopHostCommand.CanExecute(null));
            Assert.True(model.RestartHostCommand.CanExecute(null));

            await model.ConnectCommand.ExecuteAsync(null);
            Assert.True(model.Connected);
            Assert.NotEqual("未连接", model.TransportStatus);

            await model.StopHostCommand.ExecuteAsync(null);
            Assert.Equal("Stopped", host.FabricControl.State);
            Assert.Null(host.Fabric);
            Assert.Equal("Stopped", model.LifecycleStatus);
            Assert.False(model.Connected);
            Assert.True(model.StartHostCommand.CanExecute(null));

            await model.StartHostCommand.ExecuteAsync(null);
            Assert.Equal("Running", host.FabricControl.State);
            Assert.NotNull(host.Fabric);
            Assert.Equal("Running", model.LifecycleStatus);
            Assert.True(model.Connected);

            await model.RestartHostCommand.ExecuteAsync(null);
            Assert.Equal("Running", host.FabricControl.State);
            Assert.True(model.Connected);
        }
        finally
        {
            TempTree.Delete(root);
            TempTree.Delete(fabricDir);
        }
    }
}
