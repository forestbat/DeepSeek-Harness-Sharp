using System.Text;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;

namespace Dsh.Interaction;

/** provider 注册(交互插件持有):读 settings.yaml(CLI 覆盖仅作用于默认 provider),按 `type` 查适配器工厂;
 *  缺 key、未知类型、缺 baseUrl 都记 WARN 并跳过;适配器插件只登记工厂,宿主不含 provider 语义。
 *  适配器工厂集合变化(插件启用/停用)时重新同步。 */
public sealed class ProviderRegistrar : IDisposable
{
    /** settings.yaml 缺省的类型:绝大多数厂商只写 baseUrl/apiKey 即可;DeepSeek 专属行为需显式 `type: deepseek`。 */
    public const string DefaultWire = ProviderTypes.OpenAiCompatible;

    private readonly Context _ctx;
    private readonly HarnessOptions _options;
    private readonly HarnessSettings _settings;
    private readonly LlmAdapterFactoryRegistry _factories;
    private readonly List<IDisposable> _handles = [];
    private readonly AccountRouteFallback? _accountFallback;
    private readonly Func<bool> _unsubscribeFactoryUpdates;
    private readonly Func<bool> _unsubscribeReady;
    private bool _ready;

    private ProviderRegistrar(
        Context ctx,
        HarnessOptions options,
        HarnessSettings settings,
        LlmAdapterFactoryRegistry factories,
        AccountRouteFallback? accountFallback)
    {
        _ctx = ctx;
        _options = options;
        _settings = settings;
        _factories = factories;
        _accountFallback = accountFallback;
        _unsubscribeFactoryUpdates = ctx.On<LlmAdapterFactoriesUpdatedNotification>(_ => Sync());
        _unsubscribeReady = ctx.On<CompositionReadyNotification>(_ =>
        {
            _ready = true;
            Sync();
        });
    }

    public static ProviderRegistrar? Register(Context ctx, HarnessOptions options)
    {
        var llm = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false);
        var factories = ctx.Get<LlmAdapterFactoryRegistry>(LlmAdapterFactoryRegistry.ServiceName, false);
        var credentials = ctx.GetProp("credentials") as ICredentials;
        if (llm is null || factories is null || credentials is null)
            return null;
        var registrar = new ProviderRegistrar(ctx, options, HarnessSettings.Load(options.Home), factories,
            AccountRouteFallback.Register(ctx, options.Home));
        registrar.Sync();
        return registrar;
    }

    private void Sync()
    {
        if (!_ready)
            return;   // 组合未完成:适配器插件可能还没登记工厂,等 CompositionReady 后再首次同步,避免误报
        foreach (var handle in _handles)
            handle.Dispose();
        _handles.Clear();

        var defaultProvider = _options.Provider ?? _settings.ResolveDefaultModel()?.Provider ?? "";
        var providers = new Dictionary<string, ProviderSettings>(_settings.Providers, StringComparer.OrdinalIgnoreCase);
        if (_options.Provider is { Length: > 0 } cliProvider && !providers.ContainsKey(cliProvider))
            providers[cliProvider] = new ProviderSettings();
        var served = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, provider) in providers)
        {
            var isDefault = string.Equals(id, defaultProvider, StringComparison.OrdinalIgnoreCase);
            var result = RegisterProvider(_ctx, _options, id, provider, isDefault);
            if (result.Handle is null)
            {
                _ctx.Logger.Warn("%s", result.Error);
                continue;
            }
            _handles.Add(result.Handle);
            if (result.Wire is not null)
                served.Add(result.Wire);
        }

        foreach (var (source, factory) in _factories.ListAll())
        {
            // 整个插件都没被任何 provider 用到才算"缺配置待命";只是某个 wire 没人用不算。
            var idle = factory.Wires
                .Where(definition => !served.Contains(definition.Wire))
                .Select(definition => definition.Wire)
                .ToList();
            if (idle.Count == factory.Wires.Count)
            {
                _ctx.Logger.Warn("%s",
                    $"adapter plugin \"{source}\" serves [{string.Join(", ", idle)}] but no matching provider is configured; it stays idle");
            }
        }

        // 账号登录也可能在启动后就绪: 让账号路由自己按登录态重新同步, 与这里注册了几条 provider 无关。
        _accountFallback?.Refresh();
    }

    /** 单个 provider 条目的注册结果:句柄、命中的 wire 与来源插件,或失败原因。 */
    public sealed record ProviderRegistrationResult(
        IDisposable? Handle,
        string? Wire = null,
        string? Source = null,
        string? Error = null);

    /** 按 settings.yaml 的一个 provider 条目登记适配器;CLI 覆盖仅作用于默认 provider。
     *  sessionId 非空时登记为会话级绑定: 同一宿主上多个客户端用同一 provider id 配不同 key 时互不覆盖。
     *  authToken 是客户端随请求带来的账号令牌: 它只活在这个会话的适配器里, 不写回 settings。 */
    public static ProviderRegistrationResult RegisterProvider(
        Context ctx,
        HarnessOptions options,
        string id,
        ProviderSettings provider,
        bool isDefault,
        string? sessionId = null,
        string? authToken = null)
    {
        var llm = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false);
        var factories = ctx.Get<LlmAdapterFactoryRegistry>(LlmAdapterFactoryRegistry.ServiceName, false);
        var credentials = ctx.GetProp("credentials") as ICredentials;
        if (llm is null || factories is null || credentials is null)
            return new ProviderRegistrationResult(null, Error: "LLM runtime or adapter factory registry is not available");

        var preset = ctx.Get<ILlmProviderPresetCatalog>(ILlmProviderPresetCatalog.ServiceName, false)?.Find(id);
        var hasExplicitType = !string.IsNullOrWhiteSpace(provider.Type);
        // 预设只在用户没写 type、也没写 baseUrl 时兜底决定协议风格: 写了自定义 baseUrl
        // (如只支持 chat-completions 的中转端点)却没写 type 的既有配置, 不能被预设
        // (如 providers.openai 的 Responses)悄悄改掉行为。
        var hasExplicitBaseUrl = !string.IsNullOrWhiteSpace(provider.Options?.BaseUrl)
            || (isDefault && !string.IsNullOrWhiteSpace(options.BaseUrl));
        var presetDecidesStyle = preset is not null && !hasExplicitType && !hasExplicitBaseUrl;
        var resolution = presetDecidesStyle
            ? new ProviderTypes.Resolution(preset!.Wire, preset.ApiStyle, false)
            : ProviderTypes.Parse(provider.Type);
        var wire = resolution.Wire;
        var canonicalType = presetDecidesStyle
            ? ProviderTypes.Canonical(preset!.ApiStyle == ProviderApiStyles.Responses ? ProviderTypes.OpenAiCompatibleResponses : preset.Wire)
            : ProviderTypes.Canonical(provider.Type);
        var configuredType = provider.Type?.Trim() ?? "";
        if (configuredType.Length > 0 && !string.Equals(configuredType, canonicalType, StringComparison.Ordinal))
        {
            ctx.Logger.Warn("%s", $"provider \"{id}\": type \"{configuredType}\" normalized to \"{canonicalType}\" — update settings.yaml");
        }

        if (!factories.TryResolve(wire, out var source, out var factory))
        {
            return new ProviderRegistrationResult(null, Wire: wire,
                Error: $"provider \"{id}\" skipped: no adapter plugin serves type \"{wire}\" (known: {KnownTypes(factories)})");
        }
        var definition = factories.DefinitionFor(wire);
        var baseUrl = (isDefault ? options.BaseUrl : null)
            ?? provider.Options?.BaseUrl
            ?? preset?.BaseUrl
            ?? definition?.DefaultBaseUrl;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new ProviderRegistrationResult(null, Wire: wire, Source: source,
                Error: $"provider \"{id}\" skipped: baseUrl is not configured for type \"{wire}\"");
        }
        var apiKeyEnv = (isDefault ? options.ApiKeyEnv : null)
            ?? provider.Options?.ApiKeyEnv
            ?? preset?.ApiKeyEnv
            ?? definition?.DefaultApiKeyEnv
            ?? $"{EnvironmentName(id)}_API_KEY";
        var apiKey = (isDefault ? options.ApiKey : null) ?? provider.Options?.ApiKey;
        var resolvedKey = string.IsNullOrWhiteSpace(apiKey) ? credentials.Get(apiKeyEnv) : apiKey;
        if (string.IsNullOrWhiteSpace(resolvedKey) && preset?.AlternateApiKeyEnv is { Length: > 0 } alternateEnv)
            resolvedKey = credentials.Get(alternateEnv);
        var forwarded = authToken is { Length: > 0 };
        // 只有预设/内置 provider 才可能有 OAuth 账号; 自定义 id 不去问 authFlows
        // (id 是用户起的名字, 可能含空格/中文等不合规字符)。
        var hasOAuthCredential = string.IsNullOrWhiteSpace(resolvedKey)
            && !forwarded
            && preset is not null
            && (ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName, false)?.GetSnapshot(id).Accounts.Count > 0);
        if (hasOAuthCredential
            && !string.Equals(wire, ProviderTypes.PiAi, StringComparison.OrdinalIgnoreCase)
            && factories.TryResolve(ProviderTypes.PiAi, out var piAiSource, out var piAiFactory))
        {
            wire = ProviderTypes.PiAi;
            source = piAiSource;
            factory = piAiFactory;
            definition = factories.DefinitionFor(wire);
        }
        if (string.IsNullOrWhiteSpace(resolvedKey)
            && !forwarded
            && !hasOAuthCredential
            && !AccountCredentialRoute.Applies(ctx, definition, baseUrl))
        {
            return new ProviderRegistrationResult(null, Wire: wire, Source: source,
                Error: $"provider \"{id}\" skipped: API key is not configured "
                    + $"(set providers.{id}.options.apiKey or environment variable {apiKeyEnv}); requests using it will fail with NO_ADAPTER");
        }
        var effective = provider.ModelsOnly is true || definition?.SelfDescribing is true
            ? provider.Models.Keys.ToList()
            : ProviderCatalog.EffectiveModels(id, baseUrl, provider.Models.Keys);
        var specsById = new Dictionary<string, ProviderModelSpec>(StringComparer.Ordinal);
        // 用户显式声明了 models 时以声明为准, 不再把预设模型清单并集进来;
        // 预设模型只在用户没写 models 时兜底。
        if (preset is not null && provider.Models.Count == 0)
        {
            foreach (var modelSpec in preset.Models)
                specsById[modelSpec.Id] = modelSpec;
        }
        foreach (var modelId in effective)
        {
            if (provider.Models.TryGetValue(modelId, out var declared))
            {
                specsById[modelId] = new ProviderModelSpec(
                    modelId,
                    declared.Name,
                    declared.SystemPromptUpdate,
                    declared.ContextWindow,
                    declared.MaxOutputTokens,
                    declared.ToolUpdate);
            }
            else if (!specsById.ContainsKey(modelId))
            {
                specsById[modelId] = new ProviderModelSpec(modelId);
            }
        }
        var specs = specsById.Values.ToList();

        var resolved = new ResolvedLlmProvider(
            id,
            wire,
            baseUrl,
            apiKeyEnv,
            resolvedKey,
            specs,
            resolution.ApiStyle,
            AuthToken: forwarded ? authToken : null,
            RequestBody: RequestBodyOverrides.ToJsonObject(provider.Options?.RequestBody),
            ModelsOnly: provider.ModelsOnly is true);
        var handle = sessionId is null
            ? llm.RegisterAdapter([id], factory!.Create(resolved))
            : llm.RegisterSessionAdapter(sessionId, id, factory!.Create(resolved));
        return new ProviderRegistrationResult(handle, wire, source);
    }

    /** 当前可供 `type` 使用的类型名(未知类型报错时提示用户)。 */
    public static string KnownTypes(LlmAdapterFactoryRegistry factories)
    {
        var types = KnownTypeList(factories);
        return types.Count == 0 ? "none" : string.Join(", ", types);
    }

    /** 已注册适配器能服务的 `type` 候选(协议族 + 自定义别名), 供 `--type` 候选等动态展示。 */
    public static IReadOnlyList<string> KnownTypeList(LlmAdapterFactoryRegistry factories)
    {
        var wires = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, factory) in factories.ListAll())
        {
            foreach (var definition in factory.Wires)
                wires.Add(definition.Wire);
        }
        return [.. ProviderTypes.All.Where(type => wires.Contains(ProviderTypes.Parse(type).Wire))];
    }

    private static string EnvironmentName(string providerId)
    {
        var builder = new StringBuilder(providerId.Length);
        foreach (var ch in providerId)
            builder.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_');
        return builder.ToString();
    }

    public void Dispose()
    {
        _unsubscribeFactoryUpdates();
        _unsubscribeReady();
        _accountFallback?.Dispose();
        foreach (var handle in _handles)
            handle.Dispose();
        _handles.Clear();
    }
}
