using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Catalog;
using Dsh.Lsp.Toolchain;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/**
 * 一次插件装配内共享的工作区缓存。
 *
 * 十一个工具都按 (root, provider 版本) 复用同一个 LspWorkspace; provider 变化时整体重建,
 * 因为已建立的会话带着旧的 provider, 继续用会读到上一套 adapter 的结果。
 *
 * 每个工作区背后是真实的语言服务器进程, 因此缓存有上限: 挨个工程问遍二十门语言时,
 * JVM 系服务器各占数百 MB, 不淘汰就会把机器内存吃光 (实测 15 GB 机器上 JVM 直接 OOM 退出)。
 */
internal sealed class LspToolSession : IDisposable
{
    private const int MaxIdleWorkspaces = 4;
    private static readonly TimeSpan IdleBeforeEviction = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, Entry> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly LspProviderRegistry? _providers;
    private readonly ConcurrentQueue<string> _promotedBeforeWarmup = new();
    private readonly Lock _warmupGate = new();
    private LspWarmup? _warmup;
    private int _disposed;

    private sealed class Entry(LspWorkspace workspace)
    {
        private long _lastUsed = Environment.TickCount64;

        public LspWorkspace Workspace { get; } = workspace;

        public void Touch() => Interlocked.Exchange(ref _lastUsed, Environment.TickCount64);

        public bool IdleFor(TimeSpan span) => Environment.TickCount64 - Interlocked.Read(ref _lastUsed) > span.TotalMilliseconds;
    }

    public LspToolSession(LspProviderRegistry? providers)
    {
        _providers = providers;
        if (providers is not null)
            providers.Changed += Reset;
    }

    public static string LanguageOf(string path)
        => LanguageCatalog.FindByPath(path)?.Id ?? "unknown";

    /** 当前对外暴露的工具名: 由 surface 注入, 免得 capabilities 再拼一份清单。 */
    public Func<IReadOnlyList<string>>? ToolNames { get; set; }

    /** 传给 workspace 的是目录: 会话按工作区根建立, 文件路径单独进 LSP 请求。 */
    public (LspWorkspace Workspace, string Root) Resolve(JsonElement args, LspToolCall call)
    {
        var root = call.Root(args);
        return (WorkspaceFor(root), root);
    }

    /** 按工作区根取缓存的容器: 预热与工具调用必须落在同一个实例上, 否则会起第二份服务器进程。 */
    public LspWorkspace WorkspaceFor(string root)
    {
        // 缓存键带 provider 版本, 但工作区根必须是纯目录: 把键当根会让服务器的工作目录带 "|0" 后缀。
        var key = $"{root}|{_providers?.Version ?? 0}";
        var entry = _workspaces.GetOrAdd(key, static (_, state) => new Entry(Create(state.Root, state.Providers)), (Root: root, Providers: _providers));
        entry.Touch();
        EvictIdle(key);
        // 真实请求给出真正的项目根: 到这里才可能知道该预热谁。
        StartWarmup(root);
        return entry.Workspace;
    }

    /** 真实调用命中的语言插到预热队首; 预热还没起来时先记着, 起来后立刻补上。 */
    public void Promote(string language)
    {
        if (string.Equals(language, "unknown", StringComparison.OrdinalIgnoreCase))
            return;
        if (Volatile.Read(ref _warmup) is { } warmup)
            warmup.Promote(language);
        else
            _promotedBeforeWarmup.Enqueue(language);
    }

    /** 端点起来或首个请求给出根时开始预热: 首个请求要付的会话冷启动成本在这里提前付掉。 */
    public void StartWarmup(string root)
    {
        if (Volatile.Read(ref _warmup) is not null)
            return;
        lock (_warmupGate)
        {
            if (_warmup is not null || Volatile.Read(ref _disposed) != 0)
                return;
            _warmup = LspWarmup.Start(this, root);
            if (_warmup is null)
                return;
            while (_promotedBeforeWarmup.TryDequeue(out var language))
                _warmup.Promote(language);
        }
    }

    public async Task WarmAsync(string root, string languageId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await WorkspaceFor(root).WarmAsync(languageId, cancellationToken).ConfigureAwait(false);
    }

    private static LspWorkspace Create(string root, LspProviderRegistry? providers)
    {
        var snapshot = providers?.Snapshot();
        return new LspWorkspace(
            root,
            syntaxTreeProvider: snapshot?.SyntaxTree,
            structuredTypeProvider: snapshot?.StructuredType,
            flowProvider: snapshot?.Flow,
            declarationProvider: snapshot?.Declarations,
            referenceProvider: snapshot?.References,
            zoneProvider: snapshot?.Zone);
    }

    /**
     * 只淘汰「够久没用过」的工作区, 且要留出余量: 淘汰一个正在被并发调用使用的工作区会让
     * 那次调用失败, 所以宁可多留几个也不动刚用过的那些。
     */
    private void EvictIdle(string currentKey)
    {
        if (_workspaces.Count <= MaxIdleWorkspaces + 1)
            return;
        foreach (var (key, entry) in _workspaces)
        {
            if (_workspaces.Count <= MaxIdleWorkspaces)
                break;
            if (string.Equals(key, currentKey, StringComparison.OrdinalIgnoreCase) || !entry.IdleFor(IdleBeforeEviction))
                continue;
            if (_workspaces.TryRemove(key, out var removed))
                Dispose(removed.Workspace);
        }
    }

    private static void Dispose(LspWorkspace workspace)
    {
        // 淘汰发生在工具调用路径上, 不能同步等关闭握手: 关掉会话本身即可, 进程随会话退出。
        _ = Task.Run(async () =>
        {
            try
            {
                await workspace.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 淘汰失败不影响正在返回的结果, 进程退出时会一并回收。
            }
        });
    }

    /**
     * 该语言有没有编译期语义来源; tree-sitter 只给结构, 不算。
     *
     * Rust 的实现只注册工具而不注册 provider (它走 rust-analyzer 的私有请求),
     * 所以 rust-analyzer 在场时由工具自己回答。
     */
    public bool HasCompilerSemantics(string language)
        => string.Equals(language, "rust", StringComparison.OrdinalIgnoreCase)
            ? RustToolchain.Available()
            : _providers?.HasCompilerSemantics(language) == true;

    public JsonArray Adapters(string language)
    {
        var adapters = _providers?.AdaptersFor(language) ?? [];
        return new JsonArray(adapters.Select(adapter => (JsonNode?)adapter).ToArray());
    }

    /** 该语言的分析器用了哪一份工具链, 以及从哪一层找到的。 */
    public JsonArray Toolchains(string language)
    {
        var descriptors = _providers?.ToolchainsFor(language) ?? [];
        return new JsonArray(descriptors.Select(descriptor => (JsonNode?)ToolchainReport.Json(descriptor)).ToArray());
    }

    /** 语言族建工具失败的原因; 正常情况下是空数组。 */
    public JsonArray ToolFailures()
    {
        var failures = _providers?.Failures ?? [];
        return new JsonArray(failures.Select(failure => (JsonNode?)failure).ToArray());
    }
    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        _warmup?.Dispose();
        _warmup = null;
        if (_providers is not null)
            _providers.Changed -= Reset;
        Reset();
    }

    private void Reset()
    {
        foreach (var entry in _workspaces.Values)
            entry.Workspace.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _workspaces.Clear();
    }
}
