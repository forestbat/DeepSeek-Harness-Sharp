using Dsh.Boot;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Interaction;

/**
 * 「这条 provider 配置会不会用 DeepSeek 账号令牌发请求」的唯一判定。
 *
 * 两个调用点必须同源: ProviderRegistrar 用它决定缺 key 时是否照常注册(注册出来却发不出可用请求的条目
 * 只会把 NO_ADAPTER 换成 401), AccountRouteFallback 用它判断"用户已有账号路由"从而不再另写一条。
 * 判定同时要求 wire 声明支持账号凭据与 baseUrl 命中账号的推理 origin: 缺任一条, 账号令牌都到不了端点。
 */
internal static class AccountCredentialRoute
{
    /** 该 baseUrl 是否由账号凭据源提供令牌(只比 origin, 不读令牌)。 */
    internal static bool Covers(Context ctx, string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var destination))
            return false;
        return ctx.Get<IInferenceCredentials>(IInferenceCredentials.ServiceName, false)?.Covers(destination) is true;
    }

    /** 缺 API key 时这条 provider 能否改由账号令牌供凭据。 */
    internal static bool Applies(Context ctx, LlmWireDefinition? wire, string? baseUrl)
        => wire?.AcceptsAccountCredential is true && Covers(ctx, baseUrl);

    /** settings 里的这条 provider 是否就是账号路由(用它, 就不需要再写一条 `deepseek-account`)。 */
    internal static bool Applies(Context ctx, LlmAdapterFactoryRegistry factories, ProviderSettings provider)
    {
        var wire = ProviderTypes.Parse(provider.Type).Wire;
        if (!factories.TryResolve(wire, out _, out _))
            return false;
        var definition = factories.DefinitionFor(wire);
        return Applies(ctx, definition, provider.Options?.BaseUrl ?? definition?.DefaultBaseUrl);
    }
}
