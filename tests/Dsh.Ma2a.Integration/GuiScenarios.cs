using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;

namespace Dsh.Ma2a.Integration;

internal static class GuiScenarios
{
    private static readonly TimeSpan Arrival = TimeSpan.FromSeconds(10);
    private const string StaleMarker = "acceptance-stale-projection";
    private const int InvitationLifetimeMilliseconds = 300_000;

    public static async Task RunAsync(NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        using var session = HeadlessUnitTestSession.StartNew(typeof(Ma2aGuiAppBuilder), AvaloniaTestIsolationLevel.PerTest);
        await session.Dispatch(async () =>
        {
            await RunConsoleAsync(pair, cancellationToken);
            return true;
        }, cancellationToken).ContinueWith(static task => task.GetAwaiter().GetResult(),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
        await pair.Caller.CallAsync(NativeRuntimePair.Command("status"), cancellationToken);
        await pair.Target.CallAsync(NativeRuntimePair.Command("status"), cancellationToken);
        await NativeRuntimePair.PassedAsync("Disposing real GUI views leaves both task-owned MA2A Runtimes running.");
    }

    private static async Task RunConsoleAsync(NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        using var caller = new Ma2aViewModel { StateDirectory = pair.CallerStateDirectory, Executable = pair.BinaryPath };
        using var target = new Ma2aViewModel { StateDirectory = pair.TargetStateDirectory, Executable = pair.BinaryPath };
        using var canceled = cancellationToken.Register(() => { caller.Dispose(); target.Dispose(); });
        var view = new Ma2aView { DataContext = caller };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await caller.ConnectCommand.ExecuteAsync(null);
            await target.ConnectCommand.ExecuteAsync(null);
            NativeRuntimePair.Check(caller.Connected && caller.Endpoint == pair.CallerId, "The GUI must attach to the real caller identity.");
            NativeRuntimePair.Check(target.Connected && target.Endpoint == pair.TargetId, "The operator GUI must attach to the real target identity.");
            NativeRuntimePair.Check(Labels(caller.Snapshot).Contains($"space id: {pair.SpaceId}"), "The caller GUI must show its signed Space membership.");
            await InspectManagementAsync(target, pair, cancellationToken);
            await NativeRuntimePair.PassedAsync("Real MA2A GUI attaches, renders Endpoint/Space snapshots, members, and grants.");
            await SameRevisionTelemetryAsync(caller, pair, cancellationToken);
            await MutateManagementAsync(target, pair, cancellationToken);
            await RestartAsync(caller, pair, cancellationToken);
            await StopAndStartAsync(caller, pair, cancellationToken);
            await GuiManagementScenarios.RunAsync(caller, target, pair, cancellationToken);
        }
        finally { window.Close(); }
    }

    private static async Task InspectManagementAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        SelectManagement(model, "space_details_fetch");
        model.Fields.Single(field => field.Name == "space_id").Text = pair.SpaceId;
        await model.ExecuteCommand.ExecuteAsync(null);
        cancellationToken.ThrowIfCancellationRequested();
        var members = Labels(model.Result);
        NativeRuntimePair.Check(members.Contains($"endpoint id: {pair.CallerId}"), "Space details in the GUI must include the actual enrolled caller.");
        NativeRuntimePair.Check(members.Contains("files read: True"), "The GUI must render the signed Files read grant independently of connectivity.");
        NativeRuntimePair.Check(!model.HasPending, "Read-only GUI inspection must not create an indeterminate mutation.");
    }

    private static async Task MutateManagementAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        var before = NativeRuntimePair.Payload(await pair.Target.CallAsync(NativeRuntimePair.Command("space_list"), cancellationToken)).GetArrayLength();
        var name = $"gui-space-{Guid.NewGuid():N}";
        SelectManagement(model, "space_create");
        model.Fields.Single(field => field.Name == "name").Text = name;
        model.Confirmed = true;
        await model.ExecuteCommand.ExecuteAsync(null).WaitAsync(cancellationToken);
        NativeRuntimePair.Check(!model.HasPending && Labels(model.Result).Contains("type: space_created"), "GUI Space creation must receive its actual success result.");
        var spaces = NativeRuntimePair.Payload(await pair.Target.CallAsync(NativeRuntimePair.Command("space_list"), cancellationToken));
        NativeRuntimePair.Check(spaces.GetArrayLength() == before + 1 && spaces.EnumerateArray().Count(space => space.GetProperty("name").GetString() == name) == 1,
            "GUI Space creation must add exactly one uniquely named Space to the real Runtime.");
        await GrantAsync(model, pair, cancellationToken);
        await InviteAsync(model, pair, cancellationToken);
        await NativeRuntimePair.PassedAsync("GUI mutation commands create exactly one Space, preserve all eight signed grants, and write a private invitation without displaying its contents.");
    }

    private static async Task SameRevisionTelemetryAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        await pair.SyncAsync(cancellationToken);
        await model.RefreshCommand.ExecuteAsync(null);
        var stableSpaces = model.Snapshot.Single(node => node.Label == "spaces");
        var displayedBefore = Labels(model.Snapshot.Single(node => node.Label == "control rounds").Children);
        var before = await pair.Caller.GetSnapshotAsync(cancellationToken);
        var revision = before.GetProperty("revision").GetUInt64();
        var boot = before.GetProperty("runtime_boot_id").GetString();
        NativeRuntimePair.Check(model.Connected && model.Snapshot.Any(node => node.Label == $"revision: {revision}"),
            "The baseline GUI projection must already match the actual durable revision before the no-op synchronization.");
        var roundsBefore = NativeRuntimePair.Payload(before).GetProperty("control_rounds").GetRawText();
        await pair.SyncAsync(cancellationToken);
        var after = await pair.Caller.GetSnapshotAsync(cancellationToken);
        NativeRuntimePair.Check(after.GetProperty("revision").GetUInt64() == revision && after.GetProperty("runtime_boot_id").GetString() == boot,
            "The no-op control round must keep the actual Runtime revision and boot unchanged for this telemetry regression.");
        var roundsAfter = NativeRuntimePair.Payload(after).GetProperty("control_rounds");
        NativeRuntimePair.Check(roundsAfter.GetRawText() != roundsBefore, "The real no-op synchronization must append a diagnostic control round without a durable state change.");
        await model.RefreshCommand.ExecuteAsync(null);
        await UntilAsync(() => !Labels(model.Snapshot.Single(node => node.Label == "control rounds").Children).SequenceEqual(displayedBefore),
            "GUI refresh must replace changed telemetry even when the real Runtime revision and boot remain identical.", cancellationToken);
        var expectedRound = Labels(Ma2aResultNode.ChildrenOf(roundsAfter.EnumerateArray().Last()));
        NativeRuntimePair.Check(model.Snapshot.Single(node => node.Label == "control rounds").Children.Any(round => Labels(round.Children).SequenceEqual(expectedRound)),
            "The GUI must render the actual newly observed control-round timestamp, peer count and outcome.");
        NativeRuntimePair.Check(ReferenceEquals(stableSpaces, model.Snapshot.Single(node => node.Label == "spaces")),
            "Refreshing control-round telemetry must retain the unchanged Space branch.");
        var final = NativeRuntimePair.Payload(await pair.Caller.CallAsync(NativeRuntimePair.Command("snapshot_stamp"), cancellationToken));
        NativeRuntimePair.Check(final.GetProperty("revision").GetUInt64() == revision && final.GetProperty("runtime_boot_id").GetString() == boot,
            "The GUI telemetry regression must remain within one unchanged durable revision and Runtime boot through its final assertion.");
        var stampBytes = Encoding.UTF8.GetByteCount(final.GetRawText());
        var snapshotBytes = Encoding.UTF8.GetByteCount(NativeRuntimePair.Payload(after).GetRawText());
        NativeRuntimePair.Check(stampBytes < snapshotBytes, "An unchanged revision must be cheaper to check than fetching its full state.");
        await NativeRuntimePair.PassedAsync($"Unchanged revision payload is {stampBytes} bytes versus {snapshotBytes} bytes for the full projection.");
        await NativeRuntimePair.PassedAsync("GUI refresh consumes real control-round telemetry changes while Runtime revision and boot stay identical.");
    }

    private static async Task GrantAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        SelectManagement(model, "space_grant");
        model.Fields.Single(field => field.Name == "space_id").Text = pair.SpaceId;
        model.Fields.Single(field => field.Name == "peer_endpoint_id").Text = pair.CallerId;
        var capabilities = model.Fields.Where(field => field.IsBoolean).ToArray();
        NativeRuntimePair.Check(capabilities.Length == 8, "The native GUI grant form must expose every signed service capability.");
        foreach (var field in capabilities) field.Checked = true;
        model.Confirmed = true;
        await model.ExecuteCommand.ExecuteAsync(null).WaitAsync(cancellationToken);
        var result = Labels(model.Result);
        NativeRuntimePair.Check(!model.HasPending && result.Contains("type: space_granted"), "GUI grant replacement must receive its signed success result.");
        foreach (var capability in capabilities)
            NativeRuntimePair.Check(result.Contains($"{capability.Label}: True"), "GUI grant replacement must preserve all eight enabled capabilities.");
    }

    private static async Task InviteAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        var path = Path.Combine(pair.Root, "gui-private-invitation");
        SelectManagement(model, "space_invite");
        model.Fields.Single(field => field.Name == "space_id").Text = pair.SpaceId;
        model.Fields.Single(field => field.Name == "ttl_ms").Number = InvitationLifetimeMilliseconds;
        model.Fields.Single(field => field.Name == "output_path").Text = path;
        model.Confirmed = true;
        await model.ExecuteCommand.ExecuteAsync(null).WaitAsync(cancellationToken);
        NativeRuntimePair.Check(!model.HasPending && Labels(model.Result).Contains("type: space_invitation_created"), "GUI invitation creation must receive its success result without the ticket contents.");
        NativeRuntimePair.Check(File.Exists(path) && new FileInfo(path).Length > 0, "GUI invitation creation must write the actual ticket to the task-owned private path.");
    }

    private static async Task RestartAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        var before = await pair.Caller.GetSnapshotAsync(cancellationToken);
        var boot = before.GetProperty("runtime_boot_id").GetString();
        model.Snapshot.Add(new Ma2aResultNode(StaleMarker, []));
        model.LifecycleConfirmed = true;
        await model.LifecycleCommand.ExecuteAsync("restart").WaitAsync(cancellationToken);
        await model.RefreshCommand.ExecuteAsync(null);
        await UntilAsync(() => model.Connected && !model.Snapshot.Any(node => node.Label == StaleMarker), "A Runtime boot change must invalidate and replace the GUI projection.", cancellationToken);
        var after = await pair.Caller.GetSnapshotAsync(cancellationToken);
        NativeRuntimePair.Check(after.GetProperty("runtime_boot_id").GetString() != boot, "The tested GUI refresh must span an actual Runtime restart.");
        NativeRuntimePair.Check(model.Endpoint == pair.CallerId, "GUI resynchronization must retain the persistent Endpoint identity.");
        NativeRuntimePair.Check(Labels(model.Snapshot).Contains($"space id: {pair.SpaceId}"), "GUI resynchronization must restore complete Space membership.");
        await NativeRuntimePair.PassedAsync("GUI lifecycle restart resynchronizes the real Runtime and retains the persistent Endpoint identity.");
    }

    private static async Task StopAndStartAsync(Ma2aViewModel model, NativeRuntimePair pair, CancellationToken cancellationToken)
    {
        model.LifecycleConfirmed = true;
        await model.LifecycleCommand.ExecuteAsync("stop").WaitAsync(cancellationToken);
        NativeRuntimePair.Check(!model.Connected && model.Snapshot.Count == 0, "GUI lifecycle stop must detach and invalidate the Runtime projection.");
        try
        {
            await pair.Caller.CallAsync(NativeRuntimePair.Command("status"), cancellationToken);
            throw new InvalidOperationException("GUI lifecycle stop left its task-owned Runtime available.");
        }
        catch (Exception error) when (error is SocketException || error is IOException and not Ma2aProtocolException
            || error is OperationCanceledException && !cancellationToken.IsCancellationRequested) { }
        model.LifecycleConfirmed = true;
        await model.LifecycleCommand.ExecuteAsync("start").WaitAsync(cancellationToken);
        NativeRuntimePair.Check(model.Connected && model.Endpoint == pair.CallerId, "GUI lifecycle start must reconnect to the same persistent Endpoint identity.");
        await pair.Caller.CallAsync(NativeRuntimePair.Command("status"), cancellationToken);
        await NativeRuntimePair.PassedAsync("GUI lifecycle stop proves Runtime absence; explicit start restores the same Endpoint and a live native connection.");
    }

    internal static void SelectManagement(Ma2aViewModel model, string operation)
    {
        var command = Ma2aCommandCatalog.Commands.Single(command => command.Operation == operation);
        model.SelectedGroup = command.Group;
        model.SelectedCommand = command;
    }

    internal static void AddArgument(Ma2aFieldViewModel field, string value)
    {
        field.AddItemCommand.Execute(null);
        field.Items[^1].Text = value;
    }

    internal static IReadOnlyList<string> Labels(IEnumerable<Ma2aResultNode> nodes)
        => nodes.SelectMany(node => new[] { node.Label }.Concat(Labels(node.Children))).ToArray();

    internal static async Task UntilAsync(Func<bool> condition, string failure, CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            NativeRuntimePair.Check(elapsed.Elapsed < Arrival, failure);
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }
}

public static class Ma2aGuiAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<Dsh.Gui.App>()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).UseSkia();
}
