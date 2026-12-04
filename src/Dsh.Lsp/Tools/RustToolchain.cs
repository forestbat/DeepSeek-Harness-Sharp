using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Toolchain;

namespace Dsh.Lsp.Tools;

/**
 * Rust 的编译期语义: 来自 rust-analyzer 自己算出来的东西。
 *
 * - `rust_types`: 类型推断结果 (inlayHint 里 kind=Type 的注解), 是服务器按真实类型标注的, 不是 hover 文本。
 * - `rust_macro`: 宏展开结果。
 * - `rust_crates`: 服务器为这个工作区建的 crate 图。
 *
 * 服务器不给结果时如实报告原因, 不退回猜测。
 */
public static class RustToolchain
{
    public const string InlayHint = "textDocument/inlayHint";
    public const string ExpandMacro = "rust-analyzer/expandMacro";
    public const string ViewCrateGraph = "rust-analyzer/viewCrateGraph";

    public static LanguageInfoProfile Profile { get; } = new(
        "rust",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Invariant,
        LanguageNullability.OptionType,
        LanguageOverloads.None,
        LanguageConversions.Implicit,
        LanguageMemberKinds.Field | LanguageMemberKinds.Method | LanguageMemberKinds.NestedType,
        LanguageFlowFeatures.None);

    /**
     * 找到的那一份 rust-analyzer; 缺席时这门语言走服务器档 profile。
     *
     * 只找到文件不算数: rustup 会给没装组件的工具留一个同名代理, 它一跑就退, 会话连初始化都过不去。
     */
    public static ToolchainInstall? Install()
        => ToolchainLocator.Locate(new ToolchainQuery("rust-analyzer")
        {
            EnvironmentHomes = ["CARGO_HOME", "RUSTUP_HOME"],
            WellKnown = OperatingSystem.IsWindows()
                ? ["%USERPROFILE%\\.cargo\\bin", "%USERPROFILE%\\.rustup\\toolchains\\*\\bin"]
                : ["~/.cargo/bin", "~/.rustup/toolchains/*/bin"],
        }) is { } install && ToolchainVersions.Read(install.Executable) is not null
            ? install
            : null;

    /** rust-analyzer 找得到才算有编译期语义; 否则保留服务器档 profile。 */
    public static bool Available() => Install() is not null;

    internal static IReadOnlyList<ToolDefinition> Create(LspToolSession session) =>
    [
        new()
        {
            Name = "rust_types",
            Description = "List the types rust-analyzer inferred in a file: every type annotation the server itself would draw, with its position.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => TypesAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:rust", "Rust inferred types."),
        },
        new()
        {
            Name = "rust_macro",
            Description = "Expand the Rust macro invocation at a position and return the expansion, or the reason it cannot be expanded.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => MacroAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:rust", "Rust macro expansion."),
        },
        new()
        {
            Name = "rust_crates",
            Description = "Return the crate graph rust-analyzer built for this workspace.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => CratesAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:rust", "Rust crate graph."),
        },
    ];

    private static async Task<object?> TypesAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var (document, _, path) = await LocateAsync(args, exec, session).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            ["range"] = LspJson.RangeNode(new LspRange(
                new LspPosition(0, 0),
                new LspPosition(Math.Max(0, document.LineCount - 1), document.LineLength(document.LineCount - 1)))),
        };
        var (result, error) = await RequestAsync(args, exec, session, path, InlayHint, parameters).ConfigureAwait(false);
        if (result is not { } value)
            return Unavailable(error);

        var hints = new JsonArray();
        foreach (var hint in LspJson.Items(value))
        {
            // kind 1 是 Type: 服务器给出的类型推断结果; LSP 的 inlayHint 只有 position, 没有 range。
            if (LspJson.Int32(hint, "kind") != 1)
                continue;
            hints.Add(new JsonObject
            {
                ["type"] = Label(hint),
                ["position"] = LspJson.Position(LspJson.Property(hint, "position")) is { } position
                    ? new JsonObject { ["line"] = position.Line, ["character"] = position.Character }
                    : null,
            });
        }

        return new JsonObject
        {
            ["languageId"] = "rust",
            ["metadata"] = LspToolSupport.Metadata("rust-analyzer-inlay", hints.Count == 0, hints.Count == 0 ? "the server produced no type hints for this file" : null),
            ["types"] = hints,
        };
    }

    private static async Task<object?> MacroAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var (document, _, path) = await LocateAsync(args, exec, session).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            ["position"] = LspJson.PositionNode(LspToolSupport.Position(args)),
        };
        var (result, error) = await RequestAsync(args, exec, session, path, ExpandMacro, parameters).ConfigureAwait(false);
        if (result is not { } value || value.ValueKind == JsonValueKind.Null)
            return Unavailable(error ?? "rust-analyzer did not expand anything at this position");

        var expansion = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return new JsonObject
        {
            ["languageId"] = "rust",
            ["metadata"] = LspToolSupport.Metadata("rust-analyzer-macro", false),
            ["expansion"] = expansion,
        };
    }

    private static async Task<object?> CratesAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var (_, _, path) = await LocateAsync(args, exec, session).ConfigureAwait(false);
        // 服务器这个请求的参数是必填的 { full: bool }: 缺了它只会回 "missing field `full`"。
        var (result, error) = await RequestAsync(
                args,
                exec,
                session,
                path,
                ViewCrateGraph,
                new JsonObject { ["full"] = LspToolSupport.Bool(args, "include_dependencies", true) })
            .ConfigureAwait(false);
        if (result is not { } value || value.ValueKind == JsonValueKind.Null)
            return Unavailable(error ?? "rust-analyzer returned no crate graph");

        return new JsonObject
        {
            ["languageId"] = "rust",
            ["metadata"] = LspToolSupport.Metadata("rust-analyzer-crates", false),
            ["graph"] = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(),
        };
    }

    /** inlayHint 的 label 可能是字符串, 也可能是 { value } 片段数组。 */
    private static string Label(JsonElement hint)
    {
        var label = LspJson.Property(hint, "label");
        if (label is not { } value)
            return string.Empty;
        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Concat(LspJson.Items(value).Select(part => LspJson.String(part, "value")));
    }

    private static async Task<(LspDocument Document, LspRange Range, string Path)> LocateAsync(
        JsonElement args,
        ToolRunContext exec,
        LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (document, range) = await LspToolSupport.LocateAsync(args, exec, "rust").ConfigureAwait(false);
        return (document, range, path);
    }

    private static async Task<(JsonElement? Result, string? Error)> RequestAsync(
        JsonElement args,
        ToolRunContext exec,
        LspToolSession session,
        string path,
        string method,
        JsonObject? parameters)
    {
        var (workspace, _) = session.Resolve(args, exec);
        try
        {
            var result = await workspace.RequestAsync(path, method, parameters, exec.Signal).ConfigureAwait(false);
            return (result, null);
        }
        catch (Exception error) when (error is LspResponseException or LspRequestTimeoutException or IOException)
        {
            return (null, error.Message);
        }
    }

    private static JsonObject Unavailable(string? reason)
        => new()
        {
            ["languageId"] = "rust",
            ["metadata"] = LspToolSupport.Metadata("rust-analyzer", true, reason ?? "rust-analyzer is not available"),
        };
}
