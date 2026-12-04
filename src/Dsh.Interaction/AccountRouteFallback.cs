using Dsh.Agent;
using Dsh.Boot;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Interaction;

/**
 * 账号路由: 只要在 dsharp 里登录了 DeepSeek 账号, 就保证有一条能用账号令牌的 provider, 并把它写进 settings.yaml。
 *
 * 它**不看**用户有没有配别的 provider: 模板里的官方条目通常没有可用 key, 那种配置在首次使用时不等于
 * "用户能对话", 因此账号登录必须自己留下一条可用路由。用户自己的配置如果已经走账号令牌(deepseek 类型 +
 * 账号的推理 origin), 就不再另写一条重复的 `deepseek-account`。
 */
public sealed class AccountRouteFallback : IDisposable
{
    /** 账号 provider 的名字: 模板里的官方条目叫 deepseek-official, 这条专指"账号登录"。 */
    public const string ProviderId = "deepseek-account";

    /** 问一次端点清单的上限: 拿不到就先不注册, 不把空模型发给请求。 */
    private static readonly TimeSpan ListingTimeout = TimeSpan.FromSeconds(10);

    private static readonly HttpClient ListingHttp = new();

    private readonly Context _ctx;
    private readonly LlmRuntime _llm;
    private readonly LlmAdapterFactoryRegistry _factories;
    private readonly HarnessHome _home;
    private readonly IInferenceCredentials? _credentials;
    private readonly Lock _gate = new();
    private readonly Func<bool> _unsubscribeRequest;
    private IDisposable? _handle;
    private AccountRoute? _route;

    private AccountRouteFallback(
        Context ctx,
        LlmRuntime llm,
        LlmAdapterFactoryRegistry factories,
        HarnessHome home,
        IInferenceCredentials? credentials)
    {
        _ctx = ctx;
        _llm = llm;
        _factories = factories;
        _home = home;
        _credentials = credentials;
        _unsubscribeRequest = ctx.OnWaterfall<AgentRequestNotification>(SupplyDefaultRouteAsync, new EventOptions { Global = true });
        // 登录态可以在进程起来之后才变化(用户在 GUI/TUI 里登录或退出): 变更即重新评估这条路由。
        if (_credentials is not null)
            _credentials.Changed += OnAccountChanged;
    }

    public static AccountRouteFallback? Register(Context ctx, HarnessHome home)
    {
        var llm = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false);
        var factories = ctx.Get<LlmAdapterFactoryRegistry>(LlmAdapterFactoryRegistry.ServiceName, false);
        if (llm is null || factories is null)
            return null;
        return new AccountRouteFallback(ctx, llm, factories, home,
            ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false));
    }

    /** 登录态变了: 登录成功就落盘并注册, 退出后撤掉这条路由。 */
    private void OnAccountChanged()
    {
        if (!IsSignedIn())
        {
            Release();
            return;
        }
        // 事件来自登录流程本身, 这里不能阻塞它: 落盘与注册都在后台跑。
        _ = Task.Run(() => EnsureSignedInRouteAsync(CancellationToken.None));
    }

    /**
     * provider 注册完成后再评估一次: 用户自己的 provider 可能刚被注册出来,
     * 那条若是账号路由就用它, 免得同时存在两条走同一账号的 provider。
     */
    public void Refresh() => OnAccountChanged();

    /**
     * 会话没有 provider/model 时补上账号路由。这里也做一次检查:
     * 账号可能是在进程启动之后才登录的, 启动时提前注册只会拿到一个"当时还没登录"的判断。
     */
    private async ValueTask<object?> SupplyDefaultRouteAsync(AgentRequestNotification notification, Func<ValueTask<object?>> next)
    {
        var proposed = await next().ConfigureAwait(false);
        if (proposed is not LlmCallConfig config || (config.Provider.Length > 0 && config.Model.Length > 0))
            return proposed;
        if (await EnsureSignedInRouteAsync(notification.Payload.Signal).ConfigureAwait(false) is not { } route)
            return proposed;
        return config with { Provider = route.ProviderId, Model = route.Model };
    }

    /** 已登录时保证有条可用路由: 先落盘配置(下次启动直接用), 再按需注册适配器。 */
    private async Task<AccountRoute?> EnsureSignedInRouteAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn())
            return null;
        lock (_gate)
        {
            if (_route is not null)
                return _route;
        }
        var configured = AccountRouteSettings(HarnessSettings.Load(_home));
        if (configured is { Model.Length: > 0 } known && IsRegistered(known.Id))
            return Remember(known.Id, known.Model);
        if (InferenceCredentials.Origin(_ctx) is not { } origin
            || InferenceCredentials.Resolve(_ctx, origin.GetLeftPart(UriPartial.Authority)).Credential is not { } credential)
        {
            return null;
        }
        var ids = await FetchModelIdsAsync(origin, credential, cancellationToken).ConfigureAwait(false);
        if (ids.Count == 0)
            return null;
        if (configured is null)
            Persist(origin, ids);
        return Register(configured?.Id ?? ProviderId, origin, ids);
    }

    /** settings 里"会用账号令牌"的那条 provider; 用户自己配了就不再写 `deepseek-account`。 */
    private (string Id, string? Model)? AccountRouteSettings(HarnessSettings settings)
    {
        if (settings.Providers.TryGetValue(ProviderId, out var own))
            return (ProviderId, own.Models.Keys.FirstOrDefault());
        foreach (var (id, provider) in settings.Providers)
        {
            if (AccountCredentialRoute.Applies(_ctx, _factories, provider))
                return (id, provider.Models.Keys.FirstOrDefault());
        }
        return null;
    }

    private bool IsRegistered(string providerId)
        => _llm.ListProviders().Any(provider => provider.Id == providerId);

    private AccountRoute? Register(string providerId, Uri origin, IReadOnlyList<string> ids)
    {
        if (IsRegistered(providerId))
            return Remember(providerId, ids[0]);
        if (!_factories.TryResolve(ProviderTypes.DeepSeek, out _, out var factory))
            return null;
        // 清单里的模型作为声明一起注册: 之后会话用哪个由清单决定, 不需要适配器再等一次网络。
        var provider = new ResolvedLlmProvider(
            providerId,
            ProviderTypes.DeepSeek,
            origin.GetLeftPart(UriPartial.Authority),
            "DEEPSEEK_API_KEY",
            ApiKey: null,
            Models: [.. ids.Select(id => new ProviderModelSpec(id))],
            ApiStyle: null);
        var adapter = factory!.Create(provider);
        var route = new AccountRoute(providerId, ids[0]);
        lock (_gate)
        {
            _handle = _llm.RegisterAdapter([providerId], adapter);
            _route = route;
        }
        _ctx.LoggerFor("llm").Info("%s",
            $"signed in to the DeepSeek account; requests can use it as \"{providerId}\"");
        return route;
    }

    private AccountRoute Remember(string providerId, string model)
    {
        var route = new AccountRoute(providerId, model);
        lock (_gate)
            _route = route;
        return route;
    }

    /** 账号路由实际落到哪条 provider/模型: 用户自己配了 deepseek 类型时就不是 `deepseek-account`。 */
    private sealed record AccountRoute(string ProviderId, string Model);

    private bool IsSignedIn()
        => InferenceCredentials.Origin(_ctx) is { } origin
            && InferenceCredentials.Resolve(_ctx, origin.GetLeftPart(UriPartial.Authority)).Credential is not null;

    /**
     * 把账号路由写进 settings.yaml: 下次启动直接按配置注册, 不必再为"用哪个模型"问一次端点。
     * 只在这条记录不存在或模型清单变了时写, 不动用户自己的 provider。
     */
    private void Persist(Uri origin, IReadOnlyList<string> ids)
    {
        try
        {
            var settings = HarnessSettings.Load(_home);
            var existing = settings.Providers.GetValueOrDefault(ProviderId);
            var models = existing?.Models ?? [];
            var sameModels = models.Count == ids.Count && ids.All(id => models.ContainsKey(id));
            if (existing is not null && sameModels)
                return;
            var merged = new Dictionary<string, ProviderModelSettings>(StringComparer.Ordinal);
            foreach (var id in ids)
                merged[id] = models.GetValueOrDefault(id) ?? new ProviderModelSettings();
            settings.Providers[ProviderId] = new ProviderSettings
            {
                Type = ProviderTypes.DeepSeek,
                Options = new ProviderOptions { BaseUrl = origin.GetLeftPart(UriPartial.Authority) },
                Models = merged,
            };
            settings.GlobalDefaultModel ??= $"{ProviderId}/{ids[0]}";
            settings.Save(_home);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 写不进去只影响下次启动要重新问一次端点, 不改变本次会话已经生效的路由。
            _ctx.LoggerFor("llm").Warn("%s", $"failed to persist the DeepSeek account route: {error.Message}");
        }
    }

    /** 端点清单只在这里问一次: 账号当前能用哪些模型, 由服务端说了算。 */
    private static async Task<IReadOnlyList<string>> FetchModelIdsAsync(Uri origin, LlmCredential credential, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ListingTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{origin.GetLeftPart(UriPartial.Authority)}/models");
        credential.Apply(request);
        request.Headers.TryAddWithoutValidation("user-agent", AppIdentity.Default.UserAgent);
        try
        {
            using var response = await ListingHttp.SendAsync(request, deadline.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return [];
            var json = await response.Content.ReadAsStringAsync(deadline.Token).ConfigureAwait(false);
            return EndpointModelList.ParseIds(json);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            return [];
        }
    }

    private void Release()
    {
        lock (_gate)
        {
            _handle?.Dispose();
            _handle = null;
            _route = null;
        }
    }

    public void Dispose()
    {
        _unsubscribeRequest();
        if (_credentials is not null)
            _credentials.Changed -= OnAccountChanged;
        Release();
    }
}
