using Dsh.Core;

namespace Dsh.Fabric.Tools;

/** Unifies Fabric endpoint/agent target formatting and task id resolution across tools and execution handles. */
internal static class FabricTaskMapping
{
    public const string LocalEndpointAlias = "local";

    public static string BuildTargetId(string? endpointId, string agentName)
    {
        var endpoint = string.IsNullOrWhiteSpace(endpointId) ? LocalEndpointAlias : endpointId;
        return $"{FabricAgentExecutionBackend.TargetPrefix}{endpoint}:{agentName}";
    }

    public static string? NormalizeTaskId(string? taskId)
        => string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();

    public static string? ResolveDispatchTaskId(AgentDispatchRequest request)
        => NormalizeTaskId(request.SessionId?.Value);
}
