using System.Text.Json;
using System.Text.Json.Nodes;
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

    internal static IReadOnlyList<LspTool> Create(LspToolSession session) =>
    [
        new()
        {
            Name = "rust_types",
            Description = "List the types rust-analyzer inferred in a file: every type annotation the server itself would draw, with its position. "
                + LspToolSupport.CoordinateDescription,
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["wait_ms"] = LspToolSupport.NumberParameter("Wait up to this many milliseconds for rust-analyzer to finish loading the workspace before answering."),
                },
                "path"),
            Execute = (args, call) => TypesAsync(args, call, session),
        },
        new()
        {
            Name = "rust_macro",
            Description = "Expand the Rust macro invocation at a position and return the expansion, or the reason it cannot be expanded. "
                + LspToolSupport.CoordinateDescription,
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["wait_ms"] = LspToolSupport.NumberParameter("Wait up to this many milliseconds for rust-analyzer to finish loading the workspace before answering."),
                },
                "path",
                "line"),
            Execute = (args, call) => MacroAsync(args, call, session),
        },
        new()
        {
            Name = "rust_crates",
            Description = "Return the crate graph rust-analyzer built for this workspace.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["wait_ms"] = LspToolSupport.NumberParameter("Wait up to this many milliseconds for rust-analyzer to finish loading the workspace before answering."),
                },
                "path"),
            Execute = (args, call) => CratesAsync(args, call, session),
        },
    ];

    private static async Task<object?> TypesAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var (document, _, path) = await LocateAsync(args, call, session).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            ["range"] = LspJson.RangeNode(new LspRange(
                new LspPosition(0, 0),
                new LspPosition(Math.Max(0, document.LineCount - 1), document.LineLength(document.LineCount - 1)))),
        };
        var (result, error, pending) = await RequestAsync(args, call, session, path, InlayHint, parameters).ConfigureAwait(false);
        if (result is not { } value && pending is null)
            return Unavailable(error);

        var hints = new JsonArray();
        foreach (var hint in LspJson.Items(result))
        {
            // kind 1 是 Type: 服务器给出的类型推断结果; LSP 的 inlayHint 只有 position, 没有 range。
            if (LspJson.Int32(hint, "kind") != 1)
                continue;
            hints.Add(new JsonObject
            {
                ["type"] = Label(hint),
                ["position"] = LspJson.Position(LspJson.Property(hint, "position")) is { } position
                    ? LspToolSupport.Position(position)
                    : null,
            });
        }

        return new JsonObject
        {
            ["languageId"] = "rust",
            ["ready"] = pending is null,
            ["metadata"] = pending is not null
                ? LspToolSupport.Metadata("rust-analyzer-inlay", pending, truncated: false)
                : LspToolSupport.Metadata(
                    "rust-analyzer-inlay",
                    partial: false,
                    missing: hints.Count == 0 ? "the server produced no type hints for this file" : null),
            ["types"] = hints,
        };
    }

    private static async Task<object?> MacroAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var (document, _, path) = await LocateAsync(args, call, session).ConfigureAwait(false);
        var parameters = new JsonObject
        {
            ["textDocument"] = LspJson.TextDocumentNode(document.Uri),
            ["position"] = LspJson.PositionNode(LspToolSupport.Anchor(args, document)),
        };
        var (result, error, pending) = await RequestAsync(args, call, session, path, ExpandMacro, parameters).ConfigureAwait(false);
        if (pending is not null)
            return new JsonObject
            {
                ["languageId"] = "rust",
                ["ready"] = false,
                ["metadata"] = LspToolSupport.Metadata("rust-analyzer-macro", pending, truncated: false),
            };
        if (result is not { } value || value.ValueKind == JsonValueKind.Null)
            return Unavailable(error ?? "rust-analyzer did not expand anything at this position");

        var expansion = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return new JsonObject
        {
            ["languageId"] = "rust",
            ["ready"] = true,
            ["metadata"] = LspToolSupport.Metadata("rust-analyzer-macro", false),
            ["expansion"] = expansion,
        };
    }

    private static async Task<object?> CratesAsync(JsonElement args, LspToolCall call, LspToolSession session)
    {
        var (_, _, path) = await LocateAsync(args, call, session).ConfigureAwait(false);
        // 服务器这个请求的参数是必填的 { full: bool }: 缺了它只会回 "missing field `full`"。
        var (result, error, pending) = await RequestAsync(
                args,
                call,
                session,
                path,
                ViewCrateGraph,
                new JsonObject { ["full"] = LspToolSupport.Bool(args, "include_dependencies", true) })
            .ConfigureAwait(false);
        if ((result is not { } value || value.ValueKind == JsonValueKind.Null) && pending is null)
            return Unavailable(error ?? "rust-analyzer returned no crate graph");

        var graph = result is { ValueKind: not JsonValueKind.Null } loaded
            ? loaded.ValueKind == JsonValueKind.String ? loaded.GetString() : loaded.GetRawText()
            : null;
        var empty = string.IsNullOrWhiteSpace(graph)
            || !graph.Contains("label", StringComparison.Ordinal) && !graph.Contains("->", StringComparison.Ordinal);
        return new JsonObject
        {
            ["languageId"] = "rust",
            ["ready"] = pending is null,
            ["metadata"] = pending is not null
                ? LspToolSupport.Metadata("rust-analyzer-crates", pending, truncated: false)
                : LspToolSupport.Metadata(
                    "rust-analyzer-crates",
                    partial: false,
                    missing: empty ? "the server returned an empty crate graph" : null),
            ["graph"] = graph,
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
        LspToolCall call,
        LspToolSession session)
    {
        var path = call.Resolve(args, "path");
        var (document, range) = await LspToolSupport.LocateAsync(args, call, "rust").ConfigureAwait(false);
        return (document, range, path);
    }

    /**
     * rust-analyzer 在后台加载工作区: 加载期间它会先答一份空结果, 把空结果说成"服务器没有结果"会误导调用方。
     * 给了 wait_ms 就等加载结束后重问一次; 没等完或没给预算时把 pending 一起带回工具面的 metadata。
     */
    private static async Task<(JsonElement? Result, string? Error, string? Pending)> RequestAsync(
        JsonElement args,
        LspToolCall call,
        LspToolSession session,
        string path,
        string method,
        JsonObject? parameters)
    {
        var (workspace, _) = session.Resolve(args, call);
        var (result, error) = await SendAsync(workspace, path, method, parameters, call.Signal).ConfigureAwait(false);
        var waitMs = Math.Max(0, LspToolSupport.Int(args, "wait_ms", 0));
        var deadline = Environment.TickCount64 + waitMs;
        var pending = workspace.PendingWork(path);
        while (pending is not null && Environment.TickCount64 < deadline)
        {
            await workspace.WaitForPendingAsync(path, LspToolSupport.Remaining(deadline), call.Signal).ConfigureAwait(false);
            (result, error) = await SendAsync(workspace, path, method, parameters, call.Signal).ConfigureAwait(false);
            pending = workspace.PendingWork(path);
        }

        return (result, error, pending);
    }

    private static async Task<(JsonElement? Result, string? Error)> SendAsync(
        Workspace.LspWorkspace workspace,
        string path,
        string method,
        JsonObject? parameters,
        CancellationToken signal)
    {
        try
        {
            var result = await workspace.RequestAsync(path, method, parameters, signal).ConfigureAwait(false);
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
