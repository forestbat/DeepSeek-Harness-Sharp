using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T1: 这个文件身上实际可用的层, 以及每一层缺在哪。 */
internal static class LspCapabilitiesTool
{
    public const string Name = "capabilities";

    public static LspTool Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Report which analysis layers are available for one file: server capabilities, loaded adapters, and the resulting intersection with the reason for each missing layer. "
                + "The server's raw capability document is thousands of characters, so it is included only when raw=true.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["language"] = LspToolSupport.StringParameter("Language id to inspect when no path is given."),
                    ["raw"] = LspToolSupport.BooleanParameter("Include the server's full capability document."),
                }),
            Execute = (args, call) => ExecuteAsync(args, call, session),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var language = LspJson.String(args, "language");
        var path = LspJson.String(args, "path");
        if (path is null && language is null)
            throw new ArgumentException("path or language is required");
        var resolvedPath = path is null ? null : call.Resolve(args, "path");
        language ??= LspToolSession.LanguageOf(resolvedPath!);
        var (workspace, _) = session.Resolve(args, call);
        var pending = workspace.PendingWorkFor(language);
        var capabilities = resolvedPath is null
            ? null
            : await workspace.GetCapabilitiesAsync(resolvedPath, call.Signal).ConfigureAwait(false);
        bool? supports = resolvedPath is null
            ? null
            : await workspace.SupportsAsync(resolvedPath, "textDocument/rename", call.Signal).ConfigureAwait(false);
        var raw = resolvedPath is null || !LspToolSupport.Bool(args, "raw")
            ? null
            : await workspace.GetServerCapabilitiesAsync(resolvedPath, call.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = language,
            ["path"] = resolvedPath,
            ["ready"] = pending is null,
            ["pending"] = pending,
            ["pendingProjects"] = workspace.PendingProjectsFor(language),
            ["limits"] = new JsonObject
            {
                ["maxLiveWorkspaces"] = session.Limits.MaxLiveWorkspaces,
                ["maxLiveSessions"] = session.Limits.MaxLiveSessions,
            },
            ["server"] = capabilities is null
                ? null
                : new JsonObject
                {
                    ["name"] = capabilities.ServerName,
                    ["version"] = capabilities.ServerVersion,
                    ["syncKind"] = capabilities.SyncKind.ToString(),
                    ["positionEncoding"] = capabilities.PositionEncoding,
                    ["renameSupported"] = supports,
                },
            ["adapters"] = session.Adapters(language),
            ["semantics"] = Semantics(language, session.HasCompilerSemantics(language)),
            ["toolchains"] = session.Toolchains(language),
            ["toolFailures"] = session.ToolFailures() is { Count: > 0 } failures ? failures : null,
            ["layers"] = Layers(capabilities, session.HasCompilerSemantics(language)),
            ["tools"] = session.ToolNames?.Invoke() is { } names
                ? new JsonArray(names.Select(name => (JsonNode?)new JsonObject
                {
                    ["name"] = name,
                    ["ready"] = pending is null,
                    ["partial"] = pending is not null,
                }).ToArray())
                : null,
            ["raw"] = raw is { } value ? JsonNode.Parse(value.GetRawText()) : null,
        };
    }

    /**
     * 这门语言的语义从哪来: compiler 表示有分析器给出真实绑定与类型, server 表示只有服务器文本与自己的解析。
     *
     * 只给语法树的来源 (tree-sitter) 不算 compiler: 结构不等于绑定与类型。
     */
    private static JsonObject Semantics(string language, bool hasCompiler)
        => new()
        {
            ["value"] = hasCompiler ? "compiler" : "server",
            ["detail"] = hasCompiler
                ? $"{language} has a compiler-backed analyzer loaded"
                : $"no compiler-backed analyzer for {language}; tools report server text and parser structure only",
        };

    /** 每一层写清来源与缺失原因; 缺失原因只来自 server capability 或 adapter 缺席。 */
    private static JsonArray Layers(LspCapabilityProfile? capabilities, bool hasCompiler)
        => new(
        [
            Layer(capabilities, hasCompiler, "outline", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "syntax", requiresAdapter: true),
            Layer(capabilities, hasCompiler, "selection", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "symbols", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "types", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "references", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "hierarchy", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "diagnostics", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "search", requiresAdapter: false),
            Layer(capabilities, hasCompiler, "refactor", requiresAdapter: false),
        ]);

    private static JsonObject Layer(
        LspCapabilityProfile? capabilities,
        bool hasCompiler,
        string layer,
        bool requiresAdapter)
    {
        var missing = capabilities is null
            ? "no language server session"
            : !capabilities.Supplies(layer)
                ? $"server does not supply the {layer} layer"
                : requiresAdapter && !hasCompiler
                    ? "no compiler adapter for this language"
                    : null;
        return new JsonObject
        {
            ["name"] = layer,
            ["available"] = missing is null,
            ["requiresAdapter"] = requiresAdapter,
            ["missing"] = missing,
        };
    }
}
