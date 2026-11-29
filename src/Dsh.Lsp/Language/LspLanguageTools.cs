using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;
using Dsh.Lsp.TreeSitter;

namespace Dsh.Lsp.Language;

/**
 * 没有内置编译器的语言: Java / TypeScript / Rust。
 *
 * 这几门语言的类型系统语义(擦除、通配符、条件类型、生命周期)只有各自的编译器才知道,
 * 本仓库不带这些编译器, 所以工具只能给出服务器文本与自己的结构视图, 并如实标注 derived=evidence。
 * profile 仍然声明语言本身的语义, 让模型知道该问什么。
 */
public sealed class LspLanguageTools(
    LanguageInfoProfile profile,
    IStructuredTypeProvider? types,
    ISyntaxTreeProvider? syntax) : ILanguageToolProvider
{
    public LanguageInfoProfile Profile => profile;

    public IReadOnlyList<ToolDefinition> CreateTools()
    {
        var tools = new List<ToolDefinition>
        {
            new()
            {
                Name = $"{profile.LanguageId}_type_system",
                Description = $"Report the {profile.LanguageId} type at one position plus which type-system rules apply to this language.",
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                        ["root"] = LspToolSupport.RootParameter(),
                    },
                    "path"),
                Output = LspToolSupport.Output(),
                Execute = (args, exec) => TypeAsync(args, exec),
                IsConcurrencySafe = _ => true,
                TimeoutMs = LspToolSupport.DefaultTimeoutMs,
                Disclosure = new ToolDisclosure(
                    $"lsp:{profile.LanguageId}",
                    $"{profile.LanguageId} type system."),
            },
        };

        if (syntax is not null)
        {
            tools.Add(new ToolDefinition
            {
                Name = $"{profile.LanguageId}_syntax",
                Description = $"Return the {profile.LanguageId} concrete syntax tree for one file.",
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["root"] = LspToolSupport.RootParameter(),
                    },
                    "path"),
                Output = LspToolSupport.Output(),
                Execute = (args, exec) => SyntaxAsync(args, exec),
                IsConcurrencySafe = _ => true,
                TimeoutMs = LspToolSupport.DefaultTimeoutMs,
                Disclosure = new ToolDisclosure(
                    $"lsp:{profile.LanguageId}",
                    $"{profile.LanguageId} concrete syntax."),
            });
        }

        return tools;
    }

    private async Task<object?> TypeAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LspToolSupport.LocateAsync(args, exec, profile.LanguageId).ConfigureAwait(false);
        var expression = types is null
            ? null
            : await types.ResolveAsync(document, range, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                types?.Name ?? "lsp",
                expression is null || !expression.IsDeclared && !expression.IsInferred,
                expression is null ? "no structured type for this position" : null),
            ["derived"] = expression is null ? null : LspToolSupport.Derived("evidence"),
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["rules"] = new JsonObject
            {
                ["typeSystem"] = profile.TypeSystem.ToString(),
                ["generics"] = profile.Generics.ToString(),
                ["nullability"] = profile.Nullability.ToString(),
                ["overloads"] = profile.Overloads.ToString(),
                ["conversions"] = profile.Conversions.ToString(),
            },
        };
    }

    private async Task<object?> SyntaxAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, profile.LanguageId).ConfigureAwait(false);
        var cst = syntax is null
            ? null
            : await syntax.TryParseAsync(document, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = profile.LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                syntax?.Name ?? "parser",
                cst is null,
                cst is null ? "the parser produced no tree for this file" : null),
            ["cst"] = cst is null ? null : Cst(cst),
        };
    }

    private static JsonObject Cst(CstNode node)
        => new()
        {
            ["type"] = node.Type,
            ["field"] = node.FieldName,
            ["named"] = node.IsNamed,
            ["missing"] = node.IsMissing,
            ["extra"] = node.IsExtra,
            ["error"] = node.IsError,
            ["range"] = LspToolSupport.Range(node.Range),
            ["children"] = node.Children.Count == 0
                ? null
                : new JsonArray(node.Children.Select(child => (JsonNode?)Cst(child)).ToArray()),
        };
}

/** 没有 C 档 adapter 时各语言的降级 profile: 只写该语言确实成立的语义。 */
public static class LspLanguageProfiles
{
    public static LanguageInfoProfile Java { get; } = new(
        "java",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Erasure | LanguageGenerics.Wildcards,
        LanguageNullability.Annotation,
        LanguageOverloads.FullResolution,
        LanguageConversions.Boxing | LanguageConversions.UserDefined,
        LanguageMemberKinds.Field | LanguageMemberKinds.Method | LanguageMemberKinds.NestedType,
        LanguageFlowFeatures.None);

    public static LanguageInfoProfile TypeScript { get; } = new(
        "typescript",
        LanguageTypeSystem.Structural,
        LanguageGenerics.DeclarationSiteVariance,
        LanguageNullability.OptionType,
        LanguageOverloads.CandidateList,
        LanguageConversions.Coercion,
        LanguageMemberKinds.Property | LanguageMemberKinds.Method,
        LanguageFlowFeatures.None);

    public static LanguageInfoProfile Rust { get; } = new(
        "rust",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Invariant,
        LanguageNullability.OptionType,
        LanguageOverloads.None,
        LanguageConversions.Implicit,
        LanguageMemberKinds.Field | LanguageMemberKinds.Method,
        LanguageFlowFeatures.None);

    /** kotlin-compiler-embeddable 的 BindingContext 是内部 API, 每个 Kotlin 版本都会变, 所以停在 B 档。 */
    public static LanguageInfoProfile Kotlin { get; } = new(
        "kotlin",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.DeclarationSiteVariance,
        LanguageNullability.Annotation,
        LanguageOverloads.FullResolution,
        LanguageConversions.Boxing | LanguageConversions.UserDefined,
        LanguageMemberKinds.Field | LanguageMemberKinds.Property | LanguageMemberKinds.Method
            | LanguageMemberKinds.NestedType | LanguageMemberKinds.ExtensionMethod,
        LanguageFlowFeatures.None);

    /** 类型信息在 sourcekitd 的私有 JSON 协议里, 只能从 sourcekit-lsp 侧间接取, 所以停在 B 档。 */
    public static LanguageInfoProfile Swift { get; } = new(
        "swift",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Invariant,
        LanguageNullability.OptionType,
        LanguageOverloads.FullResolution,
        LanguageConversions.Implicit | LanguageConversions.UserDefined,
        LanguageMemberKinds.Field | LanguageMemberKinds.Property | LanguageMemberKinds.Method
            | LanguageMemberKinds.NestedType | LanguageMemberKinds.ExtensionMethod,
        LanguageFlowFeatures.None);
}
