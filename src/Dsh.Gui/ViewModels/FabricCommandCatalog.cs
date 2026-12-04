using System.Text.Json;

namespace Dsh.Gui.ViewModels;

/** Native operator forms are derived from the pinned Fabric contract, including nested typed values. */
public static class FabricCommandCatalog
{
    private static readonly JsonElement Contract = Dsh.Fabric.FabricLocalContract.Contract;

    public static IReadOnlyList<FabricCommandDefinition> Commands { get; } = Contract.GetProperty("commands")
        .EnumerateObject().Where(command => command.Name is not ("snapshot_fetch" or "stream_open" or "service_attach" or "service_accept" or "graceful_shutdown"))
        .Select(command => new FabricCommandDefinition(command.Name, command.Value)).ToArray();

    public static JsonElement Resolve(JsonElement schema) => schema.TryGetProperty("ref", out var reference)
        ? Resolve(Contract.GetProperty("types").GetProperty(reference.GetString()!)) : schema;
}

public sealed record FabricCommandDefinition(string Operation, JsonElement Schema)
{
    public string Group => Operation switch
    {
        _ when Operation.StartsWith("space_", StringComparison.Ordinal) => "Spaces / 授权",
        _ when Operation.StartsWith("agent_", StringComparison.Ordinal) => "Agents / 任务",
        _ when Operation.StartsWith("process_", StringComparison.Ordinal) => "持久进程",
        _ when Operation.StartsWith("service_", StringComparison.Ordinal) => "资源暴露 / 托管服务",
        _ when Operation.Contains("relay", StringComparison.Ordinal) => "连接 / 中继",
        _ => "Runtime / Endpoint",
    };

    public string Label => Operation.Replace('_', ' ');
    public bool IsMutation => Schema.GetProperty("fields").TryGetProperty("request_id", out _);
    public bool RequiresConfirmation => IsMutation;
    public IReadOnlyList<FabricFieldViewModel> CreateFields() => Schema.GetProperty("fields").EnumerateObject()
        .Where(field => field.Name != "request_id")
        .Select(field => new FabricFieldViewModel(field.Name, field.Value)).ToArray();
}
