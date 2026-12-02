using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Host;

/**
 * 客户端的模型选择落到宿主: provider 规格按会话注册适配器, 元数据按会话登记。
 *
 * 一个会话用什么模型只由用户在该会话里的选择决定(`/model`、新建时的初始选择), 打开/恢复会话不改写它 ——
 * 否则"打开 A 会话"会顺带把 B 会话当时的模型写进 A, 同一宿主上的会话互相污染。
 *
 * 远端宿主只认客户端带来的端点与元数据, 自己的 settings.yaml 仅在客户端没给规格时兜底 ——
 * 远端可能根本没有那条 provider 配置, 而同一个宿主又可能同时服务多个用不同 key 的客户端。
 */
internal static class HostModelSelection
{
    /** 客户端的 provider/model; 缺省(或任一为空)返回 null, 表示沿用宿主自己的默认。 */
    internal static AgentOptions? AgentOptionsFor(RemoteModelRoute? route)
        => route is { Provider.Length: > 0, Model.Length: > 0 } selection
            ? new AgentOptions(selection.Provider, selection.Model, EffortOf(selection))
            : null;

    /**
     * 把客户端的这次选择写成会话的请求头 —— 只用于用户显式选模型的场合(新建会话、在该会话里 ` /model `)。
     * 与现有请求头一致时不写, 免得留一条无意义的事件。
     */
    internal static void SelectRoute(IAgent agent, RemoteModelRoute? route)
    {
        if (route is not { Provider.Length: > 0, Model.Length: > 0 })
            return;
        var header = RequestHeader.Canonicalize(new EpochHeader(new LlmCallConfig(route.Provider, route.Model, EffortOf(route))));
        if (agent.Session.RequestHeader() is { } current && RequestHeader.Equals(current, header))
            return;
        agent.Session.Append(new RequestHeaderPayload(header, RequestHeaderReasons.Change, true));
    }

    /**
     * 按会话注册客户端带来的 provider: 同名 provider 的新规格覆盖旧规格, 不波及宿主上别的会话。
     * 宿主 settings.yaml 里没有这条 provider 时顺手补写一次(只在缺失时写), 这样进程重启后
     * 会话级绑定虽然没了, 也不会静默回落到"有配置但 key 是占位符"的那条, 变成 HTTP 401。
     *
     * AuthToken 不参与补写: 账号令牌只随这次请求进来、只活在本会话的适配器里。
     */
    internal static void BindProvider(HarnessRemoteRuntime runtime, string sessionId, RemoteProviderSpec? spec)
    {
        if (spec is not { Id.Length: > 0 } declared)
            return;
        var settings = new ProviderSettings
        {
            Type = declared.Type,
            Options = new ProviderOptions { BaseUrl = declared.BaseUrl, ApiKey = declared.ApiKey, ApiKeyEnv = declared.ApiKeyEnv },
        };
        PersistIfAbsent(runtime.App.Home, declared.Id, settings);
        // 先注销本会话可能已有的同名绑定: 客户端换了 key/端点之后要立即生效。
        runtime.App.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false)?.UnregisterSessionAdapter(sessionId, declared.Id);
        var result = ProviderRegistrar.RegisterProvider(
            runtime.App.Ctx, new HarnessOptions(runtime.App.Home), declared.Id, settings, isDefault: false, sessionId,
            authToken: declared.AuthToken);
        if (result.Handle is null)
            throw new InvalidOperationException($"client provider \"{declared.Id}\" was not registered on the host: {result.Error}");
        runtime.BindSessionProvider(sessionId, declared.Id, result.Handle);
    }

    /**
     * 只在宿主配置里确实没有这条 provider 时补写, 已有则一字不动。
     * 覆盖写会把同一 Host 上别的客户端配的 key 换掉, 也会抹掉用户手写的 models/context_window 等字段。
     */
    private static void PersistIfAbsent(HarnessHome home, string providerId, ProviderSettings settings)
    {
        try
        {
            if (HarnessSettings.Load(home).ResolveProvider(providerId) is not null)
                return;
            // 客户端没带可用 key 时不写: 留一条没有凭据的配置只会在以后变成更难查的 401。
            if (string.IsNullOrWhiteSpace(settings.Options?.ApiKey) && string.IsNullOrWhiteSpace(settings.Options?.ApiKeyEnv))
                return;
            HarnessSettings.Update(home, document =>
            {
                if (document.ResolveProvider(providerId) is not null)
                    return false;
                document.Providers[providerId] = settings;
                return true;
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // 宿主配置可能是只读挂载: 补写失败不该让这次会话起不来, 会话级绑定仍然有效。
        }
    }

    /**
     * 会话的模型只由用户在该会话里的选择决定: 打开/恢复会话绝不改写它的请求头。
     *
     * 这里只把客户端解析出的模型元数据(推理档位/上下文窗口)记到会话上 —— 远端没有同名模型的目录快照时,
     * 只有它才能让 `max` 这类档位通过校验。元数据是"这个模型支持什么", 不是"这个会话用什么"。
     */
    internal static void RememberRoute(HarnessRemoteRuntime runtime, string sessionId, RemoteModelRoute? route)
    {
        if (route is not { Provider.Length: > 0, Model.Length: > 0, Metadata: { } metadata })
            return;
        runtime.App.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false)?.RegisterSessionModelInfo(sessionId, InfoFrom(route, metadata));
    }

    /** 客户端的模型元数据 → 宿主侧模型信息; 只填客户端知道的那部分, 其余留给适配器自己解析。 */
    private static LlmResolvedModelInfo InfoFrom(RemoteModelRoute route, RemoteModelMetadata metadata)
    {
        var reasoning = metadata.ReasoningEfforts is { Count: > 0 } efforts
            ? metadata.DefaultReasoningEffort is { Length: > 0 } preferred
                ? LlmModelReasoningInfo.FromIds(efforts) with { DefaultEffort = ReasoningEffortId.Create(preferred) }
                : LlmModelReasoningInfo.FromIds(efforts)
            : null;
        return new LlmResolvedModelInfo(
            route.Provider,
            route.Model,
            route.Model,
            ContextWindow: metadata.ContextWindow,
            DefaultMaxTokens: metadata.MaxOutputTokens,
            Reasoning: reasoning);
    }

    private static ReasoningEffortId? EffortOf(RemoteModelRoute route)
        => string.IsNullOrWhiteSpace(route.ReasoningEffort) ? null : ReasoningEffortId.Create(route.ReasoningEffort);
}