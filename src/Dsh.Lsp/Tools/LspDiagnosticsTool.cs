using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T9 (I11): 服务器诊断与内部校验, 按来源分开。 */
internal static class LspDiagnosticsTool
{
    public const string Name = "lsp_diagnostics";

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return diagnostics for one file: server-published problems and internal validation issues, filtered by severity and code.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter("1-based first line; omit for the whole file."),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                    ["end_character"] = LspToolSupport.CharacterParameter(),
                    ["min_severity"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("error", "warning", "information", "hint"),
                        ["description"] = "Lowest severity to return; defaults to hint.",
                    },
                    ["codes"] = LspToolSupport.StringArrayParameter("Only return these diagnostic codes."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.GraphGroup,
                "Return diagnostics for one file."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var pending = workspace.PendingWork(path);
        var server = await workspace.GetDiagnosticsAsync(path, exec.Signal).ConfigureAwait(false);
        var window = Window(args);
        var maxSeverity = Severity(LspJson.String(args, "min_severity"));
        var codes = LspToolSupport.Strings(args, "codes");
        var diagnostics = server
            .Where(diagnostic => InWindow(diagnostic, window) && Keep(diagnostic, maxSeverity, codes))
            .ToArray();
        var validation = snapshot.Validation.Issues
            .Where(issue => window is not { } range || issue.Range is { } issueRange && range.Overlaps(issueRange))
            .ToArray();
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                "lsp+validation",
                pending is not null,
                pending ?? (diagnostics.Length == 0 && validation.Length == 0 ? "no diagnostics reported for this range" : null)),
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

    private static LspRange? Window(JsonElement args)
    {
        if (!args.TryGetProperty("line", out _) && !args.TryGetProperty("end_line", out _))
            return null;
        var start = LspToolSupport.Position(args);
        return new LspRange(
            start,
            new LspPosition(
                Math.Max(0, (LspJson.Int32(args, "end_line") ?? start.Line + 1) - 1),
                Math.Max(0, (LspJson.Int32(args, "end_character") ?? start.Character + 1) - 1)));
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
