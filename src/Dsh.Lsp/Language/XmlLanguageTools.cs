using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;

namespace Dsh.Lsp.Language;

/** XML 没有类型系统: 它的真实强项是元素树、命名空间与 XSD 校验。 */
public sealed class XmlLanguageTools : ILanguageToolProvider
{
    private const string LanguageId = "xml";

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
            Name = "xml_tree",
            Description = "Return the XML element tree with attributes, resolved namespaces and a per-element path.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["root"] = LspToolSupport.RootParameter(),
                    ["depth"] = LspToolSupport.NumberParameter("Maximum element depth to return."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = TreeAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:xml", "XML element tree."),
        },
        new()
        {
            Name = "xml_validate",
            Description = "Validate an XML document against an XSD schema and list every validation error with its position.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["schema_path"] = LspToolSupport.StringParameter("Path to the XSD schema."),
                    ["root"] = LspToolSupport.RootParameter(),
                },
                "path",
                "schema_path"),
            Output = LspToolSupport.Output(),
            Execute = ValidateAsync,
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure("lsp:xml", "XML schema validation."),
        },
    ];

    private static async Task<object?> TreeAsync(JsonElement args, ToolRunContext exec)
    {
        var (_, _) = await LspToolSupport.LocateAsync(args, exec, LanguageId).ConfigureAwait(false);
        var document = await ReadAsync(args, exec).ConfigureAwait(false);
        var limit = LspToolSupport.Int(args, "depth", 12);
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("xml", document.Root is null, document.Root is null ? "the document has no root element" : null),
            ["root"] = document.Root is null ? null : Element(document.Root, limit, 0),
        };
    }

    private static async Task<object?> ValidateAsync(JsonElement args, ToolRunContext exec)
    {
        var document = await ReadAsync(args, exec).ConfigureAwait(false);
        var schemaPath = Path.GetFullPath(LspJson.String(args, "schema_path")!);
        var errors = new List<string>();
        var schemas = new XmlSchemaSet();
        await using (var stream = File.OpenRead(schemaPath))
            schemas.Add(null, XmlReader.Create(stream));
        document.Validate(schemas, (_, error) => errors.Add(error.Message));
        return new JsonObject
        {
            ["languageId"] = LanguageId,
            ["metadata"] = LspToolSupport.Metadata("xsd", errors.Count > 0, errors.Count > 0 ? "the document is invalid against the schema" : null),
            ["schemaPath"] = schemaPath,
            ["valid"] = errors.Count == 0,
            ["errors"] = new JsonArray(errors.Select(error => (JsonNode?)error).ToArray()),
        };
    }

    private static async Task<XDocument> ReadAsync(JsonElement args, ToolRunContext exec)
    {
        var path = LspJson.String(args, "path") ?? throw new ArgumentException("path is required");
        var root = LspJson.String(args, "root") ?? exec.Agent?.Session.WorkingDirectory ?? Environment.CurrentDirectory;
        var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var text = await File.ReadAllTextAsync(full, exec.Signal).ConfigureAwait(false);
        return XDocument.Parse(text, LoadOptions.SetLineInfo);
    }

    private static JsonObject Element(XElement element, int limit, int depth)
    {
        var attributes = new JsonObject();
        foreach (var attribute in element.Attributes())
            attributes[attribute.Name.ToString()] = attribute.Value;
        var children = depth >= limit
            ? null
            : new JsonArray(element.Elements().Select(child => (JsonNode?)Element(child, limit, depth + 1)).ToArray());
        return new JsonObject
        {
            ["name"] = element.Name.LocalName,
            ["namespace"] = element.Name.NamespaceName.Length == 0 ? null : element.Name.NamespaceName,
            ["path"] = PathOf(element),
            ["line"] = ((IXmlLineInfo)element).HasLineInfo() ? ((IXmlLineInfo)element).LineNumber : null,
            ["attributes"] = attributes.Count == 0 ? null : attributes,
            ["text"] = HasOwnText(element) ? element.Value.Trim() : null,
            ["children"] = children,
        };
    }

    private static bool HasOwnText(XElement element)
        => element.Nodes().OfType<XText>().Any(text => text.Value.Trim().Length > 0);

    /** 元素的唯一路径: 同名兄弟按序号区分。 */
    private static string PathOf(XElement element)
    {
        var segments = new List<string>();
        var current = element;
        while (current is not null)
        {
            var siblings = current.Parent?.Elements(current.Name).ToArray() ?? [current];
            segments.Insert(0, siblings.Length > 1
                ? $"{current.Name.LocalName}[{Array.IndexOf(siblings, current)}]"
                : current.Name.LocalName);
            current = current.Parent;
        }

        return $"/{string.Join('/', segments)}";
    }
}
