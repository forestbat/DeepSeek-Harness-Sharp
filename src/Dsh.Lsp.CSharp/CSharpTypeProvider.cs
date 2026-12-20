using Dsh.Lsp.Client;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynSyntaxNode = Microsoft.CodeAnalysis.SyntaxNode;

namespace Dsh.Lsp.CSharp;

/** 成员展开的范围: 展开几层嵌套成员表、要不要带继承来的成员。由调用方给, 不在地毯式的默认值里写死上限。 */
public sealed record TypeExpansion(int MemberDepth = 1, bool IncludeInherited = false);

public sealed class CSharpTypeProvider : IStructuredTypeProvider
{
    private const int MaxMembers = 100;

    public string Name => "roslyn-csharp-types";

    public Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        CancellationToken cancellationToken = default)
        => ResolveAsync(document, range, new TypeExpansion(), cancellationToken);

    public async Task<TypeExpression?> ResolveAsync(
        LspDocument document,
        LspRange range,
        TypeExpansion expansion,
        CancellationToken cancellationToken = default)
    {
        if (!document.LanguageId.Equals("csharp", StringComparison.OrdinalIgnoreCase)
            && !document.LanguageId.Equals("c#", StringComparison.OrdinalIgnoreCase))
            return null;

        var tree = CSharpSyntaxTree.ParseText(document.Text, cancellationToken: cancellationToken);
        var root = tree.GetRoot(cancellationToken);
        var start = document.OffsetAt(range.Start);
        var end = Math.Max(start, document.OffsetAt(range.End));
        var node = root.FindNode(TextSpan.FromBounds(start, end), getInnermostNodeForTie: true);
        CSharpCompilation compilation;
        if (LspDocumentUri.TryGetPath(document.Uri, out var path) && File.Exists(path))
        {
            try
            {
                var context = await CSharpProjectContext.LoadAsync(
                    Path.GetDirectoryName(Path.GetFullPath(path))!,
                    cancellationToken).ConfigureAwait(false);
                compilation = context.CreateCompilation(tree);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                compilation = LocalCompilation(tree);
            }
        }
        else
        {
            compilation = LocalCompilation(tree);
        }
        var model = compilation.GetSemanticModel(tree);
        var symbolInfo = model.GetSymbolInfo(node, cancellationToken);
        var symbol = symbolInfo.Symbol
            ?? model.GetDeclaredSymbol(node, cancellationToken)
            ?? model.GetSymbolInfo(node.Parent ?? node, cancellationToken).Symbol;
        var (type, declared) = symbol switch
        {
            ILocalSymbol local => (local.Type, false),
            IFieldSymbol field => (field.Type, true),
            IPropertySymbol property => (property.Type, true),
            IParameterSymbol parameter => (parameter.Type, true),
            IMethodSymbol method => (method.ReturnType, true),
            INamedTypeSymbol named => (named, true),
            _ => (model.GetTypeInfo(node, cancellationToken).Type, false),
        };
        var expression = Type(type, declared, expansion.MemberDepth, expansion.IncludeInherited, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));
        if (expression is not null && symbol is IMethodSymbol methodSymbol)
        {
            expression = expression with
            {
                OverloadSignatures = methodSymbol.ContainingType?
                    .GetMembers(methodSymbol.Name)
                    .OfType<IMethodSymbol>()
                    .Select(candidate => candidate.ToDisplayString())
                    .ToArray(),
            };
        }

        if (expression is not null && symbolInfo.CandidateSymbols.Length > 0)
        {
            var candidates = symbolInfo.CandidateSymbols
                .OfType<IMethodSymbol>()
                .Select(candidate => candidate.ToDisplayString())
                .ToArray();
            if (candidates.Length > 0)
                expression = expression with { OverloadSignatures = candidates };
        }

        if (expression is not null && type is not null)
            expression = expression with { Conversions = Conversions(compilation, type) };

        return expression;
    }

    /**
     * 可转换到的目标与转换种类, 连同类型自己声明的转换运算符: 只给名字时调用方看不出是多少种转换、从哪来。
     */
    private static IReadOnlyList<string> Conversions(CSharpCompilation compilation, ITypeSymbol type)
    {
        var conversions = new List<string>();
        foreach (var special in new[]
        {
            SpecialType.System_Object,
            SpecialType.System_String,
            SpecialType.System_Boolean,
            SpecialType.System_Char,
            SpecialType.System_SByte,
            SpecialType.System_Byte,
            SpecialType.System_Int16,
            SpecialType.System_UInt16,
            SpecialType.System_Int32,
            SpecialType.System_UInt32,
            SpecialType.System_Int64,
            SpecialType.System_UInt64,
            SpecialType.System_Decimal,
            SpecialType.System_Single,
            SpecialType.System_Double,
        })
        {
            var target = compilation.GetSpecialType(special);
            var conversion = compilation.ClassifyConversion(type, target);
            if (conversion.Exists && !conversion.IsIdentity)
                conversions.Add($"{target.ToDisplayString()} ({Kind(conversion)})");
        }

        if (type is not INamedTypeSymbol owner)
            return conversions;
        foreach (var @interface in owner.Interfaces)
            conversions.Add($"{@interface.ToDisplayString()} (implicit interface)");
        foreach (var method in owner.GetMembers().OfType<IMethodSymbol>().Where(candidate => candidate.MethodKind == MethodKind.Conversion))
        {
            conversions.Add(method.Name == "op_Implicit"
                ? $"{method.ReturnType.ToDisplayString()} (user-defined implicit)"
                : $"{method.ReturnType.ToDisplayString()} (user-defined explicit)");
        }

        return conversions;
    }

    private static string Kind(Conversion conversion)
        => conversion.IsUserDefined ? "user-defined" : conversion.IsImplicit ? "implicit" : "explicit";

    /**
     * 类型表达式的展开。
     *
     * visiting 是当前展开路径上的类型: 自引用类型 (Node -> Node? Next) 再展开成员就会无限递归,
     * 实测能把进程的栈打穿(0xc00000fd), 所以环上的类型只给名字摘要。
     */
    private static TypeExpression? Type(
        ITypeSymbol? type,
        bool declared,
        int memberDepth,
        bool includeInherited,
        HashSet<ITypeSymbol> visiting)
    {
        if (type is null)
            return null;
        var display = type.ToDisplayString();
        if (type is IArrayTypeSymbol array)
            return new TypeExpression(
                display,
                TypeExpressionKind.Array,
                Element: Type(array.ElementType, false, memberDepth, includeInherited, visiting),
                IsDeclared: declared,
                IsInferred: !declared);
        if (type is IPointerTypeSymbol pointer)
            return new TypeExpression(
                display,
                TypeExpressionKind.Pointer,
                Element: Type(pointer.PointedAtType, false, memberDepth, includeInherited, visiting),
                IsDeclared: declared,
                IsInferred: !declared);
        if (type is INamedTypeSymbol named)
        {
            if (named.SpecialType != SpecialType.None)
                return new TypeExpression(display, TypeExpressionKind.Primitive, display, IsDeclared: declared, IsInferred: !declared);
            if (named.IsTupleType)
                return new TypeExpression(
                    display,
                    TypeExpressionKind.Tuple,
                    Elements: named.TupleElements
                        .Select(element => Type(element.Type, false, memberDepth, includeInherited, visiting))
                        .OfType<TypeExpression>()
                        .ToArray(),
                    IsDeclared: declared,
                    IsInferred: !declared);
            if (named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                return new TypeExpression(
                    display,
                    TypeExpressionKind.Nullable,
                    Element: Type(named.TypeArguments[0], false, memberDepth, includeInherited, visiting),
                    IsNullable: true,
                    IsDeclared: declared,
                    IsInferred: !declared);
            var kind = named.TypeArguments.Length > 0 ? TypeExpressionKind.Generic : TypeExpressionKind.Named;
            var summary = new TypeExpression(
                display,
                kind,
                named.Name,
                IsNullable: named.NullableAnnotation == NullableAnnotation.Annotated,
                IsDeclared: declared,
                IsInferred: !declared);
            if (!visiting.Add(named))
                return summary;
            try
            {
                return summary with
                {
                    Arguments = named.TypeArguments.Length == 0
                        ? null
                        : named.TypeArguments
                            .Select(argument => Type(argument, false, memberDepth, includeInherited, visiting))
                            .OfType<TypeExpression>()
                            .ToArray(),
                    Members = memberDepth > 0
                        ? Members(named, memberDepth - 1, includeInherited, visiting)
                        : null,
                };
            }
            finally
            {
                visiting.Remove(named);
            }
        }

        return new TypeExpression(display, TypeExpressionKind.Primitive, type.Name, IsDeclared: declared, IsInferred: !declared);
    }

    /** 成员表: 默认只列自身声明; includeInherited 时沿基类往上找, 派生类已声明的同名成员不重复出现。 */
    private static IReadOnlyList<TypeMember>? Members(
        INamedTypeSymbol named,
        int memberDepth,
        bool includeInherited,
        HashSet<ITypeSymbol> visiting)
    {
        var members = new List<TypeMember>();
        var declaredNames = new HashSet<string>(StringComparer.Ordinal);
        var current = named;
        var own = true;
        while (current is not null)
        {
            var levelNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in current.GetMembers())
            {
                if (IsNoise(member) || !own && declaredNames.Contains(member.Name))
                    continue;
                levelNames.Add(member.Name);
                members.Add(new TypeMember(
                    member.Name,
                    member.Kind.ToString(),
                    Type(MemberType(member), false, memberDepth, includeInherited, visiting)));
                if (members.Count >= MaxMembers)
                    return members;
            }

            declaredNames.UnionWith(levelNames);
            own = false;
            if (!includeInherited)
                break;
            current = current.BaseType;
            if (current is null || current.SpecialType == SpecialType.System_Object)
                break;
        }

        return members;
    }

    /** 编译器合成的成员与属性访问器不是调用方要看的成员表。 */
    private static bool IsNoise(ISymbol member)
        => member.IsImplicitlyDeclared
            || member.Name.Length == 0
            || member.Name.Contains('<', StringComparison.Ordinal)
            || member is IMethodSymbol
            {
                MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet
                    or MethodKind.EventAdd or MethodKind.EventRemove or MethodKind.EventRaise,
            };

    private static ITypeSymbol? MemberType(ISymbol member)
        => member switch
        {
            IFieldSymbol field => field.Type,
            IPropertySymbol property => property.Type,
            IEventSymbol @event => @event.Type,
            INamedTypeSymbol nested => nested,
            _ => null,
        };

    private static IReadOnlyList<MetadataReference> References()
    {
        var paths = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string)?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            ?? [typeof(object).Assembly.Location];
        return paths.Select(path => MetadataReference.CreateFromFile(path)).ToArray();
    }

    private static CSharpCompilation LocalCompilation(SyntaxTree tree)
        => CSharpCompilation.Create(
            "Dsh.Lsp.CSharpProbe",
            [tree],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
}
