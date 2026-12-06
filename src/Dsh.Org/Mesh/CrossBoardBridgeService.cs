using System.Text;
using Dsh.Board;
using Dsh.Core;
using Dsh.Federation.Core;
using Dsh.Runtime;

namespace Dsh.Org.Mesh;

public enum BridgeEndpointKind
{
    SwarmBoard,
    CollaborationRoom,
}

public sealed record BridgeEndpoint(BridgeEndpointKind Kind, string Id);

public sealed record BridgeRoute(
    string RouteId,
    BridgeEndpoint Source,
    BridgeEndpoint Target,
    HybridEncryptionPublicKey? TargetEncryptionKey = null,
    int MaxSummaryChars = 350);

public sealed record ProjectedSummaryEnvelope(
    string RouteId,
    string SourceKind,
    string SourceId,
    string PlainSummary,
    string? EncryptedPayloadJson = null);

/** Translates and projects M:N entropy-reduced summaries across SwarmBoard and CollaborationRoom instances, sealing cross-node projections with HybridPqCrypto when targeting remote nodes. */
public sealed class CrossBoardBridgeService(Context ctx, HybridEncryptionKeyPair? localEncryptionKey = null)
{
    private readonly Lock _gate = new();
    private readonly List<BridgeRoute> _routes = [];
    private readonly Dictionary<string, long> _watermarks = new(StringComparer.Ordinal);

    public BridgeRoute AddRoute(
        BridgeEndpoint source,
        BridgeEndpoint target,
        HybridEncryptionPublicKey? targetEncryptionKey = null,
        int maxSummaryChars = 350)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var route = new BridgeRoute($"route-{Guid.NewGuid():N}", source, target, targetEncryptionKey, maxSummaryChars);
        lock (_gate)
            _routes.Add(route);
        return route;
    }

    public async Task<IReadOnlyList<ProjectedSummaryEnvelope>> SyncAllAsync(
        IAgent? boardAgent = null,
        MessagePrincipal? roomPrincipal = null,
        CancellationToken cancellationToken = default)
    {
        List<BridgeRoute> routes;
        lock (_gate)
            routes = [.. _routes];

        var results = new List<ProjectedSummaryEnvelope>();
        foreach (var route in routes)
        {
            var projected = await SyncRouteAsync(route, boardAgent, roomPrincipal, cancellationToken).ConfigureAwait(false);
            results.AddRange(projected);
        }
        return results;
    }

    public async Task<IReadOnlyList<ProjectedSummaryEnvelope>> SyncRouteAsync(
        BridgeRoute route,
        IAgent? boardAgent = null,
        MessagePrincipal? roomPrincipal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(route);
        long sinceSeq;
        lock (_gate)
            sinceSeq = _watermarks.GetValueOrDefault(route.RouteId);

        var rawMessages = ReadSourceMessages(route.Source, sinceSeq, boardAgent);
        if (rawMessages.Count == 0)
            return [];

        var maxSeq = sinceSeq;
        var batchLines = new List<string>();
        foreach (var item in rawMessages)
        {
            if (item.Body.StartsWith("[Bridge:", StringComparison.Ordinal))
                continue;
            batchLines.Add($"{item.Sender}: {item.Body}");
            if (item.Seq > maxSeq)
                maxSeq = item.Seq;
        }
        if (batchLines.Count == 0)
        {
            lock (_gate)
                _watermarks[route.RouteId] = maxSeq;
            return [];
        }

        var digest = ContextCurator.DigestOutput(route.Source.Id, string.Join("\n", batchLines), maxSummaryChars: route.MaxSummaryChars);
        var projectedText = $"[Bridge:{route.Source.Kind}:{route.Source.Id}] {digest.Summary}";
        string? encryptedJson = null;
        if (route.TargetEncryptionKey is not null)
        {
            encryptedJson = HybridPqCrypto.EncryptToCompactJson(
                route.TargetEncryptionKey,
                Encoding.UTF8.GetBytes(projectedText),
                Encoding.UTF8.GetBytes(route.RouteId));
        }

        await WriteTargetAsync(route.Target, route.RouteId, maxSeq, projectedText, boardAgent, roomPrincipal, cancellationToken).ConfigureAwait(false);
        lock (_gate)
            _watermarks[route.RouteId] = maxSeq;

        return [new ProjectedSummaryEnvelope(route.RouteId, route.Source.Kind.ToString(), route.Source.Id, projectedText, encryptedJson)];
    }

    public async Task<string> IngestEncryptedProjectionAsync(
        ProjectedSummaryEnvelope envelope,
        BridgeEndpoint target,
        IAgent? boardAgent = null,
        MessagePrincipal? roomPrincipal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(target);

        var summaryText = envelope.PlainSummary;
        if (!string.IsNullOrWhiteSpace(envelope.EncryptedPayloadJson))
        {
            if (localEncryptionKey is null)
                throw new InvalidOperationException("Cannot decrypt cross-board projection without local hybrid encryption keypair.");
            var plainBytes = HybridPqCrypto.DecryptFromCompactJson(
                localEncryptionKey,
                envelope.EncryptedPayloadJson,
                Encoding.UTF8.GetBytes(envelope.RouteId));
            summaryText = Encoding.UTF8.GetString(plainBytes);
        }

        await WriteTargetAsync(target, envelope.RouteId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), summaryText, boardAgent, roomPrincipal, cancellationToken).ConfigureAwait(false);
        return summaryText;
    }

    private List<(long Seq, string Sender, string Body)> ReadSourceMessages(BridgeEndpoint source, long sinceSeq, IAgent? boardAgent)
    {
        var items = new List<(long Seq, string Sender, string Body)>();
        if (source.Kind == BridgeEndpointKind.SwarmBoard)
        {
            var board = ctx.Get<SwarmBoard>(SwarmBoard.ServiceName, false);
            if (board is null || boardAgent is null)
                return items;
            var page = board.Read(boardAgent, sinceSeq, SwarmBoard.DefaultReadLimit, source.Id);
            foreach (var message in page.Messages)
                items.Add((message.Seq, message.From.Value, message.Body));
            return items;
        }

        var rooms = ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false);
        if (rooms is null)
            return items;
        foreach (var message in rooms.ReadMessages(RoomId.Create(source.Id), sinceSeq))
            items.Add((message.Seq, message.SenderDisplayName, message.Body));
        return items;
    }

    private async Task WriteTargetAsync(
        BridgeEndpoint target,
        string routeId,
        long seq,
        string body,
        IAgent? boardAgent,
        MessagePrincipal? roomPrincipal,
        CancellationToken cancellationToken)
    {
        if (target.Kind == BridgeEndpointKind.SwarmBoard)
        {
            var board = ctx.Get<SwarmBoard>(SwarmBoard.ServiceName, false);
            if (board is null || boardAgent is null)
                return;
            board.Post(boardAgent, "ALL", BoardMessageKind.Info, body, null, $"bridge:{routeId}:{seq}", target.Id);
            return;
        }

        var rooms = ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false);
        if (rooms is null)
            return;
        var sender = roomPrincipal ?? new MessagePrincipal(PrincipalKind.System, "cross-board-bridge", "CrossBoardBridge");
        await rooms.PostMessageAsync(RoomId.Create(target.Id), sender, body, cancellationToken: cancellationToken).ConfigureAwait(false);
    }
}
