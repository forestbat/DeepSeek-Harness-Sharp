using Dsh.Core;

namespace Dsh.A2A;

/** Normalizes A2A context identifiers consistently across tools and execution handles. */
internal static class A2aContextMapping
{
    public static string? NormalizeContextId(string? contextId)
        => string.IsNullOrWhiteSpace(contextId) ? null : contextId.Trim();

    public static string? ResolveDispatchContextId(AgentDispatchRequest request)
        => NormalizeContextId(request.SessionId?.Value) ?? NormalizeContextId(request.AgentId?.Value);

    public static string? PreferReturnedContextId(string? taskContextId, string? fallbackContextId)
        => NormalizeContextId(taskContextId) ?? NormalizeContextId(fallbackContextId);
}
