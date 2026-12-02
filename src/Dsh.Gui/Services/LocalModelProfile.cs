using Dsh.Boot;
using Dsh.RemoteHost;

namespace Dsh.Gui.Services;

/**
 * 本地 GUI 当前的模型选择, 以及该 provider 在本地 settings.yaml 里的定义。
 *
 * 远端会话一律按它执行: 客户端带着 provider/model 与端点(key)过去, 远端缺这条配置也能用,
 * 而宿主自己的 provider 列表只作兜底 —— 同一个宿主可能同时服务多个用不同 key 的客户端。
 */
public sealed record LocalModelProfile(RemoteModelRoute? Route, RemoteProviderSpec? Provider)
{
    public static LocalModelProfile None { get; } = new(null, null);

    /**
     * providerModel 是界面上的 `provider/model`; reasoningEffort 为空即不指定推理强度。
     * metadata 由调用方用本地 LLM 运行时解析(远端没有该模型的目录快照, 拿不到推理档位)。
     */
    public static LocalModelProfile For(
        HarnessHome home,
        string? providerModel,
        string? reasoningEffort,
        Func<string, string, RemoteModelMetadata?>? metadata = null)
    {
        var separator = providerModel?.IndexOf('/') ?? -1;
        if (separator <= 0 || separator == providerModel!.Length - 1)
            return None;
        var providerId = providerModel[..separator];
        var model = providerModel[(separator + 1)..];
        var effort = string.IsNullOrWhiteSpace(reasoningEffort) ? null : reasoningEffort;
        return new LocalModelProfile(new RemoteModelRoute(providerId, model, effort, metadata?.Invoke(providerId, model)), SpecFor(home, providerId));
    }

    /** 本地 settings.yaml 里这条 provider 的定义; 本地也没有时只报 id, 由宿主按自己的配置解析。 */
    private static RemoteProviderSpec SpecFor(HarnessHome home, string providerId)
        => HarnessSettings.Load(home).ResolveProvider(providerId) is { } entry
            ? new RemoteProviderSpec(providerId, entry.Type, entry.Options?.BaseUrl, entry.Options?.ApiKey, entry.Options?.ApiKeyEnv)
            : new RemoteProviderSpec(providerId);
}