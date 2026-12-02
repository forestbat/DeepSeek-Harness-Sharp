using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T1: 这个文件身上实际可用的层, 以及每一层缺在哪。 */
internal static class LspCapabilitiesTool
{
    public const string Name = "lsp_capabilities";

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Report which analysis layers are available for one file: server capabilities, loaded adapters, and the resulting intersection with the reason for each missing layer.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["language"] = LspToolSupport.StringParameter("Language id to inspect when no path is given."),
                }),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.StructureGroup,
                "Report the analysis layers available for a file."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var language = LspJson.String(args, "language");
        var path = LspJson.String(args, "path");
        if (path is null && language is null)
            throw new ArgumentException("path or language is required");
        var resolvedPath = path is null ? null : LspToolSession.ResolvePath(args, exec, session);
        language ??= LspToolSession.LanguageOf(resolvedPath!);
        var (workspace, _) = session.Resolve(args, exec);
        var capabilities = resolvedPath is null
            ? null
            : await workspace.GetCapabilitiesAsync(resolvedPath, exec.Signal).ConfigureAwait(false);
        bool? supports = resolvedPath is null
            ? null
            : await workspace.SupportsAsync(resolvedPath, "textDocument/rename", exec.Signal).ConfigureAwait(false);
        var raw = resolvedPath is null
            ? null
            : await workspace.GetServerCapabilitiesAsync(resolvedPath, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = language,
            ["path"] = resolvedPath,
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
            ["layers"] = Layers(capabilities, session.HasCompilerSemantics(language)),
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
