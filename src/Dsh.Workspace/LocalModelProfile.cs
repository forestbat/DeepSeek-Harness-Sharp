using Dsh.Boot;
using Dsh.RemoteHost;
using System.Text.Json;

namespace Dsh.Workspace;

/**
 * 客户端当前的模型选择, 以及该 provider 在本地 settings.yaml 里的定义。
 *
 * 远端会话一律按它执行: 客户端带着 provider/model 与端点(key)过去, 远端缺这条配置也能用,
 * 而宿主自己的 provider 列表只作兜底 —— 同一个宿主可能同时服务多个用不同 key 的客户端。
 *
 * 账号登录(deepseek-account)没有 apiKey, 凭据是本地登录态里的平台令牌: 它随请求带给宿主,
 * 只活在那个会话的适配器内存里 —— 不落盘, 否则这台机器上任何能读 home 的进程都变成"已登录"。
 */
public sealed record LocalModelProfile(RemoteModelRoute? Route, RemoteProviderSpec? Provider)
{
    public static LocalModelProfile None { get; } = new(null, null);

    /**
     * providerModel 是界面上的 `provider/model`; reasoningEffort 为空即不指定推理强度。
     * metadata 由调用方用本地 LLM 运行时解析(远端没有该模型的目录快照, 拿不到推理档位)。
     * authToken 由调用方按 provider 的端点问本地登录态取得, 只在账号登录时非空。
     */
    public static LocalModelProfile For(
        HarnessHome home,
        string? providerModel,
        string? reasoningEffort,
        Func<string, string, RemoteModelMetadata?>? metadata = null,
        Func<string, string?, string?>? authToken = null)
    {
        var separator = providerModel?.IndexOf('/') ?? -1;
        if (separator <= 0 || separator == providerModel!.Length - 1)
            return None;
        var providerId = providerModel[..separator];
        var model = providerModel[(separator + 1)..];
        var effort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort;
        var route = new RemoteModelRoute(providerId, model, effort, metadata?.Invoke(providerId, model));
        return new LocalModelProfile(route, SpecFor(home, providerId, authToken));
    }

    /** 本地 settings.yaml 里这条 provider 的定义; 本地也没有时只报 id, 由宿主按自己的配置解析。 */
    private static RemoteProviderSpec SpecFor(HarnessHome home, string providerId, Func<string, string?, string?>? authToken)
    {
        var entry = HarnessSettings.Load(home).ResolveProvider(providerId);
        var baseUrl = entry?.Options?.BaseUrl;
        var requestBody = entry?.Options?.RequestBody is { Count: > 0 } body
            ? JsonSerializer.SerializeToElement(body)
            : (JsonElement?)null;
        var models = entry?.Models is { Count: > 0 } declared
            ? declared.Select(pair => new RemoteProviderModel(
                pair.Key,
                pair.Value.Name,
                pair.Value.SystemPromptUpdate,
                pair.Value.ContextWindow,
                pair.Value.MaxOutputTokens)).ToList()
            : null;
        return new RemoteProviderSpec(
            providerId,
            entry?.Type,
            baseUrl,
            entry?.Options?.ApiKey,
            entry?.Options?.ApiKeyEnv,
            authToken?.Invoke(providerId, baseUrl),
            requestBody,
            entry?.ModelsOnly,
            models);
    }
}
