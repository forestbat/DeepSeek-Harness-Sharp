using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Sdk;

namespace Dsh.Subagent;

public sealed partial class SubagentRuntime : Service, ISubagentService
{
    public const string ServiceName = ISubagentService.ServiceName;
    public const string DelegationContextName = "subagent:delegation";

    private readonly Dictionary<string, ISubagentProvider> _providers = [];
    private readonly List<string> _providerNames = [];
    private readonly Dictionary<SessionId, ISubagentRun> _liveRuns = [];
    private readonly HashSet<SessionId> _closedChildren = [];
    private readonly Dictionary<SessionId, ChildRecord> _children = [];
    private readonly Dictionary<SessionId, ChildLane> _childGates = [];
    private readonly HashSet<ScopeKey> _childScopes = [];
    private readonly Lock _sync = new();

    public SubagentRuntime(Context ctx) : base(ctx, ServiceName)
    {
        ctx.On<SessionDisposedNotification>(notification =>
        {
            lock (_sync)
            {
                _children.Remove(notification.Session.Id);
                foreach (var childId in _children
                             .Where(pair => pair.Value.ParentId == notification.Session.Id)
                             .Select(pair => pair.Key)
                             .ToList())
                {
                    _children.Remove(childId);
                }
            }
        });
        ctx.Get<SystemPrompt>(SystemPrompt.ServiceName, false)?.Context(new PromptContext(
            DelegationContextName,
            context => context.Scope is { } scope && IsChildScope(scope)
                ? ChildCompositionSupport.DelegationContextText
                : ""));
    }

    public static SubagentRuntime Register(Context ctx) => new(ctx);

    public IDisposable RegisterProvider(ISubagentProvider provider)
    {
        lock (_sync)
        {
            if (!_providers.TryAdd(provider.Name, provider))
            {
                throw new SubagentException(
                    $"subagent provider \"{provider.Name}\" is already registered", SubagentErrorCodes.DuplicateProvider);
            }
            _providerNames.Add(provider.Name);
        }
        Ctx.Emit(new SubagentProviderAddedNotification(provider));
        return new DisposeAction(() =>
        {
            lock (_sync)
            {
                if (!_providers.Remove(provider.Name))
                    return;
                _providerNames.Remove(provider.Name);
            }
            Ctx.Emit(new SubagentProviderRemovedNotification(provider.Name));
        });
    }

    public ISubagentProvider? GetProvider(string name)
    {
        lock (_sync)
            return _providers.GetValueOrDefault(name);
    }

    public SubagentProviderInfo? GetProviderInfo(string name)
        => GetProvider(name) is { } provider
            ? new SubagentProviderInfo(provider.Capabilities, provider.InheritsParentContext)
            : null;

    public IReadOnlyList<string> List()
    {
        lock (_sync)
            return _providerNames.ToList();
    }

    public IAgent? GetLive(SessionId id)
    {
        lock (_sync)
            return _liveRuns.GetValueOrDefault(id)?.LocalAgent;
    }

    /** 控制面：中断存活的直系子 agent（任意档位或远端）。未知或非直系 id 返回 false。 */
    public bool CancelChild(SessionId parentId, SessionId childId)
    {
        ISubagentRun? run;
        lock (_sync)
            run = _liveRuns.GetValueOrDefault(childId);
        var unwrapped = run is ObservedRun observed ? observed.Inner : run;
        if (unwrapped is RemoteSubagentRun remote && remote.ParentId == parentId)
        {
            remote.Cancel();
            return true;
        }
        if (GetLiveChild(parentId, childId) is not { } child)
            return false;
        child.Cancel(new AgentCancelCause.User());
        return true;
    }

    private bool InjectLocalChild(
        SessionId parentId,
        SessionId childId,
        ISubagentRun run,
        IAgent? child,
        IReadOnlyList<ContentBlock> content)
    {
        if (child is null || child.Session.Header.ParentSession != parentId)
            return false;
        // 换挡规则：注入是写操作，无头子代先升档（入 SessionStore，从此持久化与 UI 可见）；中断不算写操作，不升档。
        AttachChild(parentId, childId);
        child.Steer(MessageFactory.CreateUserMessage(content));
        return true;
    }

    /** 跨 agent 投递消息：仅支持直系子代或直接父会话。 */
    public async Task<bool> SendMessageAsync(
        IAgent sender,
        string target,
        string? childId,
        IReadOnlyList<ContentBlock> content,
        AgentMessageIntent intent = AgentMessageIntent.Task,
        CancellationToken cancellationToken = default)
    {
        if (string.Equals(target, "child", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(childId))
                throw new SubagentException("send_message with target \"child\" requires childId", SubagentErrorCodes.NoProvider);
            return await SendToChildAsync(sender, SessionId.Create(childId), content, cancellationToken).ConfigureAwait(false);
        }

        if (string.Equals(target, "parent", StringComparison.Ordinal))
            return await SendToParentAsync(sender, content, intent, cancellationToken).ConfigureAwait(false);

        throw new SubagentException(
            $"send_message supports only \"child\" or \"parent\" targets (got \"{target}\"; use agent_message for persistent agents)",
            SubagentErrorCodes.NoProvider);
    }

    /**
     * 给直系子代理投递消息：存活就直接注入，已停止/已结束就用它的会话续跑。
     * 整个判断与投递按子 id 串行化，避免续跑唤醒与结算处置撞在一起。
     */
    private async Task<bool> SendToChildAsync(
        IAgent sender,
        SessionId childId,
        IReadOnlyList<ContentBlock> content,
        CancellationToken cancellationToken)
    {
        using var gate = await EnterChildGateAsync(childId, cancellationToken).ConfigureAwait(false);
        ISubagentRun? run;
        lock (_sync)
            run = _liveRuns.GetValueOrDefault(childId);
        if (run is not null && (IsClosed(childId) || run.Result.IsCompleted))
        {
            await run.DisposeAsync().ConfigureAwait(false);
            Untrack(childId);
            run = null;
        }
        if (run is not null)
        {
            if (!await InjectIntoLiveRunAsync(sender.Id, childId, run, content).ConfigureAwait(false))
            {
                throw new SubagentException(
                    $"child subagent \"{childId.Value}\" is not live (already finished or unknown)",
                    SubagentErrorCodes.ContinuationUnavailable);
            }
            return true;
        }
        return await ResumeStoppedChildAsync(sender, childId, content, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> InjectIntoLiveRunAsync(
        SessionId parentId,
        SessionId childId,
        ISubagentRun run,
        IReadOnlyList<ContentBlock> content)
    {
        var unwrapped = run is ObservedRun observed ? observed.Inner : run;
        if (unwrapped is RemoteSubagentRun remote && remote.ParentId == parentId)
        {
            if (remote.Result.IsCompleted)
                return false;
            try
            {
                return await remote.SendSteerAsync(PlainText(content)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not NotSupportedException and not OperationCanceledException)
            {
                throw new SubagentException(
                    $"child subagent \"{childId.Value}\" failed before receiving message: {error.Message}",
                    SubagentErrorCodes.ContinuationUnavailable);
            }
        }
        return InjectLocalChild(parentId, childId, run, run.LocalAgent, content);
    }

    private async Task<bool> ResumeStoppedChildAsync(
        IAgent parent,
        SessionId childId,
        IReadOnlyList<ContentBlock> content,
        CancellationToken cancellationToken)
    {
        var target = await ResolveStoppedChildAsync(parent.Id, childId, cancellationToken).ConfigureAwait(false);
        if (target is not { } resolved)
        {
            throw new SubagentException(
                $"child subagent \"{childId.Value}\" is not live (already finished or unknown)",
                SubagentErrorCodes.ContinuationUnavailable);
        }
        var (session, descriptor) = resolved;
        var run = InProcessDriver.Resume(
            parent,
            session,
            descriptor,
            CompositionOf(descriptor),
            ResumedAgentOptions(parent, session, descriptor),
            child => ConfirmResumedQuietAsync(childId, child));
        var observed = ObserveRun(descriptor.Provider, parent, run, descriptor);
        try
        {
            run.ResumeWith(MessageFactory.CreateUserMessage(content));
        }
        catch
        {
            await observed.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        _ = CompleteResumedRunAsync(observed);
        return true;
    }

    private async Task<(Session Session, SubagentDescriptorPayload Descriptor)?> ResolveStoppedChildAsync(
        SessionId parentId,
        SessionId childId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ChildRecord? record;
        lock (_sync)
            _children.TryGetValue(childId, out record);
        if (record is not null && record.ParentId != parentId)
            return null;
        var detached = record?.Detached;
        var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        var session = sessions?.Get(childId) ?? detached;
        if (session is null)
            session = await RestorePersistedChildAsync(parentId, childId, cancellationToken).ConfigureAwait(false);
        if (session is null || session.Header.ParentSession != parentId || !session.Header.IsSubagent)
            return null;
        if (sessions is not null && detached is not null && ReferenceEquals(session, detached))
            _ = sessions.TryEnter(session);
        var descriptor = record?.Descriptor
                         ?? SubagentDescriptorPayload.IdentityOf(session)
                         ?? DescriptorFromHeader(session.Header);
        lock (_sync)
        {
            _children[childId] = new ChildRecord
            {
                ParentId = parentId,
                Descriptor = descriptor,
                Detached = sessions?.Get(childId) is null ? detached : null,
            };
        }
        return (session, descriptor);
    }

    private async Task<Session?> RestorePersistedChildAsync(
        SessionId parentId,
        SessionId childId,
        CancellationToken cancellationToken)
    {
        var persistence = Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false);
        if (persistence is null)
            return null;
        try
        {
            if (persistence.Stat(childId) is not { } stat
                || stat.Header.ParentSession != parentId
                || !stat.Header.IsSubagent)
            {
                return null;
            }
            cancellationToken.ThrowIfCancellationRequested();
            using var handle = persistence.Open(childId, SessionAccess.Read);
            var session = SessionRestore.Restore(childId, persistence, handle);
            var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
            if (sessions is not null)
                sessions.Enter(session);
            return session;
        }
        catch (Exception error)
        {
            Ctx.LoggerFor("subagent").Info($"subagent resume: cannot restore {childId.Value}: {error.Message}");
            return null;
        }
    }

    private async Task<bool> ConfirmResumedQuietAsync(SessionId childId, IAgent child)
    {
        using var gate = await EnterChildGateAsync(childId, CancellationToken.None).ConfigureAwait(false);
        if (child.Status == AgentStatus.Running || child is AgentLoopAgent { Inbox.HasPending: true })
            return false;
        lock (_sync)
            _closedChildren.Add(childId);
        return true;
    }

    private async Task CompleteResumedRunAsync(ISubagentRun observed)
    {
        try
        {
            await observed.Result.ConfigureAwait(false);
        }
        catch
        {
            // 失败已经由 subagent/end 通知报告；这里只负责把这次激活释放干净。
        }
        try
        {
            using var gate = await EnterChildGateAsync(observed.Id, CancellationToken.None).ConfigureAwait(false);
            await observed.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Ctx.LoggerFor("subagent").Warn($"resumed subagent \"{observed.Id.Value}\" could not be released: {error.Message}");
        }
    }

    private static ChildComposition CompositionOf(SubagentDescriptorPayload descriptor)
    {
        var filter = descriptor.ToolFilterAllow is not null || descriptor.ToolFilterDeny is not null
            ? new ToolRestriction(descriptor.ToolFilterAllow, descriptor.ToolFilterDeny)
            : null;
        return new ChildComposition(descriptor.Persona, filter, OutputSchema: null);
    }

    private static AgentOptions ResumedAgentOptions(
        IAgent parent,
        Session session,
        SubagentDescriptorPayload descriptor)
    {
        var fallback = ChildCompositionSupport.ParentAgentOptionsForDelegation(parent);
        var persisted = session.RequestHeader()?.Config;
        return new AgentOptions(
            descriptor.AgentProvider ?? persisted?.Provider ?? fallback.Provider,
            descriptor.AgentModel ?? persisted?.Model ?? fallback.Model,
            descriptor.AgentReasoningEffort is { Length: > 0 } effort
                ? ReasoningEffortId.Create(effort)
                : persisted?.ReasoningEffort ?? fallback.ReasoningEffort,
            persisted?.MaxTokens ?? fallback.MaxTokens);
    }

    private static SubagentDescriptorPayload DescriptorFromHeader(SessionHeader header)
        => new(
            SubagentDescriptorPayload.CurrentVersion,
            header.SubagentMode ?? SubagentDescriptorPayload.OneShotMode,
            header.SubagentProvider ?? "",
            header.SubagentLabel);

    private async Task<IDisposable> EnterChildGateAsync(SessionId childId, CancellationToken cancellationToken)
    {
        ChildLane lane;
        lock (_sync)
        {
            if (!_childGates.TryGetValue(childId, out lane!))
                _childGates[childId] = lane = new ChildLane();
            lane.Users++;
        }
        try
        {
            await lane.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            lock (_sync)
            {
                if (--lane.Users == 0)
                    _childGates.Remove(childId);
            }
            throw;
        }
        return new GateRelease(this, childId, lane);
    }

    private void ExitChildGate(SessionId childId, ChildLane lane)
    {
        lane.Gate.Release();
        lock (_sync)
        {
            if (--lane.Users == 0)
                _childGates.Remove(childId);
        }
    }

    private bool IsClosed(SessionId childId)
    {
        lock (_sync)
            return _closedChildren.Contains(childId);
    }

    /** 升档：把纯内存的无头子会话接入 SessionStore（Announce 触发持久化全量回填）。已在店内的子代为 no-op。 */
    public bool AttachChild(SessionId parentId, SessionId childId)
    {
        if (GetLiveChild(parentId, childId) is not { } child)
            return false;
        if (Ctx.Get<SessionStore>(SessionStore.ServiceName, false) is not { } sessions)
            return false;
        // TryEnter 把"已在店里"与"登记成功"合进同一把锁: 并发注入/升档同一子会话时不会撞 already live。
        _ = sessions.TryEnter(child.Session);
        return true;
    }

    public async Task<ISubagentRun> StartAsync(string name, SubagentStartRequest request)
    {
        var provider = ExpectProvider(name);
        AssertCapabilities(provider, request);
        DelegationDepth.AssertSubagentMaxDepth(request.MaxDepth);
        if (request.OutputSchema is { } schema)
            AssertObjectSchema(schema);
        var childOptions = ChildCompositionSupport.ResolveChildAgentOptions(request.Parent, request.AgentOptions);
        var descriptor = SubagentDescriptorPayload.OneShot(
            name,
            request.Label,
            agentProvider: childOptions.Provider,
            agentModel: childOptions.Model,
            agentReasoningEffort: childOptions.ReasoningEffort?.Value,
            persona: request.Persona,
            toolFilterAllow: request.ToolFilter?.Allow?.ToArray(),
            toolFilterDeny: request.ToolFilter?.Deny?.ToArray());
        var resolved = new ResolvedSubagentStartRequest(
            request, descriptor);
        return ObserveRun(name, request.Parent, await provider.StartAsync(resolved).ConfigureAwait(false), descriptor);
    }

    public Task<ISubagentRun> StartAsync(
        string name,
        SubagentStartRequest request,
        string? targetId,
        AgentBackendKind? backend = null)
    {
        if (AgentTargetResolver.IsLocalTarget(targetId, backend))
            return StartAsync(name, request);

        AssertSupportedRemoteDelegation(
            GetProvider(name)?.InheritsParentContext == true,
            request.ToolFilter is not null,
            request.OutputSchema is not null);
        DelegationDepth.AssertSubagentMaxDepth(request.MaxDepth);
        var childDepth = DelegationDepth.ResolveChildDepth(request.Parent, request.MaxDepth);
        ValidateRemoteAgentOptions(targetId, backend, request.AgentOptions, request.Persona);
        var router = Ctx.Get<AgentExecutionRouter>(AgentExecutionRouter.ServiceName, false)
            ?? throw new SubagentException(
                "remote subagent execution requires the agentExecutionRouter service",
                SubagentErrorCodes.NoProvider);
        var remote = new RemoteSubagentRun(router, request, targetId, backend, childDepth);
        return Task.FromResult(ObserveRun(name, request.Parent, remote));
    }

    internal static void AssertSupportedRemoteDelegation(
        bool inheritsParentContext,
        bool hasToolFilter,
        bool hasOutputSchema)
    {
        if (inheritsParentContext)
        {
            throw new SubagentException(
                "remote subagent execution does not support forked parent context",
                SubagentErrorCodes.UnsupportedCapability);
        }
        if (hasToolFilter)
        {
            throw new SubagentException(
                "remote subagent execution does not support toolFilter",
                SubagentErrorCodes.UnsupportedCapability);
        }
        if (hasOutputSchema)
        {
            throw new SubagentException(
                "remote subagent execution does not support structured output (outputSchema)",
                SubagentErrorCodes.UnsupportedCapability);
        }
    }

    private static void ValidateRemoteAgentOptions(
        string? targetId,
        AgentBackendKind? backend,
        AgentOptions? options,
        string? persona)
    {
        if (AgentTargetResolver.FindUnsupportedRemoteOptionError(targetId, backend, options, persona) is { } error)
            throw new SubagentException(error, SubagentErrorCodes.UnsupportedCapability);
    }

    private async Task<bool> SendToParentAsync(
        IAgent sender,
        IReadOnlyList<ContentBlock> content,
        AgentMessageIntent intent,
        CancellationToken cancellationToken)
    {
        var parentSessionId = sender.Session.Header.ParentSession
            ?? throw new SubagentException("current session has no parent session", SubagentErrorCodes.ContinuationUnavailable);
        var agents = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        var parentAgent = agents?.Get(parentSessionId);
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        var text = PlainText(content);

        if (bus is not null)
        {
            var trust = AgentEnvelopeFactory.ResolveAgentTrust(AgentTurnAttribution.Current);
            var targetAgentId = parentAgent?.AgentId ?? AgentId.FromSession(parentSessionId);
            var envelope = AgentEnvelopeFactory.Create(
                targetAgentId,
                AgentEnvelopeFactory.PrincipalForAgent(sender, useSubagentLabel: true),
                trust,
                intent,
                text,
                targetSessionId: parentSessionId,
                envelopePrefix: "subagent-parent",
                downgradeControl: true);
            var delivery = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            if (delivery.Status == AgentDeliveryStatus.Rejected)
            {
                throw new SubagentException(
                    delivery.Reason ?? "message to parent was rejected",
                    SubagentErrorCodes.ContinuationUnavailable);
            }
            return true;
        }

        if (parentAgent is null)
        {
            throw new SubagentException(
                $"parent session \"{parentSessionId}\" is not live",
                SubagentErrorCodes.ContinuationUnavailable);
        }
        DeliverDirect(parentAgent, content, intent);
        return true;
    }

    private static void DeliverDirect(IAgent target, IReadOnlyList<ContentBlock> content, AgentMessageIntent intent)
    {
        var message = MessageFactory.CreateUserMessage(content);
        if (intent == AgentMessageIntent.Steer)
            target.Steer(message);
        else
            target.Followup(message);
    }

    private static string PlainText(IReadOnlyList<ContentBlock> content)
        => string.Concat(content.OfType<TextBlock>().Select(block => block.Text));

    private IAgent? GetLiveChild(SessionId parentId, SessionId childId)
    {
        lock (_sync)
        {
            var child = _liveRuns.GetValueOrDefault(childId)?.LocalAgent;
            return child is not null && child.Session.Header.ParentSession == parentId ? child : null;
        }
    }

    private ISubagentProvider ExpectProvider(string name)
        => GetProvider(name)
            ?? throw new SubagentException(
                $"subagent provider \"{name}\" is not registered", SubagentErrorCodes.NoProvider);

    private static void AssertCapabilities(ISubagentProvider provider, SubagentStartRequest request)
    {
        AssertCapability(request.AgentOptions is not null, provider.Capabilities.AgentOptions, provider.Name, "child agentOptions");
        AssertCapability(request.OutputSchema is not null, provider.Capabilities.OutputSchema, provider.Name, "structured output (outputSchema)");
        AssertCapability(request.MaxDepth is not null, provider.Capabilities.DepthLimit, provider.Name, "depthLimit (maxDepth)");
        AssertCapability(request.ToolFilter is not null, provider.Capabilities.ToolFilter, provider.Name, "toolFilter");
        AssertCapability(request.Persona is not null, provider.Capabilities.Persona, provider.Name, "persona");
    }

    private static void AssertCapability(bool requested, bool supported, string providerName, string feature)
    {
        if (requested && !supported)
        {
            throw new SubagentException(
                $"subagent provider \"{providerName}\" does not support {feature}",
                SubagentErrorCodes.UnsupportedCapability);
        }
    }

    private static void AssertObjectSchema(System.Text.Json.Nodes.JsonObject schema)
    {
        JsonSchemaValidator.AssertSupported(schema);
        if (schema["type"] is not System.Text.Json.Nodes.JsonValue type
            || !type.TryGetValue<string>(out var typeText)
            || typeText != "object")
        {
            throw new HarnessException(
                "schema.type must be \"object\" (structured output is object-rooted)", "INVALID_JSON_SCHEMA");
        }
    }

    private ISubagentRun ObserveRun(
        string providerName,
        IAgent parent,
        ISubagentRun run,
        SubagentDescriptorPayload? descriptor = null)
    {
        if (descriptor is not null)
        {
            lock (_sync)
            {
                _children[run.Id] = _children.TryGetValue(run.Id, out var existing)
                    ? new ChildRecord { ParentId = existing.ParentId, Descriptor = descriptor, Detached = existing.Detached }
                    : new ChildRecord { ParentId = parent.Id, Descriptor = descriptor };
            }
        }
        var info = new SubagentRunInfo(Guid.NewGuid().ToString(), providerName, run.Id, run.LocalAgent is not null);
        var observed = new ObservedRun(run, this, parent.Id);
        Track(run.Id, observed);
        Ctx.Events.Emit(DshScope.ScopeTarget(Ctx, parent.ScopeKey), new SubagentStartNotification(info));
        // 全局广播"树变了": 宿主据此推给客户端, 界面不用轮询就能看到新子代理。
        Ctx.Events.Emit(new SubagentTreeChangedNotification(parent.Id, run.Id, Live: true));
        // Callers await the observed result, so the end notification is out before the delegating tool returns.
        observed.Result = ObserveEndAsync(info, run, parent.ScopeKey);
        return observed;
    }

    private async Task<SubagentResult> ObserveEndAsync(SubagentRunInfo info, ISubagentRun run, ScopeKey parentScope)
    {
        SubagentResult result;
        try
        {
            result = await run.Result.ConfigureAwait(false);
        }
        catch
        {
            EmitEnd(parentScope, info, SubagentStopReason.Error, null, null);
            throw;
        }

        EmitEnd(parentScope, info, result.StopReason, result.Output.Count > 0 ? result.Output : null, result.Interruption);
        return result;
    }

    private void EmitEnd(
        ScopeKey parentScope,
        SubagentRunInfo info,
        SubagentStopReason stopReason,
        IReadOnlyList<ContentBlock>? output,
        SubagentInterruptionSnapshot? interruption)
        => Ctx.Events.Emit(
            DshScope.ScopeTarget(Ctx, parentScope),
            new SubagentEndNotification(
                new SubagentRunEndInfo(info.RunId, info.Provider, info.Id, info.Local, stopReason, output, interruption)));

    private void Track(SessionId id, ISubagentRun run)
    {
        lock (_sync)
        {
            _liveRuns[id] = run;
            _closedChildren.Remove(id);
        }
    }

    private void Untrack(SessionId id)
    {
        lock (_sync)
        {
            _liveRuns.Remove(id);
            _closedChildren.Remove(id);
        }
    }

    private void RetainDetachedSession(SessionId childId, Session session)
    {
        var sessions = Ctx.Get<SessionStore>(SessionStore.ServiceName, false);
        lock (_sync)
        {
            if (!_children.TryGetValue(childId, out var record))
                return;
            record.Detached = sessions?.Get(session.Id) is null ? session : null;
        }
    }

    // 驱动器在子 agent 构造后、首个 prompt 装配前调用；子 agent 存续期间 scope 一直属于子会话，run 处置时移除。
    internal void NoteChildScope(ScopeKey scope)
    {
        lock (_sync)
            _childScopes.Add(scope);
    }

    private void ForgetChildScope(ScopeKey scope)
    {
        lock (_sync)
            _childScopes.Remove(scope);
    }

    private bool IsChildScope(ScopeKey scope)
    {
        lock (_sync)
            return _childScopes.Contains(scope);
    }

    private sealed class RemoteSubagentRun : ISubagentRun
    {
        private readonly RemoteAgentExecutionSession _session;

        public RemoteSubagentRun(
            AgentExecutionRouter router,
            SubagentStartRequest request,
            string? targetId,
            AgentBackendKind? backend,
            int childDepth)
        {
            ParentId = request.Parent.Id;
            Id = SessionId.Create($"remote-{Guid.NewGuid():N}");
            _session = new RemoteAgentExecutionSession(
                router,
                request.Signal,
                bindParentSignal: !request.Background,
                cancelOnDispose: false);
            Result = DriveAsync(request, targetId, backend, childDepth);
        }

        public SessionId ParentId { get; }
        public SessionId Id { get; }
        public IAgent? LocalAgent => null;
        public Task<SubagentResult> Result { get; }

        public void Cancel() => _session.Cancel();

        public Task<bool> SendSteerAsync(string message) => _session.SendSteerAsync(message);

        public Task DisposeAsync() => _session.DisposeAsync().AsTask();

        private async Task<SubagentResult> DriveAsync(
            SubagentStartRequest request,
            string? targetId,
            AgentBackendKind? backend,
            int childDepth)
        {
            try
            {
                var dispatch = new AgentDispatchRequest(
                    TargetId: string.IsNullOrWhiteSpace(targetId) ? null : targetId,
                    PreferredBackend: backend,
                    Prompt: PlainText(request.Prompt),
                    Cwd: request.Parent.Session.WorkingDirectory,
                    Name: request.Label,
                    WaitForCompletion: false,
                    Sender: new MessagePrincipal(
                        PrincipalKind.Agent,
                        request.Parent.AgentId.Value,
                        request.Parent.Id.Value),
                    AgentPreset: request.Persona,
                    DelegationDepth: childDepth,
                    EnforceDelegationDepth: request.MaxDepth is not null,
                    AgentOptions: request.AgentOptions);
                var snapshot = await _session.DispatchAndWaitAsync(dispatch, AgentExecutionHandlePolling.RemoteExecutionWaitTimeout).ConfigureAwait(false);
                return ToSubagentResult(snapshot);
            }
            catch (OperationCanceledException) when (_session.IsCancellationRequested)
            {
                return new SubagentResult
                {
                    Output = [],
                    StopReason = SubagentStopReason.Aborted,
                };
            }
            catch (Exception error)
            {
                return new SubagentResult
                {
                    Output = [],
                    StopReason = SubagentStopReason.Error,
                    Diagnostic = error.Message,
                };
            }
        }

        private static SubagentResult ToSubagentResult(AgentExecutionSnapshot snapshot)
        {
            var (succeeded, cancelled, output, error) = AgentExecutionSnapshotFactory.ExtractTerminalOutcome(snapshot, "remote agent failed");
            return new SubagentResult
            {
                Output = output,
                StopReason = succeeded ? SubagentStopReason.Completed : cancelled ? SubagentStopReason.Aborted : SubagentStopReason.Error,
                Diagnostic = error,
            };
        }
    }

    private sealed class ChildRecord
    {
        public required SessionId ParentId { get; init; }
        public required SubagentDescriptorPayload Descriptor { get; set; }
        public Session? Detached { get; set; }
    }

    private sealed class ChildLane
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int Users { get; set; }
    }

    private sealed class GateRelease(SubagentRuntime owner, SessionId childId, ChildLane lane) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                owner.ExitChildGate(childId, lane);
        }
    }

    private sealed class ObservedRun : ISubagentRun
    {
        private readonly ISubagentRun _inner;
        private readonly SubagentRuntime _owner;
        private readonly SessionId _parentId;
        private readonly Lock _disposeGate = new();
        private Task? _disposal;

        public ObservedRun(ISubagentRun inner, SubagentRuntime owner, SessionId parentId)
        {
            _inner = inner;
            _owner = owner;
            _parentId = parentId;
            Result = inner.Result;
        }

        internal ISubagentRun Inner => _inner;

        public SessionId Id => _inner.Id;

        public IAgent? LocalAgent => _inner.LocalAgent;

        /** Completes after the run's end notification has been emitted (set by ObserveRun). */
        public Task<SubagentResult> Result { get; set; }

        public Task DisposeAsync()
        {
            lock (_disposeGate)
                return _disposal ??= DisposeCoreAsync();
        }

        private async Task DisposeCoreAsync()
        {
            var agent = _inner.LocalAgent as AgentLoopAgent;
            try
            {
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _owner.Untrack(_inner.Id);
                if (agent is not null)
                {
                    _owner.ForgetChildScope(agent.ScopeKey);
                    _owner.RetainDetachedSession(_inner.Id, agent.Session);
                }
                // 收尾也要广播: 不推的话界面上的绿点要等到下一次轮询才会灭。
                _owner.Ctx.Events.Emit(new SubagentTreeChangedNotification(_parentId, _inner.Id, Live: false));
            }
        }
    }

    private sealed class DisposeAction(Action dispose) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            dispose();
        }
    }
}
