using System.Collections.Concurrent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Agent;

namespace Dsh.Host;

/** Shared harness resources and ownership, not a remote domain implementation. */
internal sealed class HarnessRemoteRuntime(HarnessApp app, HostSessionRegistry sessions, HostPendingDecisions pending, HarnessSessionTracker tracker)
{
    private readonly ConcurrentDictionary<string, AgentHandle> _handles = new(StringComparer.Ordinal);
    private IDisposable? _acpExecutionRegistration;
    /** 会话级 provider 绑定: 客户端随请求带来的 endpoint/key 只作用于它自己的会话。 */
    private readonly ConcurrentDictionary<(string SessionId, string Provider), IDisposable> _sessionProviders = [];
    /** 已投递规格的摘要: 每条消息都会重新投递凭据, 规格没变时不该重建适配器。 */
    private readonly ConcurrentDictionary<(string SessionId, string Provider), string> _sessionSpecs = [];

    internal HarnessApp App => app;

    /**
     * 新建/恢复会话用的默认模型在需要时才读 settings.yaml。
     * 启动时算一次存成字段的话, 之后用 /model 或 App 里换了模型, 新会话仍旧按老模型开。
     * 命令行显式给了 provider/model 时以它为准, 那是用户当次的意图。
     */
    internal AgentOptions DefaultAgentOptions
    {
        get
        {
            var configured = HarnessSettings.Load(app.Home).ResolveDefaultModel();
            var provider = app.Provider.Length > 0 ? app.Provider : configured?.Provider ?? "";
            var model = app.Model.Length > 0 ? app.Model : configured?.Model ?? "";
            return new AgentOptions(
                provider,
                model,
                app.ReasoningEffort is null ? null : ReasoningEffortId.Create(app.ReasoningEffort));
        }
    }
    internal HostSessionRegistry Sessions => sessions;
    internal HostPendingDecisions Pending => pending;
    internal AgentRegistry Registry => app.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)
        ?? throw new InvalidOperationException("AgentRegistry 未注册");
    internal ISessionPersistence? Persistence => app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, strict: false);
    internal SessionStore Store => app.Ctx.Get<SessionStore>(SessionStore.ServiceName)
        ?? throw new InvalidOperationException("SessionStore 未注册");

    internal IAgent Require(string sessionId)
        => Registry.Get(SessionId.Create(sessionId)) ?? throw new InvalidOperationException($"unknown session: {sessionId}");

    internal void Own(AgentHandle handle) => _handles[handle.Agent.Id.Value] = handle;

    /** 绑定(或替换)某个会话的 provider: 同名 provider 的新规格覆盖旧规格, 旧适配器随之注销。 */
    internal void BindSessionProvider(string sessionId, string provider, IDisposable handle)
    {
        if (_sessionProviders.TryRemove((sessionId, provider), out var previous))
            previous.Dispose();
        _sessionProviders[(sessionId, provider)] = handle;
    }

    /** 这份规格与上次投递的是否不同; 系统里不再保留明文副本, 只比摘要。 */
    internal bool SpecChanged(string sessionId, string provider, string digest)
        => !_sessionSpecs.TryGetValue((sessionId, provider), out var known)
            || !string.Equals(known, digest, StringComparison.Ordinal);

    internal void RememberSpec(string sessionId, string provider, string digest)
        => _sessionSpecs[(sessionId, provider)] = digest;

    /** 该会话是否还有一个活着的适配器: 摘要相同但适配器已被释放时仍要重投一次。 */
    internal bool HasSessionProvider(string sessionId, string provider)
        => _sessionProviders.ContainsKey((sessionId, provider));

    private void ReleaseSessionProviders(string sessionId)
    {
        app.Ctx.Get<LlmRuntime>(LlmRuntime.ServiceName, false)?.UnregisterSessionModelInfos(sessionId);
        foreach (var key in _sessionProviders.Keys.Where(key => string.Equals(key.SessionId, sessionId, StringComparison.Ordinal)).ToList())
        {
            if (_sessionProviders.TryRemove(key, out var handle))
                handle.Dispose();
        }
        foreach (var key in _sessionSpecs.Keys.Where(key => string.Equals(key.SessionId, sessionId, StringComparison.Ordinal)).ToList())
            _sessionSpecs.TryRemove(key, out _);
    }

    internal void Track(IAgent agent) => tracker.Track(agent);

    internal void Release(string sessionId)
    {
        ReleaseSessionProviders(sessionId);
        if (_handles.TryRemove(sessionId, out var handle))
            handle.Dispose.Dispose();
    }

    internal void RegisterAcpExecutionBackend(ExternalAgentSessions agents)
    {
        if (_acpExecutionRegistration is not null)
            return;
        if (app.Ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName, strict: false) is { } router)
            _acpExecutionRegistration = router.RegisterBackend(new AcpAgentExecutionBackend(agents, sessions));
    }

    internal void DisposeHandles()
    {
        _acpExecutionRegistration?.Dispose();
        _acpExecutionRegistration = null;
        foreach (var handle in _handles.Values)
            handle.Dispose.Dispose();
        _handles.Clear();
    }


}
