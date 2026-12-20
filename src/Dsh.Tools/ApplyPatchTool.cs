using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Safety;

namespace Dsh.Tools;

public sealed record ApplyPatchFileSummary(
    string Kind,
    string Path,
    string? FromPath = null,
    string? Before = null,
    string? After = null);

public sealed record ApplyPatchResultValue(
    IReadOnlyList<ApplyPatchFileSummary> Committed,
    string? StoppedAt = null,
    string? StoppedReason = null,
    IReadOnlyList<string>? Skipped = null);

/** Applies multi-file Codex-format patches after whole-patch read-only preflight validation. */
public static class ApplyPatchTool
{
    public const string ToolName = "apply_patch";

    private const string SectionText = """
        Use apply_patch to add, update, move, or delete text files in one structured patch wrapped in `*** Begin Patch` and `*** End Patch`.
        Always validate exact file content first via read, avoid speculative hunks, and keep each patch atomic and minimal.
        """;

    private enum PlannedOpKind
    {
        Add,
        Delete,
        Update,
    }

    private sealed record PlannedOp(
        PlannedOpKind Kind,
        string TargetPath,
        string DisplayPath,
        string? SourcePath,
        string? DisplaySourcePath,
        string? Before,
        string? After);

    private sealed record VirtualFileState(bool Exists, string? Content);

    public static IDisposable Register(Context ctx)
    {
        var tools = ctx.Get<ToolRuntime>(ToolRuntime.ServiceName)!;
        var systemPrompt = ctx.Get<SystemPrompt>(SystemPrompt.ServiceName)!;
        var section = systemPrompt.Section(PromptSection.Literal($"tool:{ToolName}", SectionText));
        var registration = tools.Register(new ToolDefinition
        {
            Name = ToolName,
            MediatesFileAccess = true,
            Description = "Apply a structured patch (`*** Begin Patch` ... `*** End Patch`) supporting Add File, Update File (with optional Move to), and Delete File.",
            Parameters = ToolSchemas.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["input"] = ToolSchemas.StringParam(
                        "Patch text beginning with '*** Begin Patch' and ending with '*** End Patch'."),
                },
                "input"),
            Output = new ToolOutputDefinition(
                ToolSchemas.Parse("""
                    {
                      "type": "object",
                      "additionalProperties": false,
                      "required": ["committed"],
                      "properties": {
                        "committed": {
                          "type": "array",
                          "items": {
                            "type": "object",
                            "additionalProperties": false,
                            "required": ["kind", "path"],
                            "properties": {
                              "kind": { "type": "string" },
                              "path": { "type": "string" },
                              "fromPath": { "type": "string" },
                              "before": { "type": "string" },
                              "after": { "type": "string" }
                            }
                          }
                        },
                        "stoppedAt": { "type": "string" },
                        "stoppedReason": { "type": "string" },
                        "skipped": { "type": "array", "items": { "type": "string" } }
                      }
                    }
                    """),
                static (_, value) =>
                {
                    var result = DshJson.Deserialize<ApplyPatchResultValue>(value)
                                     ?? throw new JsonException("apply_patch result value is malformed");
                    return [new TextBlock(FormatResult(result))];
                },
                static (_, value) => PresentDiffMeta(value)),
            Execute = Execute,
            WriteTargets = ExtractWriteTargets,
        });
        return new CompositeDisposable(section, registration);
    }

    internal static IReadOnlyList<string> ExtractWriteTargets(JsonElement args, ToolRunContext exec)
    {
        if (args.ValueKind != JsonValueKind.Object
            || !args.TryGetProperty("input", out var inputElement)
            || inputElement.ValueKind != JsonValueKind.String)
        {
            return [];
        }
        var input = inputElement.GetString();
        if (string.IsNullOrWhiteSpace(input))
            return [];
        try
        {
            var hunks = PatchParser.Parse(input);
            var targets = new List<string>(hunks.Count);
            var seen = new HashSet<string>(CanonicalFilePath.PathComparer);
            foreach (var hunk in hunks)
            {
                var path = WorkspacePath.Resolve(exec, hunk.Path);
                if (seen.Add(path))
                    targets.Add(path);
                if (hunk is PatchUpdateFile { MovePath: { } movePath })
                {
                    var destination = WorkspacePath.Resolve(exec, movePath);
                    if (seen.Add(destination))
                        targets.Add(destination);
                }
            }
            return targets;
        }
        catch (HarnessException)
        {
            return [];
        }
    }

    internal static string FormatResult(ApplyPatchResultValue result)
    {
        var builder = new StringBuilder();
        builder.AppendLine(result.StoppedAt is null
            ? "Success. Updated the following files:"
            : "Partial success. Committed before stopping:");
        foreach (var item in result.Committed)
        {
            if (item.FromPath is { } fromPath)
                builder.AppendLine($"{item.Kind} {fromPath} -> {item.Path}");
            else
                builder.AppendLine($"{item.Kind} {item.Path}");
        }
        if (result.StoppedAt is { } stoppedAt)
        {
            builder.AppendLine($"Stopped at {stoppedAt}: {result.StoppedReason}");
            if (result.Skipped is { Count: > 0 } skipped)
                builder.AppendLine($"Skipped: {string.Join(", ", skipped)}");
        }
        return builder.ToString().TrimEnd();
    }

    internal static JsonElement PresentDiffMeta(JsonElement value)
    {
        var result = DshJson.Deserialize<ApplyPatchResultValue>(value)
                         ?? throw new JsonException("apply_patch result value is malformed");
        var entries = new List<DiffCardEntry>(result.Committed.Count);
        var locations = new List<string>(result.Committed.Count);
        foreach (var change in result.Committed)
        {
            locations.Add(change.Path);
            if (change.FromPath is { } fromPath)
                locations.Add(fromPath);
            if (change.Kind is "A" or "M" or "D")
            {
                var oldText = change.Kind == "A" ? null : (change.Before ?? "");
                var newText = change.Kind == "D" ? "" : (change.After ?? "");
                entries.Add(new DiffCardEntry(change.Path, oldText, newText));
            }
        }
        var title = result.Committed.Count == 1
            ? $"apply_patch {result.Committed[0].Path}"
            : $"apply_patch ({result.Committed.Count} files)";
        return DiffCardMeta.Present(title, entries, locations);
    }

    private static async Task<object?> Execute(JsonElement args, ToolRunContext exec)
    {
        var input = args.GetProperty("input").GetString();
        var hunks = PatchParser.Parse(input);
        exec.Signal.ThrowIfCancellationRequested();

        var workdir = exec.Agent?.Session.WorkingDirectory ?? Environment.CurrentDirectory;
        var planned = await PreflightAsync(hunks, workdir, exec).ConfigureAwait(false);
        return await CommitSequentialAsync(planned, exec).ConfigureAwait(false);
    }

    private static async Task<List<PlannedOp>> PreflightAsync(
        IReadOnlyList<PatchHunk> hunks,
        string workdir,
        ToolRunContext exec)
    {
        var virtualFiles = new Dictionary<string, VirtualFileState>(CanonicalFilePath.PathComparer);
        var planned = new List<PlannedOp>(hunks.Count);

        foreach (var hunk in hunks)
        {
            exec.Signal.ThrowIfCancellationRequested();
            planned.Add(await PlanHunkAsync(hunk, workdir, virtualFiles, exec).ConfigureAwait(false));
        }
        return planned;
    }

    private static async Task<PlannedOp> PlanHunkAsync(
        PatchHunk hunk,
        string workdir,
        Dictionary<string, VirtualFileState> virtualFiles,
        ToolRunContext exec)
    {
        switch (hunk)
        {
            case PatchAddFile add:
            {
                var target = WorkspacePath.Resolve(exec, add.Path);
                var display = SearchFiles.DisplayPath(workdir, target);
                DemandNonSymlinkTarget(target, display);
                var exists = virtualFiles.TryGetValue(target, out var staged) ? staged.Exists : File.Exists(target);
                if (exists)
                    throw new HarnessException($"file already exists: \"{display}\"", "PATCH_INVALID");
                virtualFiles[target] = new VirtualFileState(true, add.Contents);
                return new PlannedOp(PlannedOpKind.Add, target, display, null, null, null, add.Contents);
            }
            case PatchDeleteFile del:
            {
                var target = WorkspacePath.Resolve(exec, del.Path);
                var display = SearchFiles.DisplayPath(workdir, target);
                var before = await ReadVirtualOrDiskAsync(target, display, virtualFiles, exec).ConfigureAwait(false);
                virtualFiles[target] = new VirtualFileState(false, null);
                return new PlannedOp(PlannedOpKind.Delete, target, display, null, null, before, null);
            }
            case PatchUpdateFile update:
                return await PlanUpdateAsync(update, workdir, virtualFiles, exec).ConfigureAwait(false);
            default:
                throw new HarnessException($"unsupported patch hunk: {hunk.GetType().Name}", "PATCH_INVALID");
        }
    }

    private static async Task<PlannedOp> PlanUpdateAsync(
        PatchUpdateFile update,
        string workdir,
        Dictionary<string, VirtualFileState> virtualFiles,
        ToolRunContext exec)
    {
        var source = WorkspacePath.Resolve(exec, update.Path);
        var displaySource = SearchFiles.DisplayPath(workdir, source);
        var before = await ReadVirtualOrDiskAsync(source, displaySource, virtualFiles, exec).ConfigureAwait(false);
        var after = PatchApplier.Apply(before, update.Chunks, displaySource);
        if (update.MovePath is not { } moveRaw)
        {
            virtualFiles[source] = new VirtualFileState(true, after);
            return new PlannedOp(PlannedOpKind.Update, source, displaySource, null, null, before, after);
        }

        var destination = WorkspacePath.Resolve(exec, moveRaw);
        var displayDest = SearchFiles.DisplayPath(workdir, destination);
        if (CanonicalFilePath.SameFile(source, destination))
            throw new HarnessException($"source and destination refer to the same file: {displayDest}", "FS_SAME_TARGET");
        DemandNonSymlinkTarget(destination, displayDest);
        virtualFiles[source] = new VirtualFileState(false, null);
        virtualFiles[destination] = new VirtualFileState(true, after);
        return new PlannedOp(PlannedOpKind.Update, destination, displayDest, source, displaySource, before, after);
    }

    private static async Task<ApplyPatchResultValue> CommitSequentialAsync(List<PlannedOp> planned, ToolRunContext exec)
    {
        var committed = new List<ApplyPatchFileSummary>(planned.Count);
        for (var index = 0; index < planned.Count; index++)
        {
            exec.Signal.ThrowIfCancellationRequested();
            var op = planned[index];
            try
            {
                committed.Add(await CommitSingleAsync(op, exec).ConfigureAwait(false));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (committed.Count == 0)
                    throw;
                var skipped = planned.Skip(index + 1).Select(item => item.DisplayPath).ToList();
                return new ApplyPatchResultValue(committed, op.DisplayPath, error.Message, skipped);
            }
        }
        return new ApplyPatchResultValue(committed);
    }

    private static async Task<ApplyPatchFileSummary> CommitSingleAsync(PlannedOp op, ToolRunContext exec)
    {
        switch (op.Kind)
        {
            case PlannedOpKind.Add:
                await SettingsMutation.WriteTextAsync(op.TargetPath, null, op.After!, exec, FileMode.CreateNew, exec.Signal).ConfigureAwait(false);
                return new ApplyPatchFileSummary("A", op.DisplayPath, After: DiffCardMeta.BoundText(op.After!, DiffCardMeta.MaxTotalDiffChars));
            case PlannedOpKind.Delete:
                await SettingsMutation.DeleteFileAsync(op.TargetPath, exec, exec.Signal).ConfigureAwait(false);
                return new ApplyPatchFileSummary("D", op.DisplayPath, Before: DiffCardMeta.BoundText(op.Before ?? "", DiffCardMeta.MaxTotalDiffChars));
            case PlannedOpKind.Update when op.SourcePath is not null:
            {
                await SettingsMutation.MoveFileAsync(op.SourcePath, op.TargetPath, op.After!, exec, exec.Signal).ConfigureAwait(false);
                var (before, after) = DiffCardMeta.CompactAndBoundPair(op.Before, op.After, DiffCardMeta.MaxTotalDiffChars);
                return new ApplyPatchFileSummary("M", op.DisplayPath, FromPath: op.DisplaySourcePath, Before: before, After: after);
            }
            default:
            {
                await SettingsMutation.WriteTextAsync(op.TargetPath, op.Before, op.After!, exec, FileMode.Create, exec.Signal).ConfigureAwait(false);
                var (before, after) = DiffCardMeta.CompactAndBoundPair(op.Before, op.After, DiffCardMeta.MaxTotalDiffChars);
                return new ApplyPatchFileSummary("M", op.DisplayPath, Before: before, After: after);
            }
        }
    }

    private static async Task<string> ReadVirtualOrDiskAsync(
        string path,
        string displayPath,
        Dictionary<string, VirtualFileState> virtualFiles,
        ToolRunContext exec)
    {
        if (SettingsMutation.IsSymlink(path))
            throw new HarnessException($"refusing to patch symlink: {displayPath}", "PATCH_SYMLINK_SOURCE");
        if (virtualFiles.TryGetValue(path, out var staged))
        {
            if (!staged.Exists)
                throw new HarnessException($"file not found: \"{displayPath}\"", "FS_NOT_FOUND");
            return staged.Content ?? "";
        }
        if (Directory.Exists(path))
            throw new HarnessException($"path is a directory: \"{displayPath}\"", "FS_NOT_REGULAR_FILE");
        if (!File.Exists(path))
            throw new HarnessException($"file not found: \"{displayPath}\"", "FS_NOT_FOUND");
        return await SafetyFileAccess.ReadTextAsync(path, exec, settings: new SettingsApproval()).ConfigureAwait(false);
    }

    private static void DemandNonSymlinkTarget(string path, string displayPath)
    {
        if (SettingsMutation.IsSymlink(path))
            throw new HarnessException($"refusing to write symlink target: {displayPath}", "PATCH_SYMLINK_SOURCE");
        if (Directory.Exists(path))
            throw new HarnessException($"path is a directory: \"{displayPath}\"", "FS_NOT_REGULAR_FILE");
    }
}
