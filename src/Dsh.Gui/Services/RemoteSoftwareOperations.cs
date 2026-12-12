using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Gui.Services;

/** Shared UI helper for streaming remote software runs with throttled status updates. */
public static class RemoteSoftwareOperations
{
    private const long LineStatusIntervalMs = 120;

    public static async Task<RemoteSoftwareRunResult> RunWithProgressAsync(
        IWorkspaceSoftware software,
        string runId,
        string operation,
        IReadOnlyList<string> items,
        Action<string> postStatus,
        Action<string>? appendLog = null,
        bool force = false,
        string? planId = null,
        CancellationToken cancellationToken = default)
    {
        long lastLineTick = 0;
        return await software.RunAsync(
            runId,
            operation,
            items,
            force: force,
            onEvent: ev =>
            {
                var line = FormatEventLine(ev);
                if (string.IsNullOrWhiteSpace(line))
                    return;

                appendLog?.Invoke(line);
                if (ev.Event == "line")
                {
                    var now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref lastLineTick) < LineStatusIntervalMs)
                        return;
                    Interlocked.Exchange(ref lastLineTick, now);
                }
                postStatus(line);
            },
            planId: planId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public static string? FormatEventLine(RemoteSoftwareEvent ev) => ev.Event switch
    {
        "unit_start" => $"==> {ev.Action ?? "run"} {ev.Id} ({ev.Via ?? "-"}, {ev.Scope ?? "-"})",
        "line" => ev.Line,
        "unit_done" => $"<== {ev.Id}: {ev.Outcome} ({ev.Version ?? ev.Error ?? "done"})",
        "error" => $"ERROR [{ev.Code}]: {ev.Message}",
        "summary" => $"Finished: {ev.Ok}/{ev.Total} ok",
        _ => ev.Message ?? ev.Line,
    };
}
