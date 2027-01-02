using System.Text;
using System.Text.Json.Nodes;
using Dsh.Runtime;

namespace Dsh.Llm;

/** OpenAI 兼容族内的 API 风格: Chat Completions 与 Responses 同属 openai-compatible, 只是风格不同。 */
public static class ProviderApiStyles
{
    public const string ChatCompletions = "chat-completions";
    public const string Responses = "responses";
}

/** 适配器插件声明能服务的 wire 类型,以及该 wire 未配置时的默认值。 */
public sealed record LlmWireDefinition(
    string Wire,
    string? DefaultBaseUrl = null,
    string? DefaultApiKeyEnv = null,
    /** 该 wire 的模型清单完全由端点 `GET /models` 决定: 不再拿 models.dev 目录往 settings 里补条目。 */
    bool SelfDescribing = false,
    /** 该 wire 会用账号登录令牌补位: 没配 API key 时由账号令牌发请求, 因此不能因缺 key 而跳过注册。 */
    bool AcceptsAccountCredential = false);

/** settings.yaml 的模型条目在契约侧的表达。 */
public sealed record ProviderModelSpec(
    string Id,
    string? Name = null,
    string? SystemPromptUpdate = null,
    /** settings 里手填的最大输入上下文; null 表示交给目录/端点探测。 */
    int? ContextWindow = null,
    /** settings 里手填的最大输出; null 表示交给目录/端点探测。 */
    int? MaxOutputTokens = null,
    string? ToolUpdate = null);

/**
 * 宿主解析好的 provider 配置:适配器工厂只依赖这份数据构造适配器。
 * AuthToken 是客户端随请求带来的账号令牌, 只在本会话的适配器内存里存在 —— 绝不落盘、绝不写进 settings.yaml:
 * 写进去等于把这台机器上任何能读 home 目录的进程都变成"已登录"。
 */
public sealed record ResolvedLlmProvider(
    string ProviderId,
    string Wire,
    string BaseUrl,
    string ApiKeyEnv,
    string? ApiKey,
    IReadOnlyList<ProviderModelSpec> Models,
    string? ApiStyle = null,
    string? AuthToken = null,
    JsonObject? RequestBody = null,
    bool ModelsOnly = false);

/** Preset endpoint, wire, credential env, and default model metadata for built-in subscription or coding-plan providers. */
public sealed record LlmProviderPreset(
    string ProviderId,
    string Name,
    string Wire,
    string BaseUrl,
    string ApiKeyEnv,
    IReadOnlyList<ProviderModelSpec> Models,
    string? ApiStyle = null,
    string? AlternateApiKeyEnv = null);

/** Optional preset catalog registered by provider plugins (such as PiAi) and consulted by ProviderRegistrar. */
public interface ILlmProviderPresetCatalog
{
    public const string ServiceName = "llmProviderPresets";

    LlmProviderPreset? Find(string providerId);

    IReadOnlyList<LlmProviderPreset> ListAll();
}

/**
 * 适配器对外暴露的连接信息: 模型请求与依附该 provider 的联网搜索共用同一端点与凭据,
 * 用户选哪家 provider 就在哪家计费。ResolveCredential 走与模型请求相同的凭据解析。
 */
public sealed record LlmProviderConnection(
    string Wire,
    string BaseUrl,
    Func<CancellationToken, Task<LlmCredential>> ResolveCredential,
    string? ApiStyle = null,
    JsonObject? RequestBody = null);

/** 适配器插件在 Apply 中登记它:宿主按 provider 的 wire 类型选择工厂并构造适配器。 */
public interface ILlmAdapterFactory
{
    IReadOnlyList<LlmWireDefinition> Wires { get; }

    LlmAdapter Create(ResolvedLlmProvider provider);
}

/** Credential scheme carried on an outgoing LLM request. */
public enum LlmCredentialScheme
{
    /** `Authorization: Bearer <token>`: open-platform API keys, OAuth tokens, and most endpoints. */
    Bearer,

    /** `x-api-key: <token>`: Anthropic / DeepSeek Messages 协议或期望通过 `x-api-key` 认证的端点。 */
    ApiKey,

    /** `x-dsh-auth-token: <token>`: DeepSeek 账号登录换来的平台授权, 与 API Key 互不通用。 */
    DshAuthToken,
}

public sealed record LlmCredential(
    string Token,
    LlmCredentialScheme Scheme,
    /** Optional per-credential static headers attached alongside the primary credential header. */
    IReadOnlyDictionary<string, string>? ExtraHeaders = null)
{
    /** Account grant header name; platform endpoints ignore Authorization when present. */
    public const string DshAuthTokenHeader = "x-dsh-auth-token";

    /** API key header name used by native Anthropic API key endpoints. */
    public const string ApiKeyHeaderName = "x-api-key";

    /** Optional credential-derived endpoint base URL override (e.g., Copilot proxy endpoint). */
    public string? BaseUrl { get; init; }

    /** Optional workspace/account identifier associated with this credential. */
    public string? AccountId { get; init; }

    /** Optional credential slot key in OAuth storage, used for forced refresh and rate-limit rotation. */
    public string? AccountKey { get; init; }

    /**
     * True when the token is a subscription OAuth session token (e.g. Claude Pro/Max)
     * rather than an API key. Adapters that must present a specific client identity for
     * such tokens key off this flag explicitly instead of sniffing the token prefix.
     */
    public bool IsOAuthSubscription { get; init; }

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append(
            $"Token = ***, Scheme = {Scheme}, ExtraHeaders = {(ExtraHeaders is null ? "null" : $"[{ExtraHeaders.Count} entries]")}, "
            + $"BaseUrl = {BaseUrl}, AccountId = {AccountId}, AccountKey = {AccountKey}, IsOAuthSubscription = {IsOAuthSubscription}");
        return true;
    }

    /**
     * Writes the credential header and any credential-scoped extra headers onto the request.
     * An empty token writes no primary header at all (rather than an empty `Authorization: Bearer `),
     * so unauthenticated local endpoints do not see a malformed credential.
     */
    public void Apply(HttpRequestMessage request)
    {
        if (Token.Length > 0)
        {
            var (name, value) = Header();
            request.Headers.TryAddWithoutValidation(name, value);
        }
        if (ExtraHeaders is null)
            return;
        foreach (var header in ExtraHeaders)
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    /** Formats the primary credential as an HTTP header name and value pair. */
    public (string Name, string Value) Header()
        => Scheme switch
        {
            LlmCredentialScheme.DshAuthToken => (DshAuthTokenHeader, Token),
            LlmCredentialScheme.ApiKey => (ApiKeyHeaderName, Token),
            _ => ("Authorization", $"Bearer {Token}"),
        };
}

/**
 * 账号登录后提供的推理凭据来源:账号插件注册为服务 "inferenceCredentials"。
 * 只有目标 origin 与账号配置的推理 origin 完全一致时才释放令牌,与上游的 inferenceOrigin 边界一致。
 */
public interface IInferenceCredentials
{
    public const string ServiceName = "inferenceCredentials";

    /** 登录态变化(登录成功、退出、令牌被拒): 订阅者据此重新决定要不要用账号路由。 */
    event Action? Changed;

    /** 该来源会供令牌的推理 origin; 未启用账号功能时为 null。 */
    Uri? InferenceOrigin { get; }

    /** 随账号推理与模型清单请求附带的客户端身份头(如 x-client-platform 与 x-client-version)。 */
    IReadOnlyDictionary<string, string>? ClientHeaders => null;

    /** 注册阶段: 该目标是否属于账号会供令牌的 origin(不读取令牌)。 */
    bool Covers(Uri destination);

    /** 请求阶段: origin 匹配且已登录时返回令牌,否则返回 null。 */
    string? TryGetToken(Uri destination);

    /** 令牌被端点拒绝时清除登录态; 与当前令牌不同则不动(迟到的拒绝不能清掉后来的登录)。 */
    void RejectToken(string token);
}

/** 账号凭据来源的查取: 未配 API key 时按目标 origin 取令牌。 */
public static class InferenceCredentials
{
    /** 账号会供令牌的推理 origin; 没有账号服务或账号功能关闭时为 null。 */
    public static Uri? Origin(Context ctx)
        => ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false)?.InferenceOrigin;

    /** 目标 origin 被账号覆盖时返回账号凭据; 地址非法或没有账号服务时 Covered=false 并保持原有凭据错误。 */
    public static (LlmCredential? Credential, bool Covered) Resolve(Context ctx, string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var destination))
            return (null, false);
        var credentials = ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false);
        if (credentials is null)
            return (null, false);
        var token = credentials.TryGetToken(destination);
        return (token is { Length: > 0 } ? new LlmCredential(token, LlmCredentialScheme.DshAuthToken, credentials.ClientHeaders) : null,
            credentials.Covers(destination));
    }

    /** 端点拒绝了账号令牌: 让账号服务清掉它(仍是同一令牌才会清), 并把失败改写成"登录态失效"。 */
    public static void Reject(Context ctx, LlmCredential credential)
    {
        if (credential.Scheme != LlmCredentialScheme.DshAuthToken)
            return;
        try
        {
            ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false)?.RejectToken(credential.Token);
        }
        catch (Exception)
        {
            // 清凭据失败不能盖掉推理失败本身。
        }
    }
}
