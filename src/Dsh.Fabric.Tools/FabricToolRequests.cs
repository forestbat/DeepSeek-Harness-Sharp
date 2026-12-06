using System.Text.Json.Nodes;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Tools;

public static class FabricToolRequests
{
    private static readonly Dictionary<string, FabricServiceOperations.Operation> Builders = FabricServiceOperations.All
        .Where(operation => operation.ToolName is not null).ToDictionary(operation => operation.ToolName!, StringComparer.Ordinal);

    public static readonly string[] Operations = [.. Builders.Keys];

    public static JsonObject Prepare(string operation, JsonObject arguments)
    {
        if (!Builders.TryGetValue(operation, out var definition))
            throw new ArgumentException("Unknown native Fabric service operation.", nameof(operation));
        return new JsonObject { ["service"] = definition.Family, ["body"] = definition.BuildToolRequest(arguments) };
    }
}
