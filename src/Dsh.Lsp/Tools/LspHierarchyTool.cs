using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Tools;

/** T8 (I9): 调用与类型层级, 按方向展开。 */
internal static class LspHierarchyTool
{
    public const string Name = "lsp_hierarchy";

    private const int DefaultDepth = 1;
    private const int DefaultMaxNodes = 200;

    public static ToolDefinition Definition(LspToolSession session)
        => new()
        {
            Name = Name,
            Description = "Return the call or type hierarchy around one symbol: nodes plus incoming/outgoing call edges or supertype/subtype/implementation edges.",
            Parameters = LspToolSupport.Parameters(
                new JsonObject
                {
                    ["path"] = LspToolSupport.PathParameter(),
                    ["line"] = LspToolSupport.LineParameter(),
                    ["character"] = LspToolSupport.CharacterParameter(),
                    ["kind"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("call", "type"),
                        ["description"] = "call or type; defaults to call.",
                    },
                    ["direction"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray("incoming", "outgoing", "both"),
                        ["description"] = "Defaults to both.",
                    },
                    ["depth"] = LspToolSupport.NumberParameter($"Expansion depth (default {DefaultDepth})."),
                    ["max_nodes"] = LspToolSupport.NumberParameter($"Node budget (default {DefaultMaxNodes})."),
                    ["cursor"] = LspToolSupport.NumberParameter("Offset to continue from, as returned by next."),
                },
                "path"),
            Output = LspToolSupport.Output(),
            Execute = (args, exec) => ExecuteAsync(args, exec, session),
            IsConcurrencySafe = _ => true,
            TimeoutMs = LspToolSupport.DefaultTimeoutMs,
            Disclosure = new ToolDisclosure(
                LspToolSupport.GraphGroup,
                "Return the call or type hierarchy around one symbol."),
        };

    private static async Task<object?> ExecuteAsync(JsonElement args, ToolRunContext exec, LspToolSession session)
    {
        var path = LspToolSession.ResolvePath(args, exec, session);
        var (workspace, _) = session.Resolve(args, exec);
        var snapshot = await workspace.GetSnapshotAsync(path, null, exec.Signal).ConfigureAwait(false);
        var pending = workspace.PendingWork(path);
        var kind = LspJson.String(args, "kind") ?? "call";
        var direction = LspJson.String(args, "direction") ?? "both";
        var maxNodes = Math.Max(1, LspToolSupport.Int(args, "max_nodes", DefaultMaxNodes));
        var cursor = Math.Max(0, LspToolSupport.Int(args, "cursor", 0));
        var hierarchy = await workspace.GetHierarchyAtAsync(path, LspToolSupport.Position(args), null, exec.Signal).ConfigureAwait(false);
        var edges = Filter(hierarchy, kind, direction);
        var (page, more) = LspToolSupport.Page(edges, maxNodes, cursor);
        return new JsonObject
        {
            ["document"] = LspOutlineTool.Document(snapshot),
            ["metadata"] = LspToolSupport.Metadata(
                kind == "type" ? "lsp:typeHierarchy" : "lsp:callHierarchy",
                pending is not null || more,
                pending ?? (more ? "result paginated by max_nodes" : null)),
            ["kind"] = kind,
            ["direction"] = direction,
            ["depth"] = Math.Max(1, LspToolSupport.Int(args, "depth", DefaultDepth)),
            ["nodes"] = new JsonArray(hierarchy.Nodes.Select(node => (JsonNode?)Node(node)).ToArray()),
            ["edges"] = new JsonArray(page.Select((edge, index) => (JsonNode?)new JsonObject
            {
                ["index"] = cursor + index,
                ["from"] = edge.FromId,
                ["kind"] = edge.Kind.ToString(),
                ["target"] = Node(edge.Target),
            }).ToArray()),
            ["total"] = edges.Count,
            ["more"] = more,
            ["next"] = more ? cursor + page.Count : null,
        };
    }

    /** type 层级只留父子类型边; call 层级只留调用边, 两个方向各自可关。 */
    private static IReadOnlyList<HierarchyEdge> Filter(HierarchyGraph graph, string kind, string direction)
        => graph.Edges
            .Where(edge => kind == "type"
                ? edge.Kind is HierarchyEdgeKind.Supertype or HierarchyEdgeKind.Subtype
                : edge.Kind is HierarchyEdgeKind.IncomingCall or HierarchyEdgeKind.OutgoingCall)
            .Where(edge => direction switch
            {
                "incoming" => edge.Kind is HierarchyEdgeKind.IncomingCall or HierarchyEdgeKind.Supertype,
                "outgoing" => edge.Kind is HierarchyEdgeKind.OutgoingCall or HierarchyEdgeKind.Subtype,
                _ => true,
            })
            .ToArray();

    private static JsonObject Node(HierarchyNode node)
        => new()
        {
            ["id"] = node.Id,
            ["name"] = node.Name,
            ["kind"] = node.Kind,
            ["uri"] = node.Uri,
            ["range"] = LspToolSupport.Range(node.Range),
            ["selectionRange"] = LspToolSupport.Range(node.SelectionRange),
        };
}
