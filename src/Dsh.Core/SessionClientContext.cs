using System.Runtime.CompilerServices;

namespace Dsh.Core;

/** Associates a live session with the logical client kind that sent its active turn. */
public static class SessionClientContext
{
    private static readonly ConditionalWeakTable<Session, string> Clients = new();

    public static void SetClient(Session session, string? clientKind)
    {
        if (string.IsNullOrWhiteSpace(clientKind))
            return;
        Clients.AddOrUpdate(session, clientKind.Trim());
    }

    public static string? TryGetClient(Session session)
        => Clients.TryGetValue(session, out var clientKind) ? clientKind : null;
}
