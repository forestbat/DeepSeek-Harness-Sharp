using Dsh.RemoteHost;
using Dsh.Software;
using StreamJsonRpc;
using StreamJsonRpc.Protocol;

namespace Dsh.Host;

/**
 * Serves software management RPC requests using the active plugin-owned SoftwareService.
 * Host RPC calls require HostShareAccessRequest.OwnerRequired, so the host executes runs as the local owner without agent ToolRunContext prompts.
 */
internal sealed class HarnessRemoteSoftwareBackend(Func<SoftwareService?> resolveService) : IRemoteSoftwareBackend
{
    private SoftwareService RequireService()
        => resolveService() ?? throw new LocalRpcException("Software management plugin (@deepseek-ai/dsh-software) is disabled.")
        {
            ErrorCode = (int)JsonRpcErrorCode.MethodNotFound,
        };

    public async Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken)
    {
        var snapshot = await RequireService().QuerySnapshotAsync(refreshLatest, cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareSnapshot(
            snapshot.Available,
            snapshot.PlatformSupported,
            snapshot.EngineVersion,
            [.. snapshot.Items.Select(MapItem)]);
    }

    public async Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken)
        => MapPlan(await RequireService().PlanAsync(operation, items, cancellationToken: cancellationToken).ConfigureAwait(false));

    public async Task<RemoteSoftwareRunResult> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force,
        Action<RemoteSoftwareEvent>? onEvent,
        string? planId = null,
        CancellationToken cancellationToken = default)
    {
        var summary = await RequireService().RunAsync(
            runId,
            operation,
            items,
            force,
            onEvent is null ? null : ev => onEvent(MapEvent(runId, ev)),
            planId,
            cancellationToken,
            recordEvents: false).ConfigureAwait(false);
        return new RemoteSoftwareRunResult(runId, summary.Succeeded, summary.Ok, summary.Total, summary.Failed);
    }

    public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken)
        => Task.FromResult(RequireService().CancelRun(runId));

    public async Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken)
    {
        var explain = await RequireService().ExplainAsync(itemId, cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareExplain(
            MapItem(new SoftwareSnapshotItem(explain.Item, explain.Desc, [], explain.IsRecommended)),
            explain.Desc,
            explain.Detect?.Cmd,
            explain.Detect?.Exit,
            explain.Detect?.Output,
            explain.Plan is { } plan ? MapPlan(plan) : null);
    }

    private static RemoteSoftwareItem MapItem(SoftwareSnapshotItem item)
    {
        var s = item.Status;
        return new RemoteSoftwareItem(
            s.Id,
            s.Kind,
            s.Category,
            s.Label,
            s.Present,
            s.Version,
            s.Ownership,
            s.Path,
            s.Via,
            s.Scope,
            s.Latest,
            s.Reason,
            s.LastError,
            item.Description,
            item.Bundles,
            item.IsRecommended,
            s.IsOutdated);
    }

    private static RemoteSoftwarePlan MapPlan(SoftwarePlan plan)
        => new(
            [.. plan.Units.Select(unit => new RemoteSoftwarePlanUnit(
                unit.Id,
                unit.Kind,
                unit.Action,
                unit.Via,
                unit.Scope,
                [.. unit.Steps.Select(step => new RemoteSoftwarePlanStep(step.Label, step.Cmd))],
                unit.Deps,
                unit.Reason,
                unit.EntryKey,
                unit.RouteId))],
            [.. plan.Skipped.Select(skip => new RemoteSoftwareSkippedItem(skip.Id, skip.Reason))],
            plan.PlanId,
            plan.LowSpace is { Count: > 0 } low ? [.. low.Select(item => new RemoteSoftwareLowSpace(item.Dir, item.FreeBytes))] : null);

    private static RemoteSoftwareEvent MapEvent(string runId, SoftwareRunEvent ev)
        => new(
            runId,
            ev.Event,
            ev.Index,
            ev.Id,
            ev.Action,
            ev.Via,
            ev.Scope,
            ev.Line,
            ev.Outcome,
            ev.Version,
            ev.Error,
            ev.Needs,
            ev.Seconds,
            ev.Message,
            ev.Code,
            ev.Ok,
            ev.Total);
}
