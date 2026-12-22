using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Safety;
using Dsh.Software.Catalog;
using Dsh.Software.Engine;
using Dsh.Software.Platform;

namespace Dsh.Software.Tools;

internal sealed record SoftwareToolStatusResponse(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("platformSupported")] bool PlatformSupported,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("matched")] int Matched,
    [property: JsonPropertyName("items")] IReadOnlyList<SoftwareSnapshotItem> Items);

internal sealed record SoftwareToolRunResponse(
    [property: JsonPropertyName("ran")] bool Ran,
    [property: JsonPropertyName("runId")] string? RunId,
    [property: JsonPropertyName("succeeded")] bool Succeeded,
    [property: JsonPropertyName("ok")] int Ok,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("failed")] int Failed,
    [property: JsonPropertyName("skipped")] IReadOnlyList<SoftwareSkippedItem> Skipped,
    [property: JsonPropertyName("logs")] IReadOnlyList<string>? Logs = null);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = false)]
[JsonSerializable(typeof(SoftwareToolStatusResponse))]
[JsonSerializable(typeof(SoftwareToolRunResponse))]
[JsonSerializable(typeof(SoftwarePlan))]
[JsonSerializable(typeof(SoftwareExplain))]
[JsonSerializable(typeof(SoftwareDoctor))]
internal partial class SoftwareToolJsonContext : JsonSerializerContext;

/** Exposes user-scope software discovery, planning, diagnostics, and safety-approved install/update/retry tools. */
public sealed class SoftwareTools(SoftwareService service) : IDisposable
{
    private const string ToolGroup = "software";
    private const string ToolGroupSummary = "Inspect and manage user-scope developer tools, runtimes, and packages cleanly.";

    private readonly List<IDisposable> _registrations = [];
    private Context? _registeredContext;
    private int _disposed;

    public IDisposable Register(Context context)
    {
        _registeredContext = context;
        var runtime = context.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
        _registrations.Add(runtime.Register(Define(
            "software_status",
            "Inspect software installation status, versions, and catalog items without modifying the machine.",
            """{"category":{"type":"string","description":"Optional category filter, e.g. base, toolchains, terminal."},"query":{"type":"string","description":"Optional substring filter against item id, label, or description."},"missingOnly":{"type":"boolean","description":"Return only items that are currently not installed."},"refreshLatest":{"type":"boolean","description":"Fetch upstream latest versions when online."}}""",
            [],
            StatusAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "software_plan",
            "Preview exact installation, update, or retry steps before requesting execution.",
            """{"operation":{"type":"string","enum":["install","update","retry"],"description":"Operation to plan (defaults to install)."},"items":{"type":"array","items":{"type":"string"},"description":"Catalog item or bundle ids."}}""",
            [],
            PlanAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "software_explain",
            "Inspect detection probe, install route, and plan for a single software catalog item.",
            """{"item":{"type":"string","description":"Catalog item id."}}""",
            ["item"],
            ExplainAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "software_doctor",
            "Inspect probed platform facts, PATH directories, state directory, and catalog validation warnings.",
            """{}""",
            [],
            DoctorAsync,
            readOnly: true)));
        _registrations.Add(runtime.Register(Define(
            "software_install",
            "Install requested catalog tools or bundles into user scope after user approval.",
            """{"items":{"type":"array","items":{"type":"string"},"description":"Catalog item or bundle ids to install."},"force":{"type":"boolean","description":"Reinstall even if already present."}}""",
            ["items"],
            (args, exec) => RunWithApprovalAsync("install", ReadItems(args), args.TryGetProperty("force", out var f) && f.ValueKind == JsonValueKind.True, exec),
            readOnly: false)));
        _registrations.Add(runtime.Register(Define(
            "software_update",
            "Update installed user-scope tools after user approval.",
            """{"items":{"type":"array","items":{"type":"string"},"description":"Optional catalog ids; omit to update all installed items."}}""",
            [],
            (args, exec) => RunWithApprovalAsync("update", ReadItems(args), force: false, exec),
            readOnly: false)));
        _registrations.Add(runtime.Register(Define(
            "software_retry",
            "Retry previously failed software steps after user approval.",
            """{}""",
            [],
            (_, exec) => RunWithApprovalAsync("retry", [], force: false, exec),
            readOnly: false)));
        return this;
    }

    private async Task<object?> StatusAsync(JsonElement arguments, ToolRunContext execution)
    {
        var category = ReadOptionalString(arguments, "category");
        var query = ReadOptionalString(arguments, "query");
        var missingOnly = arguments.TryGetProperty("missingOnly", out var m) && m.ValueKind == JsonValueKind.True;
        var refreshLatest = arguments.TryGetProperty("refreshLatest", out var r) && r.ValueKind == JsonValueKind.True;

        var snapshot = await service.QuerySnapshotAsync(refreshLatest, execution.Signal).ConfigureAwait(false);
        var filtered = snapshot.Items.Where(item =>
        {
            if (missingOnly && item.Status.Present)
                return false;
            if (category is not null && !string.Equals(item.Status.Category, category, StringComparison.OrdinalIgnoreCase))
                return false;
            if (query is not null &&
                !item.Status.Id.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Status.Label.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !(item.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return false;
            }
            return true;
        }).ToList();

        return JsonSerializer.SerializeToElement(
            new SoftwareToolStatusResponse(snapshot.Available, snapshot.PlatformSupported, snapshot.EngineVersion, snapshot.Items.Count, filtered.Count, filtered),
            SoftwareToolJsonContext.Default.SoftwareToolStatusResponse);
    }

    private async Task<object?> PlanAsync(JsonElement arguments, ToolRunContext execution)
    {
        var operation = ReadOptionalString(arguments, "operation") ?? "install";
        var items = ReadItems(arguments);
        var plan = await service.PlanAsync(operation, items, cancellationToken: execution.Signal, issuePlanId: false).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(plan, SoftwareToolJsonContext.Default.SoftwarePlan);
    }

    private async Task<object?> ExplainAsync(JsonElement arguments, ToolRunContext execution)
    {
        var itemId = arguments.GetProperty("item").GetString()!;
        var explain = await service.ExplainAsync(itemId, execution.Signal).ConfigureAwait(false);
        return JsonSerializer.SerializeToElement(explain, SoftwareToolJsonContext.Default.SoftwareExplain);
    }

    private Task<object?> DoctorAsync(JsonElement arguments, ToolRunContext execution)
    {
        _ = arguments;
        execution.Signal.ThrowIfCancellationRequested();
        var doctor = service.Doctor();
        return Task.FromResult<object?>(JsonSerializer.SerializeToElement(doctor, SoftwareToolJsonContext.Default.SoftwareDoctor));
    }

    private async Task<object?> RunWithApprovalAsync(
        string operation,
        IReadOnlyList<string> items,
        bool force,
        ToolRunContext execution)
    {
        var plan = await service.PlanAsync(operation, items, force, execution.Signal).ConfigureAwait(false);
        try
        {
            if (plan.Units.Count == 0)
            {
                return JsonSerializer.SerializeToElement(
                    new SoftwareToolRunResponse(false, null, true, 0, 0, 0, plan.Skipped),
                    SoftwareToolJsonContext.Default.SoftwareToolRunResponse);
            }

            var runId = Guid.NewGuid().ToString("N");
            await AuthorizePlannedStepsAsync(plan, runId, execution).ConfigureAwait(false);

            const int maxLogTail = 40;
            Queue<string> logs = new(maxLogTail);
            var logsGate = new Lock();
            var outcome = await service.RunPlanAsync(
                runId,
                plan,
                ev =>
                {
                    if (ev.Event == "line" && !string.IsNullOrWhiteSpace(ev.Line))
                    {
                        lock (logsGate)
                        {
                            if (logs.Count >= maxLogTail)
                                logs.Dequeue();
                            logs.Enqueue(ev.Line);
                        }
                    }
                },
                execution.Signal,
                execution,
                recordEvents: false).ConfigureAwait(false);

            IReadOnlyList<string> tailLogs;
            lock (logsGate)
                tailLogs = [.. logs];
            return JsonSerializer.SerializeToElement(
                new SoftwareToolRunResponse(true, runId, outcome.Succeeded, outcome.Ok, outcome.Total, outcome.Failed, plan.Skipped, tailLogs),
                SoftwareToolJsonContext.Default.SoftwareToolRunResponse);
        }
        finally
        {
            service.DiscardPlan(plan.PlanId);
        }
    }

    private async Task AuthorizePlannedStepsAsync(SoftwarePlan plan, string runId, ToolRunContext execution)
    {
        var safety = SafetyBoundary.Resolve(execution.Agent?.Ctx ?? _registeredContext);
        if (safety is null)
            return;

        var plannedContext = service.GetPlannedContext(plan.PlanId);
        var facts = plannedContext?.Facts ?? service.ProbeFacts();
        var effectivePath = plannedContext?.EffectivePath
            ?? service.BuildEffectivePath(CatalogLoader.Load(facts.ConfigDir, service.Options.CatalogOverlayPaths, facts.StateDir).Document, facts);
        var workDir = SoftwareExecutor.RunWorkingDirectory(facts, runId);
        string? cachedShellExe = null;

        HashSet<string> authorizedBinDirs = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> authorizedExes = new(StringComparer.OrdinalIgnoreCase);

        foreach (var unit in plan.Units)
        {
            foreach (var step in unit.Steps)
            {
                if (step.NativeApply is { Kind: NativeStepKind.FetchRelease } fetch)
                {
                    if (fetch.Params.TryGetValue("to", out var binDir) && authorizedBinDirs.Add(binDir))
                    {
                        await safety.AuthorizeFileAsync(
                            execution.PermissionNamespace,
                            execution,
                            binDir,
                            "write",
                            execution.Signal).ConfigureAwait(false);
                    }
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(step.Cmd))
                {
                    cachedShellExe ??= SoftwareShell.ResolveShellExecutable(facts.Os, effectivePath);
                    if (authorizedExes.Add(cachedShellExe))
                    {
                        await safety.AuthorizeProcessAsync(
                            execution.PermissionNamespace,
                            execution,
                            cachedShellExe,
                            workDir,
                            execution.Signal).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private static ToolDefinition Define(
        string name,
        string description,
        string properties,
        string[] required,
        Func<JsonElement, ToolRunContext, Task<object?>> execute,
        bool readOnly) => new()
    {
        Name = name,
        Description = description,
        Parameters = new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = System.Text.Json.Nodes.JsonNode.Parse(properties),
            ["required"] = new System.Text.Json.Nodes.JsonArray(required.Select(value => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(value)).ToArray()),
        },
        Output = new ToolOutputDefinition(new System.Text.Json.Nodes.JsonObject { ["type"] = "object" }, (_, value) => [new TextBlock(value.GetRawText())]),
        Disclosure = new ToolDisclosure(ToolGroup, ToolGroupSummary),
        IsConcurrencySafe = readOnly ? _ => true : null,
        MediatesFileAccess = !readOnly,
        Execute = execute,
    };

    private static IReadOnlyList<string> ReadItems(JsonElement arguments)
    {
        if (!arguments.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array)
            return [];
        return array.EnumerateArray()
            .Where(element => element.ValueKind == JsonValueKind.String)
            .Select(element => element.GetString()!)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
    }

    private static string? ReadOptionalString(JsonElement arguments, string property)
        => arguments.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        foreach (var reg in _registrations)
            reg.Dispose();
    }
}
