using Dsh.Runtime;
using Dsh.Llm;

namespace Dsh.Llm;

public sealed record LlmCallConfigAdapterDefaults(bool ReasoningEffort = false, bool MaxTokens = false);

public sealed record PreparedLlmCall(
    LlmCallConfig Config,
    ResolvedRetryPolicy RetryPolicy,
    LlmCallConfigAdapterDefaults AdapterDefaults,
    int? ContextWindow,
    Func<GenerateOptions, CancellationToken, IAsyncEnumerable<StreamChunk>> Stream,
    string? SystemPromptUpdate = null,
    string? ToolUpdate = null);

public sealed class AdapterRegistrationHandle : IDisposable
{
    private Action? _dispose;

    internal AdapterRegistrationHandle(Action dispose)
    {
        _dispose = dispose;
    }

    public void Dispose()
        => Interlocked.Exchange(ref _dispose, null)?.Invoke();
}

public sealed class LlmRuntime : Service
{
    public const string ServiceName = "llm";

    private sealed record Registration(LlmAdapter Adapter, LlmProviderInfo Provider, ResolvedRetryPolicy RetryPolicy);

    private sealed record PreparedDispatch(Registration Registration, PreparedAdapterCall AdapterCall, LlmResolvedModelInfo ModelInfo);

    // adapter 表会被运行时写: OAuth 登录/登出在回调线程 RegisterAdapter/Dispose 删键,
    // 会话请求线程同时读(遍历 Values / TryGetValue)。所有表访问都走这把锁, 读侧先快照再用。
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Registration> _adapters = [];
    /** 会话级 provider 绑定: 同一个宿主机上, 不同客户端可以用同一个 provider id 配各自的端点与 key。 */
    private readonly Dictionary<(string SessionId, string Provider), Registration> _sessionAdapters = [];
    /** 会话级模型元数据: 客户端带来自己解析出的推理档位/窗口, 远端没有目录快照时用它补齐。 */
    private readonly Dictionary<(string SessionId, string Provider, string Model), LlmResolvedModelInfo> _sessionModels = [];
    private readonly LlmStreamLimits _streamLimits;
    /** 会话树查询: 首次用到时解析并缓存, 组合完成后才可能就绪。 */
    private ISessionLineage? _lineage;
    private bool _lineageResolved;

    public LlmRuntime(Context ctx, LlmStreamLimits? streamLimits = null) : base(ctx, ServiceName)
    {
        _streamLimits = streamLimits ?? LlmStreamLimits.Default;
    }

    public AdapterRegistrationHandle RegisterAdapter(IReadOnlyList<string> providers, LlmAdapter adapter)
    {
        var registration = new Registration(adapter, adapter.ProviderInfo, adapter.ProviderRetryPolicy);
        lock (_gate)
        {
            foreach (var provider in providers)
            {
                if (_adapters.ContainsKey(provider))
                    throw new InvalidOperationException($"provider \"{provider}\" already has a registered adapter");
            }
            foreach (var provider in providers)
                _adapters[provider] = registration;
        }
        // 只移除自己登记的那一条: 同一 provider 可能已经被重新注册过, 无条件删键会把新的那条一起删掉。
        return new AdapterRegistrationHandle(() =>
        {
            lock (_gate)
            {
                foreach (var provider in providers)
                {
                    if (_adapters.TryGetValue(provider, out var current) && ReferenceEquals(current, registration))
                        _adapters.Remove(provider);
                }
            }
        });
    }

    public void UnregisterAdapter(string provider)
    {
        lock (_gate)
            _adapters.Remove(provider);
    }

    public bool HasAdapter(string provider)
    {
        lock (_gate)
            return _adapters.ContainsKey(provider);
    }

    /**
     * 把一个 provider 绑定到具体会话: 远端宿主可能同时服务多个客户端, 各自用同一个 provider id 配不同的
     * key/端点, 因此这层绑定不能进进程级的 _adapters(后来的会把先来的覆盖掉)。
     */
    public AdapterRegistrationHandle RegisterSessionAdapter(string sessionId, string provider, LlmAdapter adapter)
    {
        var key = (sessionId, provider);
        var registration = new Registration(adapter, adapter.ProviderInfo, adapter.ProviderRetryPolicy);
        lock (_gate)
        {
            if (_sessionAdapters.ContainsKey(key))
                throw new InvalidOperationException($"session \"{sessionId}\" already has a registered adapter for provider \"{provider}\"");
            _sessionAdapters[key] = registration;
        }
        // 同 RegisterAdapter: 只移除自己登记的那一条, 不误删后来重新绑定的同名 provider。
        return new AdapterRegistrationHandle(() =>
        {
            lock (_gate)
            {
                if (_sessionAdapters.TryGetValue(key, out var current) && ReferenceEquals(current, registration))
                    _sessionAdapters.Remove(key);
            }
        });
    }

    public void UnregisterSessionAdapter(string sessionId, string provider)
    {
        lock (_gate)
            _sessionAdapters.Remove((sessionId, provider));
    }

    /** 记录客户端解析出的模型元数据; 适配器自己知道的部分不覆盖, 只补空缺。 */
    public void RegisterSessionModelInfo(string sessionId, LlmResolvedModelInfo info)
    {
        lock (_gate)
            _sessionModels[(sessionId, info.Provider, info.Id)] = info;
    }

    public void UnregisterSessionModelInfos(string sessionId)
    {
        lock (_gate)
        {
            foreach (var key in _sessionModels.Keys.Where(key => string.Equals(key.SessionId, sessionId, StringComparison.Ordinal)).ToList())
                _sessionModels.Remove(key);
        }
    }

    /** 会话级模型元数据: 同样沿会话树上溯, 子代理才能拿到客户端解析出的推理档位。 */
    private LlmResolvedModelInfo? SessionModelInfoOf(string sessionId, string provider, string model)
    {
        lock (_gate)
        {
            if (_sessionModels.TryGetValue((sessionId, provider, model), out var exact))
                return exact;
        }
        var root = Lineage()?.RootOf(sessionId);
        if (root is not { Length: > 0 } || string.Equals(root, sessionId, StringComparison.Ordinal))
            return null;
        lock (_gate)
            return _sessionModels.GetValueOrDefault((root, provider, model));
    }

    private LlmResolvedModelInfo WithSessionModelInfo(LlmResolvedModelInfo info, string provider, string model, string? sessionId)
        => sessionId is not null && SessionModelInfoOf(sessionId, provider, model) is { } known
            ? info with
            {
                ContextWindow = info.ContextWindow ?? known.ContextWindow,
                DefaultMaxTokens = info.DefaultMaxTokens ?? known.DefaultMaxTokens,
                Reasoning = info.Reasoning ?? known.Reasoning,
            }
            : info;

    [RemoteCallable]
    public IReadOnlyList<LlmProviderInfo> ListProviders()
        => ProvidersFor(null);

    /** 该会话可见的 provider: 进程级 + 按会话绑定的(客户端随会话带来的端点/key 只属于它自己和它的子会话)。 */
    public IReadOnlyList<LlmProviderInfo> ProvidersFor(string? sessionId = null)
    {
        var root = sessionId is null ? null : Lineage()?.RootOf(sessionId);
        List<LlmProviderInfo> providers;
        lock (_gate)
        {
            providers = [.. _adapters.Values.Select(registration => registration.Provider)];
            if (sessionId is not null)
            {
                providers.AddRange(_sessionAdapters
                    .Where(entry => string.Equals(entry.Key.SessionId, sessionId, StringComparison.Ordinal)
                        || (root is { Length: > 0 } && string.Equals(entry.Key.SessionId, root, StringComparison.Ordinal)))
                    .Select(entry => entry.Value.Provider));
            }
        }
        return providers.DistinctBy(provider => provider.Id).ToList();
    }

    public IReadOnlyList<LlmModelInfo> ListModels(string provider, string? sessionId = null)
        => RegistrationFor(provider, sessionId).Adapter.ListModels();

    public LlmResolvedModelInfo ResolveModelInfo(string provider, string model, string? sessionId = null)
    {
        var registration = RegistrationFor(provider, sessionId);
        var info = registration.Adapter.ResolveModel(model) ?? new LlmResolvedModelInfo(provider, model, model);
        return WithSessionModelInfo(info, provider, model, sessionId);
    }

    /** 该 provider 的连接信息: 先认会话级绑定; 没有登记适配器或适配器不提供连接时返回 null。 */
    public LlmProviderConnection? ConnectionOf(string provider, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(provider))
            return null;
        if (sessionId is not null && TrySessionAdapter(sessionId, provider, out var scoped))
            return scoped.Adapter.Connection;
        Registration? registration;
        lock (_gate)
            _adapters.TryGetValue(provider, out registration);
        return registration?.Adapter.Connection;
    }

    /**
     * 上下文窗口: 先取目录(models.dev 快照/adapter 声明), 目录没有这个模型时问端点自己。
     * 自动压缩用它算触发阈值; 都拿不到才返回 null, 由调用方决定怎么降级。
     */
    public async Task<int?> ResolveContextWindowAsync(string provider, string model, CancellationToken cancellationToken, string? sessionId = null)
    {
        var registration = RegistrationFor(provider, sessionId);
        if (ResolveModelInfo(provider, model, sessionId).ContextWindow is { } declared)
            return declared;
        return await registration.Adapter.ProbeContextWindowAsync(model, cancellationToken).ConfigureAwait(false);
    }

    /** 会话级绑定的实际键: 先认自己, 再认它所属的根会话。 */
    private bool TrySessionAdapter(string sessionId, string provider, out Registration registration)
    {
        lock (_gate)
        {
            if (_sessionAdapters.TryGetValue((sessionId, provider), out registration!))
                return true;
        }
        var root = Lineage()?.RootOf(sessionId);
        if (root is not { Length: > 0 } || string.Equals(root, sessionId, StringComparison.Ordinal))
        {
            registration = null!;
            return false;
        }
        lock (_gate)
            return _sessionAdapters.TryGetValue((root, provider), out registration!);
    }

    private ISessionLineage? Lineage()
    {
        if (!_lineageResolved && (_lineage = Ctx.Get<ISessionLineage>(ISessionLineage.ServiceName, false)) is not null)
            _lineageResolved = true;
        return _lineage;
    }

    private Registration RegistrationFor(string provider, string? sessionId = null)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            throw new LlmException(new LlmFailure(
                "no LLM provider is configured; set `global_default_model` or add a `providers` entry in settings.yaml",
                LlmFailureCodes.NoAdapter));
        }
        if (sessionId is not null && TrySessionAdapter(sessionId, provider, out var scoped))
            return scoped;
        Registration? registration;
        lock (_gate)
            _adapters.TryGetValue(provider, out registration);
        return registration
            ?? throw new LlmException(new LlmFailure($"no adapter registered for provider \"{provider}\"", LlmFailureCodes.NoAdapter));
    }

    public Task<PreparedLlmCall> PrepareCall(LlmCallConfig config, CancellationToken signal = default, string? sessionId = null)
    {
        var registration = RegistrationFor(config.Provider, sessionId);
        if (string.IsNullOrWhiteSpace(config.Model))
        {
            throw new LlmException(new LlmFailure(
                $"no model is configured for provider \"{config.Provider}\"; set `global_default_model` or pass --model",
                LlmFailureCodes.NoAdapter));
        }
        var adapterCall = registration.Adapter.PrepareCall(config.Model, signal);
        var modelInfo = WithSessionModelInfo(
            registration.Adapter.ResolveModel(adapterCall.Model) ?? new LlmResolvedModelInfo(config.Provider, adapterCall.Model, adapterCall.Model),
            config.Provider, adapterCall.Model, sessionId);
        var resolved = ResolveCallWithInfo(config, modelInfo);
        var adapterDefaults = new LlmCallConfigAdapterDefaults(
            config.ReasoningEffort is null && resolved.ReasoningEffort is not null,
            config.MaxTokens is null && resolved.MaxTokens is not null);
        var dispatched = false;
        return Task.FromResult(new PreparedLlmCall(
            resolved,
            registration.RetryPolicy,
            adapterDefaults,
            modelInfo.ContextWindow,
            (options, _) =>
            {
                if (dispatched)
                    throw new LlmException(new LlmFailure("a prepared LLM call can only be dispatched once", "INVALID_PREPARED_CALL"));
                if (!options.ToCallConfig().Equals(resolved))
                    throw new LlmException(new LlmFailure("prepared LLM call config changed before adapter dispatch", "INVALID_PREPARED_CALL"));
                dispatched = true;
                return StreamViaWaterfall(options, new PreparedDispatch(registration, adapterCall, modelInfo));
            },
            modelInfo.SystemPromptUpdate,
            modelInfo.ToolUpdate));
    }

    private LlmCallConfig ResolveCallWithInfo(LlmCallConfig config, LlmResolvedModelInfo info)
    {
        var defaulted = config.MaxTokens is null && info.DefaultMaxTokens is not null
            ? config with { MaxTokens = info.DefaultMaxTokens }
            : config;
        var reasoning = info.Reasoning;
        var requested = defaulted.ReasoningEffort;
        if (reasoning is null)
        {
            if (requested is not null)
            {
                throw new LlmException(new LlmFailure(
                    $"provider \"{config.Provider}\" model \"{config.Model}\" does not support reasoning effort \"{requested}\"",
                    "UNSUPPORTED_REASONING_EFFORT"));
            }
            return defaulted;
        }
        var effective = requested ?? reasoning.DefaultEffort;
        if (effective is null)
            return defaulted;
        if (!reasoning.Efforts.Any(effort => effort.Id == effective.Value))
        {
            throw new LlmException(new LlmFailure(
                $"provider \"{config.Provider}\" model \"{config.Model}\" does not support reasoning effort \"{effective}\"",
                "UNSUPPORTED_REASONING_EFFORT"));
        }
        return requested == effective ? defaulted : defaulted with { ReasoningEffort = effective };
    }

    public IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options)
        => StreamViaWaterfall(options, null);

    private async IAsyncEnumerable<StreamChunk> StreamViaWaterfall(GenerateOptions options, PreparedDispatch? prepared)
    {
        // 看门狗统一包在所有适配器外层: 用可自我取消的令牌驱动适配器, 超时/用户取消都能中止底层请求。
        using var watchdog = _streamLimits.Enabled ? new StreamWatchdog(_streamLimits, options.Cancellation) : null;
        var effective = watchdog is null ? options : options.WithCancellation(watchdog.Token);
        var guarded = watchdog is null
            ? AdapterStream(effective, prepared)
            : watchdog.Guard(AdapterStream(effective, prepared));
        await foreach (var chunk in guarded)
            yield return chunk;
    }

    private async IAsyncEnumerable<StreamChunk> AdapterStream(GenerateOptions options, PreparedDispatch? prepared)
    {
        IAsyncEnumerator<StreamChunk>? iterator = null;
        StreamChunk? openFailure = null;
        try
        {
            var registration = prepared?.Registration ?? RegistrationFor(options.Provider, options.SessionId?.Value);
            var dispatch = prepared?.AdapterCall.Stream ?? registration.Adapter.Stream;
            var modelInfo = prepared?.ModelInfo ?? registration.Adapter.ResolveModel(options.Model);
            var toolProjected = ToolUpdates.Project(options.Messages, options.Tools, modelInfo?.ToolUpdate, options.ToolHistory);
            var withTools = ReferenceEquals(toolProjected.Messages, options.Messages) && ReferenceEquals(toolProjected.Tools, options.Tools)
                ? options
                : options.WithProjection(toolProjected.Messages, toolProjected.Tools);
            // Offloaded images are projected before missing/text-only fallbacks so durable offload decisions never emit missing-attachment warnings.
            var attachmentStore = Ctx.Get<IAttachmentStore>("attachments", false);
            var offloadedProjected = OffloadedImages.Project(
                withTools,
                attachmentStore is null ? null : attachment => attachmentStore.TryResolveReadPath(attachment.AttachmentId));
            // 先补缺字节的图(会话里引用了、盘上已没有), 再按模型能力决定要不要把图换成纯文本提示。
            var request = TextOnlyImages.Project(
                MissingImages.Project(offloadedProjected, message => Ctx.LoggerFor("llm").Warn(message)),
                modelInfo?.InputModalities);
            iterator = dispatch(request, options.Cancellation).GetAsyncEnumerator(options.Cancellation);
        }
        catch (Exception error)
        {
            openFailure = AdapterFailureChunk(error, options.Cancellation);
        }
        if (openFailure is not null)
        {
            yield return openFailure;
            yield break;
        }
        var completed = false;
        try
        {
            while (true)
            {
                StreamChunk? chunk = null;
                StreamChunk? iterationFailure = null;
                var done = false;
                try
                {
                    if (!await iterator!.MoveNextAsync())
                        done = true;
                    else
                        chunk = iterator.Current;
                }
                catch (Exception error)
                {
                    iterationFailure = AdapterFailureChunk(error, options.Cancellation);
                }
                if (done)
                {
                    completed = true;
                    yield break;
                }
                if (iterationFailure is not null)
                {
                    completed = true;
                    yield return iterationFailure;
                    yield break;
                }
                yield return chunk!;
            }
        }
        finally
        {
            if (!completed && iterator is not null)
                await iterator.DisposeAsync();
        }
    }

    private static StreamChunk AdapterFailureChunk(Exception error, CancellationToken signal)
    {
        var failure = NormalizeFailure(error);
        return new StreamChunk.Finish(
            signal.IsCancellationRequested || failure.Code == "ABORTED"
                ? new FinishReason.Aborted(failure)
                : new FinishReason.Error(failure));
    }

    internal static LlmFailure NormalizeFailure(Exception error)
        => error is LlmException llm
            ? llm.Failure
            : new LlmFailure(LlmFailureClassifiers.ErrorChain(error), "UNKNOWN");
}

public static class GenerateOptionsExtensions
{
    public static LlmCallConfig ToCallConfig(this GenerateOptions options)
        => new(options.Provider, options.Model, options.ReasoningEffort, options.Temperature, options.MaxTokens, options.Stop);
}
