using Dsh.Agent;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.TreeSitter;
using Dsh.Runtime;

namespace Dsh.Lsp;

public sealed record LspProviderSnapshot(
    ISyntaxTreeProvider? SyntaxTree,
    IStructuredTypeProvider? StructuredType,
    IFlowProvider? Flow,
    IDeclarationProvider? Declarations,
    IReferenceProvider? References,
    IZoneProvider? Zone);

public sealed class LspProviderRegistry(Context ctx) : Service(ctx, ServiceName)
{
    public const string ServiceName = "lspProviders";

    private sealed record Entry(
        string Source,
        ISyntaxTreeProvider? SyntaxTree,
        IStructuredTypeProvider? StructuredType,
        IFlowProvider? Flow,
        IDeclarationProvider? Declarations,
        IReferenceProvider? References,
        IZoneProvider? Zone,
        IReadOnlyList<string> LanguageIds,
        int Priority);

    private readonly List<Entry> _entries = [];
    private readonly List<ILanguageToolProvider> _languages = [];
    private long _version;

    public event Action? Changed;

    public long Version => Volatile.Read(ref _version);

    public IDisposable Register(
        string source,
        ISyntaxTreeProvider? syntaxTree = null,
        IStructuredTypeProvider? structuredType = null,
        IFlowProvider? flow = null,
        IDeclarationProvider? declarations = null,
        IReferenceProvider? references = null,
        IZoneProvider? zone = null,
        IReadOnlyList<string>? languageIds = null,
        int priority = 0)
    {
        var entry = new Entry(
            source,
            syntaxTree,
            structuredType,
            flow,
            declarations,
            references,
            zone,
            languageIds ?? [],
            priority);
        _entries.Add(entry);
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return new Subscription(() =>
        {
            if (_entries.Remove(entry))
            {
                Interlocked.Increment(ref _version);
                Changed?.Invoke();
            }
        });
    }

    public LspProviderSnapshot Snapshot()
    {
        var ordered = _entries.OrderByDescending(entry => entry.Priority).ToArray();
        var syntax = ordered
            .Select(entry => entry.SyntaxTree is null
                ? null
                : new ScopedSyntaxTreeProvider(entry.SyntaxTree, entry.LanguageIds) as ISyntaxTreeProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .ToArray();
        var types = ordered
            .Select(entry => entry.StructuredType is null
                ? null
                : new ScopedTypeProvider(entry.StructuredType, entry.LanguageIds) as IStructuredTypeProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .ToArray();
        var flows = ordered
            .Select(entry => entry.Flow is null
                ? null
                : new ScopedFlowProvider(entry.Flow, entry.LanguageIds) as IFlowProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .ToArray();
        var declarations = ordered
            .Select(entry => entry.Declarations is null
                ? null
                : new ScopedDeclarationProvider(entry.Declarations, entry.LanguageIds) as IDeclarationProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .ToArray();
        var references = ordered
            .Select(entry => entry.References is null
                ? null
                : new ScopedReferenceProvider(entry.References, entry.LanguageIds) as IReferenceProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .ToArray();
        var zones = ordered
            .Select(entry => entry.Zone is null
                ? null
                : new ScopedZoneProvider(entry.Zone, entry.LanguageIds) as IZoneProvider)
            .Where(provider => provider is not null)
            .Select(provider => provider!)
            .ToArray();
        return new LspProviderSnapshot(
            syntax.Length == 0 ? null : new CompositeSyntaxTreeProvider(syntax),
            types.Length == 0 ? null : new CompositeTypeProvider(types),
            flows.Length == 0 ? null : new CompositeFlowProvider(flows),
            declarations.Length == 0 ? null : new CompositeDeclarationProvider(declarations),
            references.Length == 0 ? null : new CompositeReferenceProvider(references),
            zones.Length == 0 ? null : new CompositeZoneProvider(zones));
    }

    /** 覆盖该语言的 adapter 名; 空 list 表示这一层只有 server 数据。 */
    public IReadOnlyList<string> AdaptersFor(string language)
        => EntriesFor(language)
            .Select(entry => entry.Source)
            .ToArray();

    /**
     * 该语言有没有「编译器/分析器级」的语义来源。
     *
     * 只有语法树能力的来源 (tree-sitter) 不算: 它给的是结构, 不是绑定与类型,
     * 那正是 B 档的定义。这里按 provider 能力判定, 不按来源名字猜。
     */
    public bool HasCompilerSemantics(string language)
        => EntriesFor(language).Any(entry => entry.StructuredType is not null
            || entry.Flow is not null
            || entry.Declarations is not null
            || entry.References is not null);

    private IEnumerable<Entry> EntriesFor(string language)
        => _entries
            .Where(entry => entry.LanguageIds.Count == 0
                || entry.LanguageIds.Contains(language, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.Priority);

    /**
     * 语言专属工具族: 由 adapter 连同 provider 一起注册。
     *
     * 同一门语言后注册者胜出: C 档 adapter 在 Dsh.Lsp 之后加载, 于是天然盖住 B 档 profile;
     * adapter 缺席时 B 档 profile 原地生效。
     */
    public IDisposable RegisterLanguage(ILanguageToolProvider provider)
    {
        var displaced = _languages
            .Where(registered => registered.Profile.LanguageId.Equals(
                provider.Profile.LanguageId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var registered in displaced)
            _languages.Remove(registered);
        _languages.Add(provider);
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return new Subscription(() =>
        {
            if (_languages.Remove(provider))
            {
                _languages.AddRange(displaced);
                Interlocked.Increment(ref _version);
                Changed?.Invoke();
            }
        });
    }

    public IReadOnlyList<LanguageInfoProfile> LanguageProfiles
        => _languages.Select(provider => provider.Profile).ToArray();

    /** 已注册语言专属工具族的工具定义; 每个 adapter 只按自己的 profile 出工具。 */
    public IReadOnlyList<ToolDefinition> LanguageTools
        => _languages.SelectMany(provider => provider.CreateTools()).ToArray();

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
