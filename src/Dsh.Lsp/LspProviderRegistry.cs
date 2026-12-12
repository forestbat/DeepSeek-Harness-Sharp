using Dsh.Lsp.Analysis;
using Dsh.Lsp.Toolchain;
using Dsh.Lsp.Tools;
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
    private readonly List<ToolchainDescriptor> _toolchains = [];
    private readonly List<(string Language, string Error)> _failures = [];

    /** adapter 插件并行激活, 而端点会在请求线程上枚举这些集合: 读写都在这把锁下取快照。 */
    private readonly Lock _sync = new();
    private long _version;

    public event Action? Changed;

    public long Version => Volatile.Read(ref _version);

    /** 语言族里建工具失败的原因(每个 adapter 一条): 一个坏 adapter 只让自己的工具缺席, 不该拖垮整份清单。 */
    public IReadOnlyList<string> Failures
        => Copy(_failures).Select(failure => $"{failure.Language}: {failure.Error}").ToArray();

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
        lock (_sync)
            _entries.Add(entry);
        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return new Subscription(() =>
        {
            lock (_sync)
            {
                if (!_entries.Remove(entry))
                    return;
            }

            Interlocked.Increment(ref _version);
            Changed?.Invoke();
        });
    }

    public LspProviderSnapshot Snapshot()
    {
        Entry[] ordered;
        lock (_sync)
            ordered = _entries.OrderByDescending(entry => entry.Priority).ToArray();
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
     * 该语言有没有编译期语义来源(绑定、类型、引用)。
     *
     * 只有语法树能力的来源 (tree-sitter) 不算: 它给的是结构, 不是绑定与类型。
     * 这里按 provider 能力判定, 不按来源名字猜。
     */
    public bool HasCompilerSemantics(string language)
        => EntriesFor(language).Any(entry => entry.StructuredType is not null
            || entry.Flow is not null
            || entry.Declarations is not null
            || entry.References is not null);

    /** 登记某个分析器用的工具链: 找到的是哪一份、从哪一层找到的; 不可用时给缺失原因。 */
    public IDisposable Describe(ToolchainDescriptor descriptor)
    {
        lock (_sync)
        {
            _toolchains.RemoveAll(existing => string.Equals(existing.Role, descriptor.Role, StringComparison.Ordinal));
            _toolchains.Add(descriptor);
        }

        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return new Subscription(() =>
        {
            lock (_sync)
            {
                if (!_toolchains.Remove(descriptor))
                    return;
            }

            Interlocked.Increment(ref _version);
            Changed?.Invoke();
        });
    }

    /** 该语言的分析器用了哪些工具链; 未注册分析器的语言返回空。 */
    public IReadOnlyList<ToolchainDescriptor> ToolchainsFor(string language)
        => Copy(_toolchains)
            .Where(descriptor => descriptor.LanguageIds.Count == 0
                || descriptor.LanguageIds.Contains(language, StringComparer.OrdinalIgnoreCase))
            .ToArray();

    private Entry[] EntriesFor(string language)
        => Copy(_entries)
            .Where(entry => entry.LanguageIds.Count == 0
                || entry.LanguageIds.Contains(language, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(entry => entry.Priority)
            .ToArray();

    /**
     * 语言专属工具族: 由 adapter 连同 provider 一起注册。
     *
     * 同一门语言后注册者胜出: 编译器 adapter 在 Dsh.Lsp 之后加载, 于是盖住服务器档 profile;
     * adapter 缺席时服务器档 profile 原地生效。
     */
    public IDisposable RegisterLanguage(ILanguageToolProvider provider)
    {
        ILanguageToolProvider[] displaced;
        lock (_sync)
        {
            displaced = _languages
                .Where(registered => registered.Profile.LanguageId.Equals(
                    provider.Profile.LanguageId, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            foreach (var registered in displaced)
                _languages.Remove(registered);
            _languages.Add(provider);
        }

        Interlocked.Increment(ref _version);
        Changed?.Invoke();
        return new Subscription(() =>
        {
            lock (_sync)
            {
                if (!_languages.Remove(provider))
                    return;
                _languages.AddRange(displaced);
            }

            Interlocked.Increment(ref _version);
            Changed?.Invoke();
        });
    }

    public IReadOnlyList<LanguageInfoProfile> LanguageProfiles
        => Copy(_languages).Select(provider => provider.Profile).ToArray();

    /** 已注册语言专属工具族的工具定义; 每个 adapter 只按自己的 profile 出工具。 */
    public IReadOnlyList<LspTool> LanguageTools
    {
        get
        {
            var tools = new List<LspTool>();
            var failures = new List<(string Language, string Error)>();
            foreach (var provider in Copy(_languages))
            {
                try
                {
                    tools.AddRange(provider.CreateTools());
                }
                catch (Exception error)
                {
                    failures.Add((provider.Profile.LanguageId, error.Message));
                }
            }

            lock (_sync)
            {
                _failures.Clear();
                _failures.AddRange(failures);
            }

            return tools;
        }
    }

    /** 先取快照再枚举: 调用方与并行注册的 adapter 插件不能直接共享同一份列表。 */
    private T[] Copy<T>(List<T> items)
    {
        lock (_sync)
            return [.. items];
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
