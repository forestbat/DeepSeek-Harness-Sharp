namespace Dsh.Ma2a.Integration;

internal static class CrossMachineScenarios
{
    public static async Task RunAsync(string stateDirectory, string targetEndpointId, CancellationToken cancellationToken)
    {
        ValidateLocalState(stateDirectory);
        var client = new Ma2aClient(stateDirectory);
        var endpoint = NativeRuntimePair.Payload(await client.CallAsync(NativeRuntimePair.Command("endpoint_info"), cancellationToken));
        NativeRuntimePair.Check(endpoint.GetProperty("endpoint_id").GetString() != targetEndpointId, "The target must be a different Runtime Endpoint.");
        await EchoAsync(client, targetEndpointId, cancellationToken);
        await NativeRuntimePair.PassedAsync("Cross-machine native Echo scenario passed.");
    }

    private static void ValidateLocalState(string stateDirectory)
    {
        NativeRuntimePair.Check(Path.IsPathFullyQualified(stateDirectory) && Directory.Exists(stateDirectory), "An existing absolute local Runtime state directory is required.");
        var directory = new DirectoryInfo(Path.GetFullPath(stateDirectory));
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, ".git")) && !Directory.Exists(Path.Combine(directory.FullName, ".git")))
            directory = directory.Parent;
        NativeRuntimePair.Check(directory is not null, "Cross-machine acceptance state must stay inside a Git repository.");
    }

    private static async Task EchoAsync(Ma2aClient client, string target, CancellationToken cancellationToken)
    {
        const string content = "cross-machine-native-echo";
        var command = NativeRuntimePair.Mutation("echo_call");
        command["target_endpoint_id"] = target;
        command["payload"] = content;
        var response = NativeRuntimePair.Payload(await client.CallAsync(command, cancellationToken));
        NativeRuntimePair.Check(response.GetProperty("target_endpoint_id").GetString() == target && response.GetProperty("payload").GetString() == content,
            "Remote Echo must authenticate the exact target and preserve the payload.");
        await NativeRuntimePair.PassedAsync("Cross-machine native Echo authenticated the configured target.");
    }
}
