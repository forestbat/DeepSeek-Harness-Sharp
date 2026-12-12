using Dsh.RemoteHost;
using Dsh.Software;
using Dsh.Software.Catalog;

namespace Dsh.Host;

internal sealed class HarnessRemoteSoftwareBackend(SoftwareService service) : IRemoteSoftwareBackend
{
    public async Task<RemoteSoftwareEnsureResult> EnsureAsync(bool installIfMissing, Action<string>? progress, CancellationToken cancellationToken)
    {
        var version = await service.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareEnsureResult(Available: true, PlatformSupported: true, Version: version);
    }

    public async Task<RemoteSoftwareSnapshot> StatusAsync(bool refreshLatest, CancellationToken cancellationToken)
    {
        var snapshot = await service.QuerySnapshotAsync(refreshLatest, cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareSnapshot(
            snapshot.Available,
            snapshot.PlatformSupported,
            snapshot.EngineVersion,
            [.. snapshot.Items.Select(MapItem)]);
    }

    public async Task<RemoteSoftwarePlan> PlanAsync(string operation, IReadOnlyList<string> items, CancellationToken cancellationToken)
        => MapPlan(await service.PlanAsync(operation, items, cancellationToken: cancellationToken).ConfigureAwait(false));

    public async Task<RemoteSoftwareRunResult> RunAsync(
        string runId,
        string operation,
        IReadOnlyList<string> items,
        bool force,
        Action<RemoteSoftwareEvent>? onEvent,
        string? planId = null,
        CancellationToken cancellationToken = default)
    {
        var summary = await service.RunAsync(
            runId,
            operation,
            items,
            force,
            onEvent is null ? null : ev => onEvent(MapEvent(runId, ev)),
            planId,
            cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareRunResult(runId, summary.Succeeded, summary.Ok, summary.Total, summary.Failed, 0);
    }

    public Task<bool> CancelAsync(string runId, CancellationToken cancellationToken)
        => Task.FromResult(service.CancelRun(runId));

    public async Task<RemoteSoftwareExplain> ExplainAsync(string itemId, CancellationToken cancellationToken)
    {
        var explain = await service.ExplainAsync(itemId, cancellationToken).ConfigureAwait(false);
        return new RemoteSoftwareExplain(
            MapItem(new SoftwareSnapshotItem(explain.Item, explain.Desc, [], SoftwareCatalogRegistry.IsRecommended(explain.Item.Id))),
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
            item.IsRecommended);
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
            plan.NeedsSudo,
            plan.PlanId);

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
