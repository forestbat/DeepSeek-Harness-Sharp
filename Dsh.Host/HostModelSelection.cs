using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;

namespace Dsh.Host;

/**
 * 客户端的模型选择落到宿主: provider 规格按会话注册适配器, 选择本身写成请求头。
 *
 * 远端宿主只认客户端带来的选择与端点, 自己的 settings.yaml 仅在客户端没给选择/规格时兜底 ——
 * 远端可能根本没有那条 provider 配置, 而同一个宿主又可能同时服务多个用不同 key 的客户端。
 */
internal static class HostModelSelection
{
    /** 客户端的 provider/model; 缺省(或任一为空)返回 null, 表示沿用宿主自己的默认。 */
    internal static AgentOptions? AgentOptionsFor(RemoteModelRoute? route)
        => route is { Provider.Length: > 0, Model.Length: > 0 } selection
            ? new AgentOptions(selection.Provider, selection.Model, EffortOf(selection))
            : null;

    /** 按会话注册客户端带来的 provider: 同名 provider 的新规格覆盖旧规格, 不波及宿主上别的会话。 */
    internal static void BindProvider(HarnessRemoteRuntime runtime, string sessionId, RemoteProviderSpec? spec)
    {
        if (spec is not { Id.Length: > 0 } declared)
            return;
        var settings = new ProviderSettings
        {
            Type = declared.Type,
            Options = new ProviderOptions { BaseUrl = declared.BaseUrl, ApiKey = declared.ApiKey, ApiKeyEnv = declared.ApiKeyEnv },
        };
        // 先注销本会话可能已有的同名绑定: 客户端换了 key/端点之后要立即生效。
        runtime.App.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false)?.UnregisterSessionAdapter(sessionId, declared.Id);
        var result = ProviderRegistrar.RegisterProvider(
            runtime.App.Ctx, new HarnessOptions(runtime.App.Home), declared.Id, settings, isDefault: false, sessionId);
        if (result.Handle is null)
            throw new InvalidOperationException($"client provider \"{declared.Id}\" was not registered on the host: {result.Error}");
        runtime.BindSessionProvider(sessionId, declared.Id, result.Handle);
    }

    /**
     * 恢复会话时让客户端的选择真正生效: 会话里已有的请求头优先于 AgentOptions, 不一致就追加一条 Change。
     * 客户端解析出的模型元数据(推理档位/上下文窗口)同时记到这个会话上 —— 远端没有同名模型的目录快照时,
     * 只有它才能让 `max` 这类档位通过校验。
     */
    internal static void ApplyRoute(HarnessRemoteRuntime runtime, string sessionId, IAgent agent, RemoteModelRoute? route)
    {
        if (route is not { Provider.Length: > 0, Model.Length: > 0 })
            return;
        if (route.Metadata is { } metadata)
            runtime.App.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false)?.RegisterSessionModelInfo(sessionId, InfoFrom(route, metadata));
        var header = RequestHeader.Canonicalize(new EpochHeader(new LlmCallConfig(route.Provider, route.Model, EffortOf(route))));
        if (agent.Session.RequestHeader() is { } current && RequestHeader.Equals(current, header))
            return;
        agent.Session.Append(new RequestHeaderPayload(header, RequestHeaderReasons.Change, true));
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