using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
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

    public IReadOnlyList<ToolDefinition> CreateTools()
    {
        var tools = new List<ToolDefinition>
        {
            new()
            {
                Name = "csharp_type_members",
                Description = "List the members of the C# type at one position: accessibility, static/abstract/virtual, init and required, nullable annotations, record-generated members.",
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                    },
                    "path"),
                Output = LspToolSupport.Output(),
                Execute = (args, exec) => MembersAsync(args, exec),
                IsConcurrencySafe = _ => true,
                TimeoutMs = LspToolSupport.DefaultTimeoutMs,
                Disclosure = new ToolDisclosure("lsp:csharp", "C# type members."),
            },
            new()
            {
                Name = "csharp_conversions",
                Description = "List the implicit, explicit and user-defined conversions of the C# type at one position.",
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                    },
                    "path"),
                Output = LspToolSupport.Output(),
                Execute = (args, exec) => ConversionsAsync(args, exec),
                IsConcurrencySafe = _ => true,
                TimeoutMs = LspToolSupport.DefaultTimeoutMs,
                Disclosure = new ToolDisclosure("lsp:csharp", "C# conversions."),
            },
            new()
            {
                Name = "csharp_flow",
                Description = "Return the Roslyn control flow graph for a range: blocks, def-use, exception edges and async continuations.",
                Parameters = LspToolSupport.Parameters(
                    new JsonObject
                    {
                        ["path"] = LspToolSupport.PathParameter(),
                        ["line"] = LspToolSupport.LineParameter(),
                        ["character"] = LspToolSupport.CharacterParameter(),
                        ["end_line"] = LspToolSupport.LineParameter("1-based last line of the range."),
                        ["end_character"] = LspToolSupport.CharacterParameter(),
                    },
                    "path"),
                Output = LspToolSupport.Output(),
                Execute = (args, exec) => FlowAsync(args, exec),
                IsConcurrencySafe = _ => true,
                TimeoutMs = LspToolSupport.DefaultTimeoutMs,
                Disclosure = new ToolDisclosure("lsp:csharp", "C# control flow."),
            },
        };
        tools.Add(new ToolDefinition
        {
            Name = "csharp_project",
            Description = "Report the C# compilation unit for a file: source files, referenced assemblies and language version.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject { ["path"] = LspToolSupport.PathParameter() },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ProjectAsync(args, exec),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:csharp", "C# project model."),
        });

        return tools;
    }

    private async Task<object?> MembersAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var expression = await types.ResolveAsync(document, range, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                types.Name,
                expression?.Members is null || expression.Members.Count == 0,
                expression?.Members is null || expression.Members.Count == 0 ? "the position does not name a type" : null),
            ["type"] = expression is null ? null : LspTypeRenderer.Expression(expression),
            ["members"] = expression?.Members is { Count: > 0 } members
                ? new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["name"] = member.Name,
                    ["kind"] = member.Kind,
                    ["type"] = member.Type is { } type ? LspTypeRenderer.Expression(type) : null,
                }).ToArray())
                : null,
        };
    }

    private async Task<object?> ConversionsAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var expression = await types.ResolveAsync(document, range, exec.Signal).ConfigureAwait(false);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata(
                types.Name,
                expression?.Conversions is null || expression.Conversions.Count == 0,
                expression?.Conversions is null || expression.Conversions.Count == 0 ? "no conversion from this type" : null),
            ["type"] = expression?.Display,
            ["conversions"] = expression?.Conversions is { Count: > 0 } conversions
                ? new JsonArray(conversions.Select(conversion => (JsonNode?)conversion).ToArray())
                : null,
            ["overloads"] = expression?.OverloadSignatures is { Count: > 0 } overloads
                ? new JsonArray(overloads.Select(overload => (JsonNode?)overload).ToArray())
                : null,
        };
    }

    private async Task<object?> FlowAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, range) = await LocateAsync(args, exec).ConfigureAwait(false);
        var graph = await flow.BuildAsync(document, range, exec.Signal).ConfigureAwait(false);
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

    private async Task<object?> ProjectAsync(JsonElement args, ToolRunContext exec)
    {
        var path = LspJson.String(args, "path") ?? throw new ArgumentException("path is required");
        var root = LspJson.String(args, "root")
            ?? exec.Agent?.Session.WorkingDirectory
            ?? Environment.CurrentDirectory;
        var fullPath = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var project = await CSharpProjectContext.LoadAsync(fullPath, exec.Signal).ConfigureAwait(false);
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
                ["sourceFiles"] = new JsonArray(project.SourceFiles.Select(file => (JsonNode?)file).ToArray()),
                ["references"] = new JsonArray(project.References
                    .Select(reference => (JsonNode?)reference.Display)
                    .Where(display => display is not null)
                    .ToArray()),
                ["languageVersion"] = project.Compilation.LanguageVersion.ToString(),
            },
        };
    }

    /** 行号列号是 1-based, 与其它工具一致。 */
    private async Task<(LspDocument Document, LspRange Range)> LocateAsync(JsonElement args, ToolRunContext exec)
    {
        var path = LspJson.String(args, "path") ?? throw new ArgumentException("path is required");
        var root = LspJson.String(args, "root")
            ?? exec.Agent?.Session.WorkingDirectory
            ?? Environment.CurrentDirectory;
        var fullPath = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var text = await File.ReadAllTextAsync(fullPath, exec.Signal).ConfigureAwait(false);
        var document = LspDocument.Create(LspDocumentUri.FromPath(fullPath), LanguageId, text);
        var start = LspToolSupport.Position(args);
        var end = new LspPosition(
            Math.Max(0, (LspJson.Int32(args, "end_line") ?? start.Line + 1) - 1),
            Math.Max(0, (LspJson.Int32(args, "end_character") ?? start.Character + 1) - 1));
        return (document, new LspRange(start, end));
    }
}
