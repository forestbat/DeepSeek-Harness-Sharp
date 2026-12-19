using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.CSharp;

/**
 * C# 专属工具族: 型变、擦除、可空注解、用户定义转换、CFG 这些只有 Roslyn 能回答。
 *
 * 工具只在 profile 声明的能力上出现, 所以这里的每个方法都对应一个非 None 的能力位。
 */
public sealed class CSharpLanguageTools(CSharpTypeProvider types, CSharpFlowProvider flow)
    : ILanguageToolProvider
{
    private const string LanguageId = "csharp";

    /** 默认只列类型自己的成员: 再深一层就递归展开成员类型, 响应会随类型图成倍放大。 */
    private const int DefaultMemberDepth = 1;

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Invariant,
        LanguageNullability.Annotation,
        LanguageOverloads.FullResolution,
        LanguageConversions.UserDefined,
        LanguageMemberKinds.Field | LanguageMemberKinds.Property | LanguageMemberKinds.Method
            | LanguageMemberKinds.Event | LanguageMemberKinds.NestedType | LanguageMemberKinds.ExtensionMethod,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse
            | LanguageFlowFeatures.ExceptionEdges | LanguageFlowFeatures.AsyncChain);

    public IReadOnlyList<LspTool> CreateTools()
    {
        var tools = new List<LspTool>
        {
            new()
            {
                Name = "csharp_type_members",
                Description = "List the members of the C# type at one position: accessibility, static/abstract/virtual, init and required, nullable annotations, record-generated members. "
                    + "The response lists this type's own members and shows each member type by name; pass depth>1 to expand nested member types and include_inherited for base type members. "
                    + LspToolSupport.CoordinateDescription,
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                        ["depth"] = LspToolSupport.NumberParameter($"How many nested member-type levels to expand (default {DefaultMemberDepth}): 1 lists this type's own members only."),
                        ["include_inherited"] = LspToolSupport.BooleanParameter("Include members inherited from base types."),
                    },
                    "path",
                    "line"),
                Execute = (args, call) => MembersAsync(args, call),
            },
            new()
            {
                Name = "csharp_conversions",
                Description = "List the implicit, explicit and user-defined conversions of the C# type at one position. "
                    + LspToolSupport.CoordinateDescription,
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                    },
                    "path",
                    "line"),
                Execute = (args, call) => ConversionsAsync(args, call),
            },
            new()
            {
                Name = "csharp_flow",
                Description = "Return the Roslyn control flow graph for a range: blocks, def-use, exception edges and async continuations. "
                    + LspToolSupport.CoordinateDescription,
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                        ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                        ["end_character"] = LspToolSupport.CharacterParameter(),
                    },
                    "path",
                    "line"),
                Execute = (args, call) => FlowAsync(args, call),
            },
        };
        tools.Add(new LspTool
        {
            Name = "csharp_project",
            Description = "Report the C# compilation unit for a file: project path, target framework, language version, source file count and reference count. "
                + "Source files and referenced assembly paths number in the hundreds, so they are listed only when detail=true.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["detail"] = LspToolSupport.BooleanParameter("List every source file and referenced assembly path; false reports only their counts."),
                },
                "path"),
            Execute = (args, call) => ProjectAsync(args, call),
        });

        return tools;
    }

    private async Task<object?> MembersAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var expansion = new TypeExpansion(
            Math.Max(0, LspToolSupport.Int(args, "depth", DefaultMemberDepth)),
            LspToolSupport.Bool(args, "include_inherited"));
        var expression = await types.ResolveAsync(document, range, expansion, call.Signal).ConfigureAwait(false);
        var members = expression?.Members;
        // 坐标上本来就没有类型时, 空成员表说的是"这个位置没有类型", 与"这个类型没有成员"不是一回事。
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                types.Name,
                expression is null || members is null,
                members is null
                    ? "csharp_type_members needs a position on a type: the position names no type"
                    : expression is null
                        ? $"no type resolved at line {range.Start.Line + 1} character {range.Start.Character + 1}"
                        : members.Count == 0 ? "the type at this position declares no members" : null),
            // 成员单独列在 members 里: type 只给类型摘要, 不再把同一张表塞两遍。
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression with { Members = null }),
            ["members"] = members is { Count: > 0 }
                ? new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["name"] = member.Name,
                    ["kind"] = member.Kind,
                    ["type"] = member.Type is { } type ? LspTypeRenderer.Expression(type) : null,
                }).ToArray())
                : null,
        };
    }

    private async Task<object?> ConversionsAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var expression = await types.ResolveAsync(document, range, call.Signal).ConfigureAwait(false);
        // 空转换表是"这个类型没有转换"的完整答案, 不是结果不全; 只有解析不到类型才算失败。
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                types.Name,
                expression is null,
                expression is null
                    ? $"no type resolved at line {range.Start.Line + 1} character {range.Start.Character + 1}"
                    : expression.Conversions is null || expression.Conversions.Count == 0
                        ? "no conversion from this type"
                        : null),
            ["type"] = expression?.Display,
            ["conversions"] = expression?.Conversions is { Count: > 0 } conversions
                ? new JsonArray(conversions.Select(conversion => (JsonNode?)conversion).ToArray())
                : null,
            ["overloads"] = expression?.OverloadSignatures is { Count: > 0 } overloads
                ? new JsonArray(overloads.Select(overload => (JsonNode?)overload).ToArray())
                : null,
        };
    }

    private async Task<object?> FlowAsync(JsonElement args, LspToolCall call)
    {
        var (document, range) = await LocateAsync(args, call).ConfigureAwait(false);
        var graph = await flow.BuildAsync(document, range, call.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                flow.Name,
                graph is null,
                graph is null ? "no control flow graph for this range" : null),
            ["flow"] = graph is null
                ? null
                : new JsonObject
                {
                    ["entry"] = graph.Entry,
                    ["exit"] = graph.Exit,
                    ["nodes"] = new JsonArray(graph.Nodes.Select(node => (JsonNode?)new JsonObject
                    {
                        ["id"] = node.Id,
                        ["kind"] = node.Kind,
                        ["operations"] = node.Operations is { Count: > 0 } operations
                            ? new JsonArray(operations.Select(operation => (JsonNode?)new JsonObject
                            {
                                ["kind"] = operation.Kind,
                                ["range"] = LspToolSupport.Range(operation.Range),
                                ["implicit"] = operation.IsImplicit,
                            }).ToArray())
                            : null,
                    }).ToArray()),
                    ["edges"] = new JsonArray(graph.Edges.Select(edge => (JsonNode?)new JsonObject
                    {
                        ["from"] = edge.From,
                        ["to"] = edge.To,
                        ["kind"] = edge.Kind,
                    }).ToArray()),
                    ["variables"] = graph.Variables is { Count: > 0 } variables
                        ? new JsonArray(variables.Select(variable => (JsonNode?)new JsonObject
                        {
                            ["name"] = variable.Name,
                            ["definitions"] = new JsonArray(variable.Definitions.Select(definition => (JsonNode?)LspToolSupport.Range(definition)).ToArray()),
                            ["uses"] = new JsonArray(variable.Uses.Select(use => (JsonNode?)LspToolSupport.Range(use)).ToArray()),
                        }).ToArray())
                        : null,
                },
        };
    }

    private async Task<object?> ProjectAsync(JsonElement args, LspToolCall call)
    {
        var fullPath = call.Resolve(args, "path");
        var project = await CSharpProjectContext.LoadAsync(fullPath, call.Signal).ConfigureAwait(false);
        // 源文件与引用程序集都是几百条: 默认只给数量, 需要逐条时传 detail=true。
        var detail = LspToolSupport.Bool(args, "detail");
        var sources = project.SourceFiles.Where(file => !IsGenerated(file)).ToArray();
        var references = project.References
            .Select(reference => reference.Display)
            .OfType<string>()
            .ToArray();
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                "roslyn-msbuild",
                !project.IsMsBuild,
                project.IsMsBuild ? null : CSharpProjectContext.LastError ?? "the project could not be loaded through MSBuild"),
            ["path"] = fullPath,
            ["project"] = new JsonObject
            {
                ["path"] = project.ProjectPath,
                ["targetFramework"] = TargetFramework(project.ProjectPath),
                ["languageVersion"] = project.Compilation.LanguageVersion.ToString(),
                ["sourceFileCount"] = sources.Length,
                ["referenceCount"] = references.Length,
                ["sourceFiles"] = detail ? new JsonArray(sources.Select(file => (JsonNode?)file).ToArray()) : null,
                ["references"] = detail ? new JsonArray(references.Select(reference => (JsonNode?)reference).ToArray()) : null,
            },
        };
    }

    /** 生成文件 (obj/bin 里产出的, 以及 *.g.cs) 不是调用方要读的源码。 */
    private static bool IsGenerated(string path)
        => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase))
            || path.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".g.i.cs", StringComparison.OrdinalIgnoreCase);

    /** csproj 里声明的目标框架: Roslyn 的编译对象上没有这一项, 读项目文件本身。 */
    private static string? TargetFramework(string? projectPath)
    {
        if (projectPath is null || !File.Exists(projectPath))
            return null;
        try
        {
            return XDocument.Load(projectPath)
                .Descendants()
                .FirstOrDefault(element => element.Name.LocalName is "TargetFramework" or "TargetFrameworks")
                ?.Value.Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, LspToolCall call)
        => LspToolSupport.LocateAsync(args, call, LanguageId);
}
