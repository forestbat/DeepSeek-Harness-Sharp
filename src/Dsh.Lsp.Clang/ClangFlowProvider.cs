using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Clang;

/**
 * 语句级控制流: 分支与循环的边按 clang AST 的真实结构连出来。
 *
 * clang 自己的 CFG 只在分析器插件里以文本 dump 暴露, 解析文本比解析 AST 更脆;
 * 所以这里明确给的是语句级 CFG, 不冒充 clang 的块级 CFG。
 */
public sealed class ClangFlowProvider(ClangAnalyzer analyzer) : IFlowProvider
{
    private static readonly HashSet<string> BranchKinds = new(StringComparer.Ordinal)
    {
        "IfStmt",
        "WhileStmt",
        "ForStmt",
        "CXXForRangeStmt",
        "DoStmt",
        "SwitchStmt",
        "ConditionalOperator",
    };

    private static readonly HashSet<string> ExitKinds = new(StringComparer.Ordinal)
    {
        "ReturnStmt",
        "CXXThrowExpr",
        "GotoStmt",
        "BreakStmt",
        "ContinueStmt",
    };

    public string Name => analyzer.Name;

    public async Task<FlowGraph?> BuildAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (!ClangSemantics.IsC(document.LanguageId) && !ClangSemantics.IsCpp(document.LanguageId))
            return null;
        var path = ClangPositions.PathOf(document);
        if (path is null)
            return null;
        var root = await analyzer.ParseAsync(path, cancellationToken).ConfigureAwait(false);
        if (root is null)
            return null;

        var node = ClangSemantics.NodeAt(root, ClangPositions.Offset(document, range.Start));
        if (node is null)
            return null;
        var function = ClangSemantics.Find(root, candidate =>
            candidate.Kind is "FunctionDecl" or "CXXMethodDecl" or "CXXConstructorDecl" or "LambdaExpr"
            && Contains(candidate, node));
        if (function is null)
            return null;
        var body = function.Children.FirstOrDefault(child => child.Kind == "CompoundStmt");
        if (body is null)
            return null;

        var nodes = new List<FlowNode>();
        var edges = new List<FlowEdge>();
        var entry = Add(nodes, "Entry", null, document);
        var exit = Add(nodes, "Exit", null, document);
        var open = Walk(body, [entry], nodes, edges, document);
        foreach (var from in open)
            edges.Add(new FlowEdge(from, exit, "flow"));

        return new FlowGraph(
            entry,
            exit,
            nodes,
            edges,
            Variables(document, function));
    }

    private static bool Contains(ClangNode candidate, ClangNode node)
        => candidate.Offset is { } start && node.Offset is { } offset
            && start <= offset && (candidate.EndOffset ?? start) >= offset;

    private static int Add(List<FlowNode> nodes, string kind, ClangNode? node, LspDocument document)
    {
        var id = nodes.Count;
        nodes.Add(new FlowNode(
            id,
            kind,
            node is null ? null : [new FlowOperation("Statement", ClangPositions.Range(document, node), false)]));
        return id;
    }

    /** 返回还能继续到后继的节点 id 列表; 空表示这条路径已经终止。 */
    private static List<int> Walk(ClangNode node, List<int> incoming, List<FlowNode> nodes, List<FlowEdge> edges, LspDocument document)
    {
        if (node.Kind == "CompoundStmt")
        {
            var current = incoming;
            foreach (var child in node.Children)
            {
                if (current.Count == 0)
                    return [];
                current = Walk(child, current, nodes, edges, document);
            }

            return current;
        }

        var kind = ExitKinds.Contains(node.Kind)
            ? "Exit"
            : BranchKinds.Contains(node.Kind)
                ? "Branch"
                : "Statement";
        var id = Add(nodes, kind, node, document);
        foreach (var from in incoming)
            edges.Add(new FlowEdge(from, id, "flow"));
        if (kind == "Exit")
            return [];
        if (kind != "Branch")
            return [id];

        // 分支节点: 条件为真与为假各一条出边, 两条路径都从这里继续。
        var gathered = new List<int>();
        foreach (var child in node.Children)
        {
            if (child.Kind == "CompoundStmt" || BranchKinds.Contains(child.Kind) || ExitKinds.Contains(child.Kind)
                || child.Kind is "DeclStmt" or "CXXTryStmt")
                gathered.AddRange(Walk(child, [id], nodes, edges, document));
        }

        return gathered.Count == 0 ? [id] : gathered;
    }

    /** def-use 来自 AST 里的声明与引用节点: 名字相同但指向不同声明的不会合并。 */
    private static IReadOnlyList<FlowVariable> Variables(LspDocument document, ClangNode function)
    {
        var byName = new Dictionary<string, (List<LspRange> Definitions, List<LspRange> Uses)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var node in ClangSemantics.Descendants(function))
        {
            var isDeclaration = node.Kind is "VarDecl" or "ParmVarDecl";
            var isUse = node.Kind is "DeclRefExpr" or "MemberExpr";
            if (!isDeclaration && !isUse)
                continue;
            if (node.Name is not { Length: > 0 } name)
                continue;
            if (!byName.TryGetValue(name, out var entry))
            {
                entry = ([], []);
                byName[name] = entry;
                order.Add(name);
            }

            var range = ClangPositions.Range(document, node);
            if (isDeclaration)
                entry.Definitions.Add(range);
            else
                entry.Uses.Add(range);
        }

        return order
            .Select(name => new FlowVariable(name, byName[name].Definitions, byName[name].Uses))
            .ToArray();
    }
}
