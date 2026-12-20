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

    private const long MaxPreflightFileBytes = 8 * 1024 * 1024;
    private const long MaxTotalPreflightBytes = 32 * 1024 * 1024;
    private const int DeletePreviewReadBytes = DiffCardMeta.MaxTotalDiffBytes;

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

    private sealed class PreflightState
    {
        public Dictionary<string, VirtualFileState> VirtualFiles { get; } = new(CanonicalFilePath.PathComparer);
        public long TotalBytes { get; set; }

        public void ReserveBytes(long bytes, string displayPath)
        {
            TotalBytes += bytes;
            if (TotalBytes > MaxTotalPreflightBytes)
                throw new HarnessException($"patch exceeds total preflight memory limit ({MaxTotalPreflightBytes} bytes) at: \"{displayPath}\"", "PATCH_TOO_LARGE");
        }
    }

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
                var oldText = change.Kind == "A" ? null : change.Before;
                var newText = change.Kind == "D" ? (change.Before is null ? null : "") : change.After;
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
        var state = new PreflightState();
        var planned = new List<PlannedOp>(hunks.Count);

        foreach (var hunk in hunks)
        {
            exec.Signal.ThrowIfCancellationRequested();
            planned.Add(await PlanHunkAsync(hunk, workdir, state, exec).ConfigureAwait(false));
        }
        return planned;
    }

    private static async Task<PlannedOp> PlanHunkAsync(
        PatchHunk hunk,
        string workdir,
        PreflightState state,
        ToolRunContext exec)
    {
        switch (hunk)
        {
            case PatchAddFile add:
            {
                var target = WorkspacePath.Resolve(exec, add.Path);
                var display = SearchFiles.DisplayPath(workdir, target);
                DemandNonSymlinkTarget(target, display);
                var exists = state.VirtualFiles.TryGetValue(target, out var staged) ? staged.Exists : File.Exists(target);
                if (exists)
                    throw new HarnessException($"file already exists: \"{display}\"", "PATCH_INVALID");
                state.ReserveBytes(Encoding.UTF8.GetByteCount(add.Contents), display);
                state.VirtualFiles[target] = new VirtualFileState(true, add.Contents);
                return new PlannedOp(PlannedOpKind.Add, target, display, null, null, null, add.Contents);
            }
            case PatchDeleteFile del:
            {
                var target = WorkspacePath.Resolve(exec, del.Path);
                var display = SearchFiles.DisplayPath(workdir, target);
                var preview = await ReadDeletePreviewAsync(target, display, state.VirtualFiles, exec).ConfigureAwait(false);
                state.ReserveBytes(Encoding.UTF8.GetByteCount(preview), display);
                state.VirtualFiles[target] = new VirtualFileState(false, null);
                return new PlannedOp(PlannedOpKind.Delete, target, display, null, null, preview, null);
            }
            case PatchUpdateFile update:
                return await PlanUpdateAsync(update, workdir, state, exec).ConfigureAwait(false);
            default:
                throw new HarnessException($"unsupported patch hunk: {hunk.GetType().Name}", "PATCH_INVALID");
        }
    }

    private static async Task<PlannedOp> PlanUpdateAsync(
        PatchUpdateFile update,
        string workdir,
        PreflightState state,
        ToolRunContext exec)
    {
        var source = WorkspacePath.Resolve(exec, update.Path);
        var displaySource = SearchFiles.DisplayPath(workdir, source);
        var before = await ReadVirtualOrDiskAsync(source, displaySource, state, exec).ConfigureAwait(false);
        var after = PatchApplier.Apply(before, update.Chunks, displaySource);
        state.ReserveBytes(Encoding.UTF8.GetByteCount(after), displaySource);
        if (update.MovePath is not { } moveRaw)
        {
            state.VirtualFiles[source] = new VirtualFileState(true, after);
            return new PlannedOp(PlannedOpKind.Update, source, displaySource, null, null, before, after);
        }

        var destination = WorkspacePath.Resolve(exec, moveRaw);
        var displayDest = SearchFiles.DisplayPath(workdir, destination);
        if (CanonicalFilePath.SameFile(source, destination))
            throw new HarnessException($"source and destination refer to the same file: {displayDest}", "FS_SAME_TARGET");
        DemandNonSymlinkTarget(destination, displayDest);
        state.VirtualFiles[source] = new VirtualFileState(false, null);
        state.VirtualFiles[destination] = new VirtualFileState(true, after);
        return new PlannedOp(PlannedOpKind.Update, destination, displayDest, source, displaySource, before, after);
    }

    private static async Task<ApplyPatchResultValue> CommitSequentialAsync(List<PlannedOp> planned, ToolRunContext exec)
    {
        var committed = new List<ApplyPatchFileSummary>(planned.Count);
        var remainingDiffBytes = DiffCardMeta.MaxTotalDiffBytes;
        for (var index = 0; index < planned.Count; index++)
        {
            exec.Signal.ThrowIfCancellationRequested();
            var op = planned[index];
            var remainingOps = planned.Count - index;
            var budget = remainingDiffBytes <= 0
                ? 0
                : Math.Min(remainingDiffBytes, Math.Max(DiffCardMeta.MinEntryBudgetBytes, remainingDiffBytes / remainingOps));
            try
            {
                var summary = await CommitSingleAsync(op, exec, budget).ConfigureAwait(false);
                remainingDiffBytes = Math.Max(0,
                    remainingDiffBytes - DiffCardMeta.EncodedJsonBytes(summary.Before) - DiffCardMeta.EncodedJsonBytes(summary.After));
                committed.Add(summary);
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

    private static async Task<ApplyPatchFileSummary> CommitSingleAsync(PlannedOp op, ToolRunContext exec, int diffBudgetBytes)
    {
        switch (op.Kind)
        {
            case PlannedOpKind.Add:
                await SettingsMutation.WriteTextAsync(op.TargetPath, null, op.After!, exec, FileMode.CreateNew, exec.Signal).ConfigureAwait(false);
                return new ApplyPatchFileSummary(
                    "A",
                    op.DisplayPath,
                    After: diffBudgetBytes > 0 ? DiffCardMeta.BoundText(op.After!, diffBudgetBytes) : null);
            case PlannedOpKind.Delete:
                await SettingsMutation.DeleteFileAsync(op.TargetPath, exec, exec.Signal).ConfigureAwait(false);
                return new ApplyPatchFileSummary(
                    "D",
                    op.DisplayPath,
                    Before: diffBudgetBytes > 0 ? DiffCardMeta.BoundText(op.Before ?? "", diffBudgetBytes) : null);
            case PlannedOpKind.Update when op.SourcePath is not null:
            {
                await SettingsMutation.MoveFileAsync(op.SourcePath, op.TargetPath, op.After!, exec, exec.Signal).ConfigureAwait(false);
                var (before, after) = DiffCardMeta.CompactAndBoundPair(op.Before, op.After, diffBudgetBytes);
                return new ApplyPatchFileSummary("M", op.DisplayPath, FromPath: op.DisplaySourcePath, Before: before, After: after);
            }
            default:
            {
                await SettingsMutation.WriteTextAsync(op.TargetPath, op.Before, op.After!, exec, FileMode.Create, exec.Signal).ConfigureAwait(false);
                var (before, after) = DiffCardMeta.CompactAndBoundPair(op.Before, op.After, diffBudgetBytes);
                return new ApplyPatchFileSummary("M", op.DisplayPath, Before: before, After: after);
            }
        }
    }

    private static async Task<string> ReadDeletePreviewAsync(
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
            return DiffCardMeta.BoundText(staged.Content ?? "", DiffCardMeta.MaxTotalDiffBytes);
        }
        if (Directory.Exists(path))
            throw new HarnessException($"path is a directory: \"{displayPath}\"", "FS_NOT_REGULAR_FILE");
        if (!File.Exists(path))
            throw new HarnessException($"file not found: \"{displayPath}\"", "FS_NOT_FOUND");

        await using var stream = await SafetyFileAccess.OpenReadAsync(path, exec, settings: new SettingsApproval()).ConfigureAwait(false);
        var encoding = new UTF8Encoding(false, false);
        if (stream.Length <= DeletePreviewReadBytes * 4L)
        {
            using var reader = new StreamReader(stream, encoding);
            var full = await reader.ReadToEndAsync(exec.Signal).ConfigureAwait(false);
            return DiffCardMeta.BoundText(full, DiffCardMeta.MaxTotalDiffBytes);
        }

        // Only read bounded head and tail chunks when planning deletion of huge files.
        var halfBytes = DeletePreviewReadBytes / 2;
        var headBuffer = new byte[halfBytes];
        var headRead = await ReadAtLeastAsync(stream, headBuffer, exec.Signal).ConfigureAwait(false);
        var tailRead = 0;
        var tailBuffer = new byte[halfBytes];
        if (stream.CanSeek)
        {
            var tailStart = Math.Max(headRead, stream.Length - halfBytes);
            var toRead = (int)Math.Min(halfBytes, stream.Length - tailStart);
            stream.Seek(tailStart, SeekOrigin.Begin);
            tailRead = await ReadAtLeastAsync(stream, tailBuffer.AsMemory(0, toRead), exec.Signal).ConfigureAwait(false);
        }
        var headText = encoding.GetString(headBuffer, 0, headRead);
        var tailText = tailRead > 0 ? encoding.GetString(tailBuffer, 0, tailRead) : "";
        var omittedBytes = Math.Max(1L, stream.Length - headRead - tailRead);
        var preview = $"{headText}\n[... {omittedBytes} bytes / chars truncated ...]\n{tailText}";
        return DiffCardMeta.BoundText(preview, DiffCardMeta.MaxTotalDiffBytes);
    }

    private static async Task<int> ReadAtLeastAsync(Stream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer[total..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static async Task<string> ReadVirtualOrDiskAsync(
        string path,
        string displayPath,
        PreflightState state,
        ToolRunContext exec)
    {
        if (SettingsMutation.IsSymlink(path))
            throw new HarnessException($"refusing to patch symlink: {displayPath}", "PATCH_SYMLINK_SOURCE");
        if (state.VirtualFiles.TryGetValue(path, out var staged))
        {
            if (!staged.Exists)
                throw new HarnessException($"file not found: \"{displayPath}\"", "FS_NOT_FOUND");
            return staged.Content ?? "";
        }
        if (Directory.Exists(path))
            throw new HarnessException($"path is a directory: \"{displayPath}\"", "FS_NOT_REGULAR_FILE");
        if (!File.Exists(path))
            throw new HarnessException($"file not found: \"{displayPath}\"", "FS_NOT_FOUND");
        var length = new FileInfo(path).Length;
        if (length > MaxPreflightFileBytes)
            throw new HarnessException($"file exceeds maximum preflight size ({MaxPreflightFileBytes} bytes): \"{displayPath}\"", "PATCH_TOO_LARGE");
        state.ReserveBytes(length, displayPath);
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
