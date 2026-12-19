using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/** T9 (I11): 服务器诊断与内部校验, 按来源分开。 */
internal static class LspDiagnosticsTool
{
    public const string Name = "diagnostics";

    private const int DefaultLimit = 200;

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return diagnostics for one file, or for several files / a directory in batch mode: server-published problems and internal validation issues, filtered by severity and code. "
                + "Pass path for one file, paths for a list, or a directory as path to scan its source files; batch responses page with limit/cursor. "
                + "ready=false means the server is still loading, so an empty list is not an answer: pass wait_ms to wait for it. "
                + "document.version is the file version the diagnostics belong to; pendingProjects is the project count for progress titles that name one.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["paths"] = LspToolSupport.StringArrayParameter("Several files to diagnose in one call; relative paths resolve against root."),
                    ["line"] = LspToolSupport.LineParameter("1-based first line; omit for the whole file."),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                    ["end_character"] = LspToolSupport.CharacterParameter(),
                    ["wait_ms"] = LspToolSupport.NumberParameter("Wait up to this many milliseconds for the server to finish loading before answering."),
                    ["min_severity"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("error", "warning", "information", "hint"),
                        ["description"] = "Lowest severity to return; defaults to hint.",
                    },
                    ["codes"] = LspToolSupport.StringArrayParameter("Only return these diagnostic codes."),
                    ["limit"] = LspToolSupport.NumberParameter($"Page size in batch mode (default {DefaultLimit})."),
                    ["cursor"] = LspToolSupport.CursorParameter(),
                }),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var root = call.Root(args);
        var requested = LspToolSupport.Strings(args, "paths");
        if (requested.Count == 0 && LspJson.String(args, "path") is null)
            throw new ArgumentException("path or paths is required");
        var single = requested.Count == 0 ? call.Resolve(args, "path") : null;
        var (workspace, _) = session.Resolve(args, call);
        var waitMs = Math.Max(0, LspToolSupport.Int(args, "wait_ms", 0));
        if (single is not null && !Directory.Exists(single))
            return await DiagnoseFileAsync(workspace, single, args, waitMs, call).ConfigureAwait(false);
        IReadOnlyList<string> files = requested.Count > 0
            ? [.. requested.Order(StringComparer.Ordinal).Select(entry => LspToolCall.ResolveUnder(root, entry))]
            : LspLanguageDiscovery.SourceFiles(single!);
        return await BatchAsync(workspace, files, args, root, waitMs, call).ConfigureAwait(false);
    }

    /** 目录、paths 批量: 每个文件各一份结果(带 document.version 与 ready/pending), 外层分页。 */
    private static async Task<object?> BatchAsync(
        LspWorkspace workspace,
        IReadOnlyList<string> files,
        JsonElement args,
        string root,
        int waitMs,
        LspToolCall call)
    {
        var limit = Math.Max(1, LspToolSupport.Int(args, "limit", DefaultLimit));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var (page, more) = LspToolSupport.Page(files, limit, cursor);
        var deadline = Environment.TickCount64 + waitMs;
        var documents = new JsonArray();
        string? pending = null;
        int? pendingProjects = null;
        foreach (var file in page)
        {
            var document = await DiagnoseFileAsync(workspace, file, args, waitMs, call, deadline).ConfigureAwait(false);
            documents.Add(document);
            if (pending is null && document["pending"] is JsonValue detail && detail.TryGetValue<string>(out var text))
                pending = text;
            if (pendingProjects is null && document["pendingProjects"] is JsonValue count && count.TryGetValue<int>(out var value))
                pendingProjects = value;
        }

        var failure = files.Count == 0 ? "no source files under the requested path" : null;
        return new JsonObject
        {
            ["root"] = root,
            ["ready"] = pending is null,
            ["pending"] = pending,
            ["pendingProjects"] = pendingProjects,
            ["metadata"] = LspToolSupport.Metadata("lsp+validation", pending, truncated: more, failure: failure),
            ["total"] = files.Count,
            ["more"] = more,
            ["next"] = more ? cursor + page.Count : null,
            ["documents"] = documents,
        };
    }

    private static async Task<JsonObject> DiagnoseFileAsync(
        LspWorkspace workspace,
        string path,
        JsonElement args,
        int waitMs,
        LspToolCall call,
        long? sharedDeadline = null)
    {
        // 先起会话并拿到快照: 冷启动时还没有 progress 可等, 先等就会立刻返回 ready=false。
        var snapshot = await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false);
        var deadline = sharedDeadline ?? Environment.TickCount64 + waitMs;
        while (waitMs > 0 && Environment.TickCount64 < deadline)
        {
            await workspace.WaitForPendingAsync(path, LspToolSupport.Remaining(deadline), call.Signal).ConfigureAwait(false);
            // 等过之后再取一次快照: 服务器加载完成后诊断结果会变。
            snapshot = await workspace.RefreshSnapshotAsync(path, call.Signal).ConfigureAwait(false);
            // 刚打开文件时 progress 可能还没到; 刷新快照这一轮往返之后已能看到 pending, 继续等余下的预算。
            if (workspace.PendingWork(path) is null)
                break;
        }
        var pending = workspace.PendingWork(path);
        var server = await workspace.GetDiagnosticsAsync(path, call.Signal).ConfigureAwait(false);
        var window = LspToolSupport.Window(args, snapshot.Document);
        var maxSeverity = Severity(LspJson.String(args, "min_severity"));
        var codes = LspToolSupport.Strings(args, "codes");
        var diagnostics = server
            .Where(diagnostic => InWindow(diagnostic, window) && Keep(diagnostic, maxSeverity, codes))
            .ToArray();
        var validation = snapshot.Validation.Issues
            .Where(issue => window is not { } range || issue.Range is { } issueRange && range.Overlaps(issueRange))
            .ToArray();
        var empty = diagnostics.Length == 0 && validation.Length == 0;
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["ready"] = pending is null,
            ["pending"] = pending,
            ["pendingProjects"] = workspace.PendingProjects(path),
            // 加载完的空诊断是完整答案(partial=false); 仍在加载时才是 pending, 两种状态不混在一起。
            ["metadata"] = pending is null
                ? LspToolSupport.Metadata("lsp+validation", partial: false, missing: empty ? "no diagnostics reported for this range" : null)
                : LspToolSupport.Metadata("lsp+validation", pending, truncated: false),
            ["source"] = new JsonObject
            {
                ["server"] = diagnostics.Length,
                ["validation"] = validation.Length,
            },
            ["diagnostics"] = new JsonArray(diagnostics.Select(diagnostic => (JsonNode?)Diagnostic(diagnostic)).ToArray()),
            ["validation"] = new JsonArray(validation.Select(issue => (JsonNode?)new JsonObject
            {
                ["code"] = issue.Code,
                ["message"] = issue.Message,
                ["range"] = issue.Range is { } range ? LspToolSupport.Range(range) : null,
            }).ToArray()),
        };
    }

    private static bool InWindow(LspDiagnostic diagnostic, LspRange? window)
        => window is not { } range || range.Overlaps(diagnostic.Range);

    private static bool Keep(LspDiagnostic diagnostic, int maxSeverity, HashSet<string> codes)
        => (int)diagnostic.Severity <= maxSeverity
            && (codes.Count == 0 || diagnostic.Code is { } code && codes.Contains(code));

    /** LSP 的 severity 是 1=Error..4=Hint; 入参给最不严重的下限。 */
    private static int Severity(string? name) => name switch
    {
        "error" => 1,
        "warning" => 2,
        "information" => 3,
        _ => 4,
    };

    internal static JsonObject Diagnostic(LspDiagnostic diagnostic)
        => new()
        {
            ["range"] = LspToolSupport.Range(diagnostic.Range),
            ["severity"] = (int)diagnostic.Severity,
            ["severityName"] = diagnostic.Severity.ToString().ToLowerInvariant(),
            ["code"] = diagnostic.Code,
            ["source"] = diagnostic.Source,
            ["message"] = diagnostic.Message,
            ["codeDescription"] = diagnostic.CodeDescription,
            ["tags"] = diagnostic.Tags.Count == 0
                ? null
                : new JsonArray(diagnostic.Tags.Select(tag => (JsonNode?)tag).ToArray()),
            ["relatedInformation"] = diagnostic.RelatedInformation is { Count: > 0 } related
                ? new JsonArray(related.Select(item => (JsonNode?)new JsonObject
                {
                    ["message"] = item.Message,
                    ["uri"] = item.Location.Uri,
                    ["range"] = LspToolSupport.Range(item.Location.Range),
                }).ToArray())
                : null,
        };
}
