using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Compaction;

public sealed record CompactionSummaryErrorPayload(
    Session Session,
    IReadOnlyList<long> SourceEventSeqs,
    Exception Error,
    CancellationToken Signal);

public sealed record CompactionSummaryErrorNotification(CompactionSummaryErrorPayload Payload) : INotification
{
    public static string EventName => "compaction/summary-error";
}

public static class SummaryErrorAction
{
    public sealed record Retry;
}

/** Selects and logs permanent image omissions across current session surface events. */
public static class ImageOffload
{
    public static bool OffloadOldestImages(Session session, IReadOnlyList<long> sourceEventSeqs, int count)
    {
        if (count <= 0)
            return false;

        var targets = new List<ImageOffloadTarget>();
        foreach (var seq in sourceEventSeqs)
        {
            if (count == 0)
                break;
            var sessionEvent = session.EventAt(seq);
            if (sessionEvent is null || sessionEvent.Type is not (SessionEventTypes.UserMessage or SessionEventTypes.ToolResult))
                continue;
            var message = session.DeriveEventMessage(sessionEvent);
            if (message is null)
                continue;

            var imageIndexes = new List<int>();
            var imageIndex = 0;
            foreach (var image in OffloadedImages.EnumerateImages(message.Content))
            {
                if (count == 0)
                    break;
                if (!image.Offloaded)
                {
                    imageIndexes.Add(imageIndex);
                    count -= 1;
                }
                imageIndex += 1;
            }
            if (imageIndexes.Count > 0)
                targets.Add(new ImageOffloadTarget(seq, imageIndexes));
        }

        if (targets.Count == 0)
            return false;
        session.Append(new ImageOffloadPayload(targets));
        return true;
    }
}

/** Handles `IMAGE_OFFLOAD_REQUIRED` errors on agent requests and compaction summaries by appending `image/offload` and retrying. */
public sealed class CompactionImageOffload : Service, IDisposable
{
    public const string ServiceName = "compactionImageOffload";

    private readonly Func<bool>[] _listeners;

    public CompactionImageOffload(Context ctx) : base(ctx, ServiceName)
    {
        _listeners =
        [
            ctx.OnWaterfall<AgentRequestErrorNotification>(static (notification, next) =>
            {
                var payload = notification.Payload;
                if (payload.Failure.Code != LlmFailureCodes.ImageOffloadRequired
                    || payload.Failure.OffloadImages is not { } offloadCount
                    || offloadCount <= 0
                    || payload.Signal.IsCancellationRequested)
                {
                    return next();
                }
                if (!ImageOffload.OffloadOldestImages(payload.Agent.Session, payload.Agent.Session.SurfaceManager.Nodes, offloadCount))
                    return next();
                return new ValueTask<object?>(new RequestErrorAction.Retry());
            }, new EventOptions { Global = true }),
            ctx.OnWaterfall<CompactionSummaryErrorNotification>(static (notification, next) =>
            {
                var payload = notification.Payload;
                if (payload.Error is not LlmException { Failure: { Code: LlmFailureCodes.ImageOffloadRequired, OffloadImages: > 0 } failure }
                    || payload.Signal.IsCancellationRequested)
                {
                    return next();
                }
                if (!ImageOffload.OffloadOldestImages(payload.Session, payload.SourceEventSeqs, failure.OffloadImages!.Value))
                    return next();
                return new ValueTask<object?>(new SummaryErrorAction.Retry());
            }, new EventOptions { Global = true }),
        ];
    }

    public static CompactionImageOffload Register(Context ctx) => new(ctx);

    public void Dispose()
    {
        foreach (var unsubscribe in _listeners)
            unsubscribe();
    }
}
