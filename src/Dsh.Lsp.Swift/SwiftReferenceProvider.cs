using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;

namespace Dsh.Lsp.Swift;

/**
 * 引用按 swiftc 的 decl 指向找: 使用处带 `decl="模块.(file).类型.成员@文件:行:列"`, 目标就是那段位置。
 *
 * 光标落在声明上时, 先从"指向该声明的引用"里反推出同一个目标键, 这样同一个符号的声明与使用能对上。
 */
public sealed class SwiftReferenceProvider(SwiftAnalyzer analyzer) : IReferenceProvider
{
    public string Name => analyzer.Name;

    public async Task<IReadOnlyList<SymbolEdge>> ResolveAsync(
        string rootPath,
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
    {
        if (SwiftSemantics.IsSwift(document.LanguageId) is false)
            return [];
        var path = SwiftPositions.PathOf(document);
        if (path is null)
            return [];
        var root = await analyzer.ParseAsync(path, cancellationToken).ConfigureAwait(false);
        if (root is null)
            return [];
        var point = SwiftPositions.Point(document, range.Start);
        var node = SwiftSemantics.NodeAt(root, point);
        if (node is null)
            return [];

        var target = node.DeclTarget ?? DeclarationTarget(root, node);
        if (target is null)
            return [];

        var cache = new Dictionary<string, LspDocument?>(StringComparer.OrdinalIgnoreCase);
        var source = $"{document.Uri}|{range.Start.Line}:{range.Start.Character}";
        var edges = new List<SymbolEdge>();
        if (Location(document, target, cache) is { } definition)
            edges.Add(new SymbolEdge(source, SymbolEdgeKind.Definition, definition, Name));

        foreach (var candidate in SwiftSemantics.Descendants(root))
        {
            if (!string.Equals(candidate.DeclTarget, target, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!SameFile(candidate.Start.File, path) || !candidate.Start.IsKnown)
                continue;
            edges.Add(new SymbolEdge(
                source,
                SymbolEdgeKind.Reference,
                new LspLocation(document.Uri, SwiftPositions.Range(document, candidate)),
                Name));
        }

        return edges
            .DistinctBy(edge => $"{edge.Kind}|{edge.Target.Uri}|{edge.Target.Range.Start.Line}:{edge.Target.Range.Start.Character}")
            .ToArray();
    }

    /** 声明自己的目标键: 优先用"指向它的引用"给出位置, 否则退回声明起点。 */
    private static string? DeclarationTarget(SwiftNode root, SwiftNode declaration)
    {
        if (!SwiftSemantics.IsDeclaration(declaration.Kind))
            return null;
        if (declaration.Name is { } name)
        {
            foreach (var candidate in SwiftSemantics.Descendants(root))
            {
                if (candidate.Decl is not { } decl || !Names(decl, name))
                    continue;
                if (candidate.DeclTarget is not { } key || !SwiftLocations.TryParse(key, out var point, out _))
                    continue;
                if (!Inside(declaration, point))
                    continue;
                return key;
            }
        }

        return declaration.Start.IsKnown
            ? $"{declaration.Start.File}:{declaration.Start.Line}:{declaration.Start.Column}"
            : null;
    }

    /** `decl` 里的成员名在 `@` 之前, 形如 `模块.(file).类型.成员` 或 `…成员.self`。 */
    private static bool Names(string declaration, string name)
        => declaration.Contains($".{name}@", StringComparison.Ordinal)
            || declaration.Contains($".{name}.", StringComparison.Ordinal);

    private static bool Inside(SwiftNode declaration, SwiftPoint point)
        => SwiftPoint.Compare(point, declaration.Start) >= 0 && SwiftPoint.Compare(point, declaration.End) <= 0;

    private static LspLocation? Location(LspDocument document, string key, Dictionary<string, LspDocument?> cache)
    {
        if (!SwiftLocations.TryParse(key, out var point, out _) || !point.IsKnown)
            return null;
        if (SameFile(point.File, SwiftPositions.PathOf(document)))
        {
            var position = SwiftPositions.Position(document, point);
            return new LspLocation(document.Uri, new LspRange(position, position));
        }

        if (!cache.TryGetValue(point.File, out var target))
        {
            target = Load(point.File);
            cache[point.File] = target;
        }

        if (target is null)
            return null;
        var converted = SourceColumns.ToPosition(target, point.Line - 1, point.Column - 1);
        return new LspLocation(target.Uri, new LspRange(converted, converted));
    }

    private static LspDocument? Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? LspDocument.Create(LspDocumentUri.FromPath(path), "swift", File.ReadAllText(path))
                : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static bool SameFile(string left, string? right)
        => left.Length == 0
            || right is null
            || string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
}
