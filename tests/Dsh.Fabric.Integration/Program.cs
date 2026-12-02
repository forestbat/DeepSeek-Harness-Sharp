using Dsh.Fabric.Integration;
using Dsh.Fabric.Runtime;

if (args is ["fabric", ..])
    return await FabricRuntimeCli.RunAsync(args[1..]);

if (args is ["--example-agent", ..])
{
    using var agentCts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; agentCts.Cancel(); };
    return await ExampleWorkers.RunAgentAsync(args[1..], agentCts.Token);
}

if (args is ["--example-service", ..])
{
    using var serviceCts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; serviceCts.Cancel(); };
    return await ExampleWorkers.RunServiceAsync(args[1..], serviceCts.Token);
}

if (args.Length is 6 or 8 && args[0] is "--cross-state" or "--cross-full" && args[2] == "--target-file" && args[4] == "--root")
{
    try
    {
        using var target = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(args[3]));
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        var platform = args.Length == 8 && args[6] == "--platform" ? args[7] : "linux";
        var endpoint = target.RootElement.GetProperty("result").GetProperty("payload").GetProperty("endpoint_id").GetString()!;
        await CrossMachineScenarios.RunAsync(args[1], endpoint, args[5], cancellation.Token, platform);
        if (args[0] == "--cross-full")
        {
            var fixture = target.RootElement.GetProperty("acceptance");
            await CrossMachineServiceScenarios.RunAsync(new Dsh.Fabric.FabricClient(args[1]), endpoint,
                fixture.GetProperty("agent").GetString()!, fixture.GetProperty("service").GetString()!,
                fixture.GetProperty("proxyPort").GetUInt16(), cancellation.Token);
        }
        return 0;
    }
    catch (Exception error)
    {
        await Console.Error.WriteLineAsync($"FAIL {error.GetType().Name}: {error.Message}");
        return 1;
    }
}

string binary;
string stateRoot;
var ephemeralRoot = false;
if (args.Length == 4 && args[0] == "--fabric" && args[2] == "--state-root")
{
    binary = args[1];
    stateRoot = args[3];
}
else if (args.Length == 0)
{
    var processPath = Environment.ProcessPath
        ?? throw new InvalidOperationException("Unable to locate Dsh.Fabric.Integration executable.");
    binary = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase)
        ? typeof(NativeRuntimePair).Assembly.Location
        : processPath;
    stateRoot = NativeRuntimePair.FindDefaultStateRoot();
    ephemeralRoot = true;
}
else
{
    await Console.Error.WriteLineAsync("Usage: Dsh.Fabric.Integration [--fabric <absolute-binary> --state-root <repo-local-directory>]");
    return 2;
}

try
{
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
    await using var pair = await NativeRuntimePair.StartAsync(binary, stateRoot, cancellation.Token);
    await ControlScenarios.InitializeAsync(pair, cancellation.Token);
    await ServicesScenarios.RunAsync(pair, cancellation.Token);
    await GuiScenarios.RunAsync(pair, cancellation.Token);
    await ToolScenarios.RunAsync(pair, cancellation.Token);
    await ControlScenarios.RevokeAndRestartAsync(pair, cancellation.Token);
    await NativeRuntimePair.PassedAsync("All native Fabric Runtime scenarios passed.");
    return 0;
}
catch (Exception error)
{
    await Console.Error.WriteLineAsync($"FAIL {error.GetType().Name}: {error.Message}");
    return 1;
}
finally
{
    if (ephemeralRoot && Directory.Exists(stateRoot))
        try { Directory.Delete(stateRoot, recursive: true); } catch { }
}
