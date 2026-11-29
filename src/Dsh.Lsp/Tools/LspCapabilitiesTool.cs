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
            ["tier"] = Tier(language, session.HasAdapter(language)),
            ["layers"] = Layers(capabilities, session.HasAdapter(language)),
            ["raw"] = raw is { } value ? JsonNode.Parse(value.GetRawText()) : null,
        };
    }

    /**
     * 档位是「这门语言现在能拿到多少语义」: c 有编译器/分析器给的真实类型与绑定, b 只有服务器文本与自己的解析。
     *
     * adapter 加载成功才算 c; 语言在同一进程里后注册者胜出, 所以有 adapter 就意味着 C 档 tools 在位。
     */
    private static JsonObject Tier(string language, bool hasAdapter)
        => new()
        {
            ["value"] = hasAdapter ? "c" : "b",
            ["source"] = hasAdapter ? "compiler" : "lsp",
            ["detail"] = hasAdapter
                ? $"{language} has a compiler-backed adapter loaded"
                : $"no compiler adapter for {language}; tools report server text and parser structure only",
        };

    /** 每一层写清来源与缺失原因; 缺失原因只来自 server capability 或 adapter 缺席。 */
    private static JsonArray Layers(LspCapabilityProfile? capabilities, bool hasAdapter)
        => new(
        [
            Layer(capabilities, hasAdapter, "outline", "documentSymbol", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "syntax", "documentSymbol", requiresAdapter: true),
            Layer(capabilities, hasAdapter, "selection", "textDocument/selectionRange", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "symbols", "textDocument/definition", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "types", "textDocument/hover", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "references", "textDocument/references", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "hierarchy", "textDocument/prepareCallHierarchy", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "diagnostics", "textDocument/diagnostic", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "search", "workspace/symbol", requiresAdapter: false),
            Layer(capabilities, hasAdapter, "refactor", "textDocument/rename", requiresAdapter: false),
        ]);

    private static JsonObject Layer(
        LspCapabilityProfile? capabilities,
        bool hasAdapter,
        string layer,
        string method,
        bool requiresAdapter)
    {
        var missing = capabilities is null
            ? "no language server session"
            : !capabilities.Supports(method)
                ? $"server does not advertise {method}"
                : requiresAdapter && !hasAdapter
                    ? "no adapter for this language"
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
