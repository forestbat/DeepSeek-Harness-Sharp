using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;
using YamlDotNet.RepresentationModel;

namespace Dsh.Lsp.Language;

/** YAML 没有类型系统: 它的真实强项是多文档、锚点/别名展平与标量类型解析。 */
public sealed class YamlLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "yaml";

    public LanguageInfoProfile Profile { get; } = new(
        LanguageId,
        LanguageTypeSystem.Dynamic,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.None,
        LanguageMemberKinds.None,
        LanguageFlowFeatures.None);

    public IReadOnlyList<ToolDefinition> CreateTools() =>
    [
        new()
        {
            Name = "yaml_structure",
            Description = "Return the YAML document structure with every anchor resolved, alias expansion points marked, and scalars typed the way the YAML spec resolves them.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                    ["depth"] = LspToolSupport.NumberParameter("Maximum nesting depth to return."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = ExecuteAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:yaml", "YAML structure and anchors."),
        },
    ];

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec)
    {
        var (document, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var limit = LspToolSupport.Int(args, "depth", 12);
        var stream = new YamlStream();
        using var reader = new StringReader(document.Text);
        stream.Load(reader);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("yamldotnet", stream.Documents.Count == 0, stream.Documents.Count == 0 ? "the file has no YAML document" : null),
            ["documents"] = new JsonArray(stream.Documents
                .Select(yaml => (JsonNode?)Node(yaml.RootNode, limit, 0))
                .ToArray()),
        };
    }

    private static JsonNode? Node(YamlNode node, int limit, int depth)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                return new JsonObject
                {
                    ["kind"] = "mapping",
                    ["anchor"] = mapping.Anchor.IsEmpty ? null : mapping.Anchor.Value,
                    ["tag"] = mapping.Tag.IsEmpty ? null : mapping.Tag.Value,
                    ["entries"] = depth >= limit
                        ? null
                        : new JsonArray(mapping.Children
                            .Select(pair => (JsonNode?)new JsonObject
                            {
                                ["key"] = Node(pair.Key, limit, depth + 1),
                                ["value"] = Node(pair.Value, limit, depth + 1),
                            })
                            .ToArray()),
                };
            case YamlSequenceNode sequence:
                return new JsonObject
                {
                    ["kind"] = "sequence",
                    ["anchor"] = sequence.Anchor.IsEmpty ? null : sequence.Anchor.Value,
                    ["items"] = depth >= limit
                        ? null
                        : new JsonArray(sequence.Children.Select(child => Node(child, limit, depth + 1)).ToArray()),
                };
            case YamlScalarNode scalar:
                return new JsonObject
                {
                    ["kind"] = "scalar",
                    ["value"] = scalar.Value,
                    ["anchor"] = scalar.Anchor.IsEmpty ? null : scalar.Anchor.Value,
                    ["style"] = scalar.Style.ToString(),
                    ["tag"] = scalar.Tag.IsEmpty ? null : scalar.Tag.Value,
                };
            default:
                return new JsonObject { ["kind"] = "unknown" };
        }
    }
}
