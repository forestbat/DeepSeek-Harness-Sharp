using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;

namespace Dsh.Tests;

[Collection(GuiSerialCollection.CollectionName)]
public sealed class Ma2aGuiTests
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
                using var model = new Ma2aViewModel { StateDirectory = directory };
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
    public async Task NativeManagementForms_RenderArrayInput_AndArrayRemovalWorks()
    {
        await HeadlessGui.RunAsync(() =>
        {
            using var model = new Ma2aViewModel();
            model.SelectedGroup = "连接 / 中继";
            model.SelectedCommand = model.Commands.Single(command => command.Operation == "private_relay_configure");
            var servedSpaces = model.Fields.Single(field => field.Name == "served_space_ids");
            servedSpaces.AddItemCommand.Execute(null);
            servedSpaces.Items[0].Text = new string('a', 64);
            var view = new Ma2aView { DataContext = model };
            var window = new Window { Content = view, Width = 1200, Height = 800 };
            try
            {
                window.Show();
                var tabs = view.GetVisualDescendants().OfType<TabControl>().Single();
                Assert.Equal(["Runtime / 节点 / Spaces", "原生管理"],
                    tabs.Items.OfType<TabItem>().Select(tab => Assert.IsType<string>(tab.Header)));
                Assert.DoesNotContain(view.GetVisualDescendants(),
                    visual => visual.GetType().Name.Contains("Ma2aRemote", StringComparison.Ordinal));
                tabs.SelectedIndex = 1;
                window.Measure(new Size(1200, 800));
                window.Arrange(new Rect(0, 0, 1200, 800));
                Dispatcher.UIThread.RunJobs();
                var remove = view.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "移除"));
                Assert.NotNull(remove.Command);
                remove.Command.Execute(remove.CommandParameter);
                Assert.Empty(servedSpaces.Items);
                Assert.Contains(view.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "served space ids");
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("public_relay_configure", "url")]
    [InlineData("private_relay_configure", "public_url")]
    public void RelayForms_EnforceRuntimeUrlByteLimit(string operation, string fieldName)
    {
        const int runtimeUrlLimit = 512;
        const string prefix = "https://relay.example/";
        var field = Ma2aCommandCatalog.Commands.Single(command => command.Operation == operation)
            .CreateFields().Single(field => field.Name == fieldName);
        field.Text = $"{prefix}{new string('a', runtimeUrlLimit - prefix.Length)}";
        Assert.Equal(field.Text, field.BuildValue()!.GetValue<string>());

        field.Text += "a";
        Assert.Throws<InvalidOperationException>(() => field.BuildValue());
    }

    [Fact]
    public void NativeGrantForm_ProducesAllEightIndependentPermissions()
    {
        using var model = new Ma2aViewModel();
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
    public void ResultTree_RetainsDistinctConnectivityAndAuthorizationFields()
    {
        using var value = JsonDocument.Parse("""{"connections":[{"state":"connected"}],"spaces":[{"files_read":false}],"reachability":{"direct":true}}""");
        var nodes = Ma2aResultNode.ChildrenOf(value.RootElement);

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
        var snapshotTree = Assert.Single(Ma2aResultNode.ChildrenOf(snapshot.RootElement));
        var responseTree = Assert.Single(Ma2aResultNode.ChildrenOf(responseBody));

        Assert.Equal("peer status", snapshotTree.Label);
        Assert.Equal(["[0]", "[1]: True", "[2]: False", "[3]: ", "[4]: 18446744073709551615", "[5]"],
            snapshotTree.Children.Select(node => node.Label));
        Assert.Equal("peer name: peer \"A\"\nready", Assert.Single(snapshotTree.Children[0].Children).Label);
        Assert.Empty(snapshotTree.Children[5].Children);
        Assert.True(snapshotTree.HasSameContent(responseTree));

        response[1] = false;
        Assert.False(snapshotTree.HasSameContent(Assert.Single(Ma2aResultNode.ChildrenOf(responseBody))));
    }

    [Theory]
    [InlineData("null", "value: ")]
    [InlineData("false", "value: False")]
    [InlineData("\"peer A\"", "value: peer A")]
    public void ResultTree_DisplaysRootScalars(string json, string label)
    {
        using var value = JsonDocument.Parse(json);
        Assert.Equal(label, Assert.Single(Ma2aResultNode.ChildrenOf(value.RootElement)).Label);
        Assert.Equal(label, Assert.Single(Ma2aResultNode.ChildrenOf(JsonNode.Parse(json))).Label);
    }

    [Fact]
    public async Task FailedMutation_RetainsRequestIdentity_AndNeedsExplicitReconciliation()
    {
        var state = TempTree.CreateSocketDirectory("ma2ag");
        var cancellationToken = TestContext.Current.CancellationToken;
        try
        {
            using var model = new Ma2aViewModel { StateDirectory = state };
            model.SelectedGroup = "Spaces / 授权";
            model.SelectedCommand = model.Commands.Single(command => command.Operation == "space_create");
            model.Fields.Single(field => field.Name == "name").Text = "gui-request-identity";
            model.Confirmed = true;

            await model.ExecuteCommand.ExecuteAsync(null).WaitAsync(cancellationToken);
            var request = model.RequestId;
            Assert.True(model.HasPending);
            Assert.Equal(32, request.Length);

            await model.RetryCommand.ExecuteAsync(null).WaitAsync(cancellationToken);
            Assert.True(model.HasPending);
            Assert.Equal(request, model.RequestId);
            model.SelectedCommand = model.Commands.Single(command => command.Operation == "space_list");
            Assert.True(model.CanExecuteSelected);
            await model.ExecuteCommand.ExecuteAsync(null).WaitAsync(cancellationToken);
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
}
