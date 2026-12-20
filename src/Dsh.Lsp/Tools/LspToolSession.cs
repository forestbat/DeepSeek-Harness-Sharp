using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Catalog;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Toolchain;
using Dsh.Lsp.Workspace;

namespace Dsh.Lsp.Tools;

/**
 * 一次插件装配内共享的工作区缓存。
 *
 * 十一个工具都按 (root, provider 版本) 复用同一个 LspWorkspace; provider 变化时整体重建,
 * 因为已建立的会话带着旧的 provider, 继续用会读到上一套 adapter 的结果。
 *
 * 每个工作区背后是真实的语言服务器进程, 因此缓存有容量上限: 挨个工程问遍二十门语言时,
 * JVM 系服务器各占数百 MB, 不淘汰就会把机器内存吃光 (实测 15 GB 机器上 JVM 直接 OOM 退出)。
 * 淘汰只在超过容量时按最久未用做一次, 不按空闲计时: 隔两小时回来接着用同一个工作区仍然命中缓存。
 */
internal sealed class LspToolSession : IDisposable
{
    private readonly ConcurrentDictionary<string, Entry> _workspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly LspProviderRegistry? _providers;
    private readonly LspLimits _limits;
    private readonly ConcurrentQueue<string> _promotedBeforeWarmup = new();
    private readonly Lock _warmupGate = new();
    private LspWarmup? _warmup;
    private long _clock;
    private int _disposed;

    private sealed class Entry(LspWorkspace workspace)
    {
        private long _lastUsed;

        public LspWorkspace Workspace { get; } = workspace;

        public long LastUsed => Interlocked.Read(ref _lastUsed);

        public void Touch(long tick) => Interlocked.Exchange(ref _lastUsed, tick);
    }

    public LspToolSession(LspProviderRegistry? providers, LspLimits? limits = null)
    {
        _providers = providers;
        _limits = limits ?? new LspLimits();
        if (providers is not null)
            providers.Changed += Reset;
    }

    public static string LanguageOf(string path)
        => LanguageCatalog.FindByPath(path)?.Id ?? "unknown";

    /** 当前装配的容量上限: 来自 settings.yaml 的插件参数, capabilities 把它报给调用方。 */
    public LspLimits Limits => _limits;

    /** 当前对外暴露的工具名: 由 surface 注入, 免得 capabilities 再拼一份清单。 */
    public Func<IReadOnlyList<string>>? ToolNames { get; set; }

    /** 传给 workspace 的是目录: 会话按工作区根建立, 文件路径单独进 LSP 请求。 */
    public (LspWorkspace Workspace, string Root) Resolve(JsonElement args, LspToolCall call)
    {
        var root = call.Root(args);
        // 所有核心工具都在这里经过: 按真实请求的语言做需求预热, 不再预先拉起仓库里所有语言。
        var language = LspJson.String(args, "language")
            ?? (LspJson.String(args, "path") is { Length: > 0 } path ? LanguageOf(path) : null);
        if (language is not null)
            Promote(language);
        return (WorkspaceFor(root), root);
    }

    /** 按工作区根取缓存的容器: 预热与工具调用必须落在同一个实例上, 否则会起第二份服务器进程。 */
    public LspWorkspace WorkspaceFor(string root)
    {
        // 缓存键带 provider 版本, 但工作区根必须是纯目录: 把键当根会让服务器的工作目录带 "|0" 后缀。
        var key = $"{root}|{_providers?.Version ?? 0}";
        var tick = Interlocked.Increment(ref _clock);
        var entry = _workspaces.GetOrAdd(key, static (_, state) => new Entry(Create(state.Root, state.Providers, state.Limits)), (Root: root, Providers: _providers, Limits: _limits));
        entry.Touch(tick);
        EvictOverCapacity(key);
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

    private static LspWorkspace Create(string root, LspProviderRegistry? providers, LspLimits limits)
    {
        var snapshot = providers?.Snapshot();
        return new LspWorkspace(
            root,
            syntaxTreeProvider: snapshot?.SyntaxTree,
            structuredTypeProvider: snapshot?.StructuredType,
            flowProvider: snapshot?.Flow,
            declarationProvider: snapshot?.Declarations,
            referenceProvider: snapshot?.References,
            zoneProvider: snapshot?.Zone,
            limits: limits);
    }

    /**
     * 容量超限时按最久未用淘汰一个工作区: 不按空闲时间淘汰, 也不动当前调用正在用的那个。
     * 隔两小时回来继续同一个工作区仍能命中缓存; 只有新工作区把总容量顶满时才付出一次重载成本。
     */
    private void EvictOverCapacity(string currentKey)
    {
        var capacity = Math.Max(1, _limits.MaxLiveWorkspaces);
        if (_workspaces.Count <= capacity)
            return;
        foreach (var (key, entry) in _workspaces.OrderBy(pair => pair.Value.LastUsed))
        {
            if (_workspaces.Count <= capacity)
                break;
            if (string.Equals(key, currentKey, StringComparison.OrdinalIgnoreCase))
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
