using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T9 (I11): 服务器诊断与内部校验, 按来源分开。 */
internal static class LspDiagnosticsTool
{
    public const string Name = "diagnostics";

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return diagnostics for one file: server-published problems and internal validation issues, filtered by severity and code. "
                + "ready=false means the server is still loading, so an empty list is not an answer: pass wait_ms to wait for it. "
                + "document.version is the file version the diagnostics belong to.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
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
                },
                "path"),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        var (workspace, _) = session.Resolve(args, call);
        // 先起会话并拿到快照: 冷启动时还没有 progress 可等, 先等就会立刻返回 ready=false。
        var snapshot = await workspace.GetSnapshotAsync(path, null, call.Signal).ConfigureAwait(false);
        var waitMs = Math.Max(0, LspToolSupport.Int(args, "wait_ms", 0));
        var deadline = Environment.TickCount64 + waitMs;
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
