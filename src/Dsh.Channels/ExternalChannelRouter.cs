using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Channels;

public sealed class ExternalChannelRouter : Service, IExternalChannelRouter, IAsyncDisposable, IDisposable
{
    private const string BindingsFileName = "bindings.json";
    private const string TriggersFileName = "triggers.json";
    private const string DedupFileName = "dedup.json";
    private const string DedupLogFileName = "dedup.jsonl";
    private const int MaxDedupEntries = 10_000;
    private const int MaxPendingReplies = 4096;
    private const long PendingReplyTtlMs = 3_600_000;
    private const int MaxOutboundReplyAttempts = 2;
    private const string InlineSecretPrefix = "inline:";
    private static readonly string[] ScopedSecretSuffixes =
    [
        ":botToken",
        ":webhookKey",
        ":signSecret",
        ":encryptKey",
        ":encodingAesKey",
        ":receiveId",
    ];
    private static readonly string[] ScopedBindingSecretKeys =
    [
        "secret",
        "encryptKey",
        "signSecret",
        "botToken",
        "webhookKey",
        "encodingAesKey",
    ];
    private static readonly TimeSpan OutboundHttpTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan OutboundRetryDelay = TimeSpan.FromMilliseconds(250);

    private enum InFlightDeliveryOutcome
    {
        Accepted,
        Rejected,
    }

    internal readonly record struct TriggerFireResult(int FiredCount, int RejectedCount);

    internal sealed record PendingReplyRoute(
        string BindingId,
        long BindingRevision,
        string ChannelKey,
        string? ThreadId,
        string? ExternalMessageId,
        long CreatedAtMs);

    private readonly record struct DedupReservation(
        bool AlreadySeen,
        Task<InFlightDeliveryOutcome>? WaitForInFlight,
        TaskCompletionSource<InFlightDeliveryOutcome>? InFlightTcs);

    private readonly record struct ReplyTarget(
        PendingReplyRoute Route,
        ChannelBinding Binding,
        IExternalChannelAdapter Adapter);

    private readonly TimeProvider _clock;
    private readonly string? _channelsDirectory;
    private readonly Lock _stateLock = new();
    private readonly RevisionSnapshotPersister<ChannelBindingsDocument> _bindingsPersister = new();
    private readonly RevisionSnapshotPersister<AutomationTriggersDocument> _triggersPersister = new();
    private readonly SemaphoreSlim _dedupIoLock = new(1, 1);
    private int _dedupLogLines;
    private readonly Dictionary<string, IExternalChannelAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ChannelBinding> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _bindingRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AutomationTriggerRule> _triggers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);
    private readonly Queue<string> _dedupOrder = new();
    private readonly HashSet<string> _dedupSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<InFlightDeliveryOutcome>> _inFlightDedup = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingReplyRoute> _pendingReplies = new(StringComparer.Ordinal);
    private readonly AutomationTriggerEngine _triggerEngine;
    private int _disposed;

    public ExternalChannelRouter(Context ctx, TimeProvider? clock = null, string? channelsDirectory = null)
        : base(ctx, IExternalChannelRouter.ServiceName)
    {
        _clock = clock ?? TimeProvider.System;
        _channelsDirectory = ChannelStorage.ResolveChannelsDirectory(ctx, channelsDirectory);
        if (_channelsDirectory is null)
        {
            ctx.LoggerFor("channels").Warn(
                "Channel persistence is disabled because neither plugins.\"@deepseek-ai/dsh-channels\".channelsDir nor dshHomePath/DshPaths is configured; bindings, triggers, and dedup history will stay in memory only.");
        }
        _triggerEngine = new AutomationTriggerEngine(ctx, this);
        LoadFromDisk();
    }

    public TimeProvider Clock => _clock;

    public IDisposable RegisterAdapter(IExternalChannelAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentException.ThrowIfNullOrWhiteSpace(adapter.AdapterKind);
        lock (_stateLock)
            _adapters[adapter.AdapterKind] = adapter;
        return new CallbackDisposable(() =>
        {
            lock (_stateLock)
            {
                if (_adapters.TryGetValue(adapter.AdapterKind, out var current) && ReferenceEquals(current, adapter))
                    _adapters.Remove(adapter.AdapterKind);
            }
        });
    }

    public IReadOnlyList<string> ListAdapterKinds()
    {
        lock (_stateLock)
            return [.. _adapters.Keys.OrderBy(kind => kind, StringComparer.OrdinalIgnoreCase)];
    }

    public void SetSecret(string secretRef, string secretValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretRef);
        ArgumentNullException.ThrowIfNull(secretValue);
        lock (_stateLock)
            _secrets[secretRef] = secretValue;
    }

    public IReadOnlyList<string> ListSecretRefs()
    {
        lock (_stateLock)
        {
            return [.. _secrets.Keys
                .Where(key => !IsScopedSecretKey(key))
                .OrderBy(key => key, StringComparer.Ordinal)];
        }
    }

    public bool HasSecret(ChannelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!string.IsNullOrWhiteSpace(binding.SecretRef))
        {
            if (binding.SecretRef.StartsWith(InlineSecretPrefix, StringComparison.Ordinal))
                return binding.SecretRef.Length > InlineSecretPrefix.Length;
            lock (_stateLock)
            {
                if (HasStoredRefOrScopedSecretLocked(binding.SecretRef))
                    return true;
            }
        }
        if (binding.Metadata is not null)
        {
            foreach (var key in ScopedBindingSecretKeys)
            {
                if (binding.Metadata.TryGetValue(key, out var inline) && !string.IsNullOrEmpty(inline))
                    return true;
            }
        }
        return false;
    }

    private static bool IsScopedSecretKey(string key)
    {
        foreach (var suffix in ScopedSecretSuffixes)
        {
            if (key.EndsWith(suffix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool HasStoredRefOrScopedSecretLocked(string secretRef)
    {
        if (_secrets.TryGetValue(secretRef, out var stored) && !string.IsNullOrEmpty(stored))
            return true;
        foreach (var suffix in ScopedSecretSuffixes)
        {
            if (_secrets.TryGetValue($"{secretRef}{suffix}", out var scoped) && !string.IsNullOrEmpty(scoped))
                return true;
        }
        return false;
    }

    public string? ResolveSecret(ChannelBinding binding)
    {
        if (!string.IsNullOrWhiteSpace(binding.SecretRef))
        {
            if (ResolveSecretByRef(binding.SecretRef) is { } stored)
                return stored;
            if (binding.SecretRef.StartsWith(InlineSecretPrefix, StringComparison.Ordinal))
                return binding.SecretRef[InlineSecretPrefix.Length..];
        }
        if (binding.Metadata is not null && binding.Metadata.TryGetValue("secret", out var inline) && !string.IsNullOrEmpty(inline))
            return inline;
        return null;
    }

    internal string? ResolveSecretByRef(string? secretRef)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
            return null;
        lock (_stateLock)
            return _secrets.GetValueOrDefault(secretRef);
    }

    public string? ResolveBotToken(ChannelBinding binding, string adapterKind)
        => ResolveAdapterSecret(binding, adapterKind, "botToken");

    internal string? ResolveWebhookKey(ChannelBinding binding, string adapterKind)
        => ResolveAdapterSecret(binding, adapterKind, "webhookKey");

    internal string? ResolveOutboundSignSecret(ChannelBinding binding, string adapterKind)
        => ResolveAdapterSecret(binding, adapterKind, "signSecret")
            ?? ResolveSecret(binding)
            ?? ResolveSecretByRef(adapterKind)
            ?? (!string.Equals(binding.AdapterKind, adapterKind, StringComparison.OrdinalIgnoreCase)
                ? ResolveSecretByRef(binding.AdapterKind)
                : null);

    private string? ResolveAdapterSecret(ChannelBinding binding, string adapterKind, string keyName)
    {
        if (binding.Metadata is not null && binding.Metadata.TryGetValue(keyName, out var metaVal) && !string.IsNullOrEmpty(metaVal))
            return metaVal;

        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(binding.SecretRef)
                && _secrets.TryGetValue($"{binding.SecretRef}:{keyName}", out var scoped))
            {
                return scoped;
            }
            if (_secrets.TryGetValue($"{binding.BindingId}:{keyName}", out var bindingSecret))
                return bindingSecret;
            if (_secrets.TryGetValue($"{adapterKind}:{keyName}", out var adapterSecret))
                return adapterSecret;
            if (!string.Equals(binding.AdapterKind, adapterKind, StringComparison.OrdinalIgnoreCase)
                && _secrets.TryGetValue($"{binding.AdapterKind}:{keyName}", out var rawAdapterSecret))
            {
                return rawAdapterSecret;
            }
        }
        return null;
    }

    public ChannelBinding Bind(ChannelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.BindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.AdapterKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.ChannelKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(binding.TargetAgentId.Value);
        ValidateTargetAgentExists(binding.TargetAgentId);

        var normalized = binding.CreatedAt > 0
            ? binding
            : binding with { CreatedAt = _clock.GetUtcNow().ToUnixTimeMilliseconds() };

        long targetRevision;
        lock (_stateLock)
        {
            _bindings[normalized.BindingId] = normalized;
            _bindingRevisions[normalized.BindingId] = _bindingRevisions.GetValueOrDefault(normalized.BindingId) + 1;
            RemovePendingRepliesForBindingLocked(normalized.BindingId);
            targetRevision = _bindingsPersister.MarkDirty();
        }
        PersistLatestBindingsSync(targetRevision);
        _triggerEngine.EnsureSubscribed();
        return normalized;
    }

    public bool Unbind(string bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId))
            return false;
        long? targetRevision = null;
        bool removed;
        lock (_stateLock)
        {
            removed = _bindings.Remove(bindingId);
            if (removed)
            {
                _bindingRevisions.Remove(bindingId);
                RemovePendingRepliesForBindingLocked(bindingId);
                targetRevision = _bindingsPersister.MarkDirty();
            }
        }
        if (targetRevision is { } rev)
            PersistLatestBindingsSync(rev);
        return removed;
    }

    public IReadOnlyList<ChannelBinding> ListBindings()
    {
        lock (_stateLock)
            return _bindings.Values.OrderBy(b => b.CreatedAt).ThenBy(b => b.BindingId, StringComparer.Ordinal).ToList();
    }

    public IReadOnlyList<ChannelBinding> FindBindings(string adapterKind, string? channelKey = null, string? bindingId = null)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(bindingId))
            {
                return _bindings.TryGetValue(bindingId, out var exact)
                    && BindingMatches(exact, adapterKind, channelKey)
                    ? [exact]
                    : [];
            }

            return _bindings.Values
                .Where(b => BindingMatches(b, adapterKind, channelKey))
                .OrderByDescending(b => string.Equals(b.ChannelKey, channelKey, StringComparison.OrdinalIgnoreCase))
                .ThenBy(b => b.CreatedAt)
                .ToList();
        }
    }

    public async Task<AgentDeliveryResult> DispatchInboundAsync(ChannelInboundMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var (binding, bindingRevision) = ResolveBindingForInboundWithRevision(message);
        var envelopeId = $"ch-{Guid.NewGuid():N}";
        if (ValidateInboundRoute(binding, envelopeId) is { } rejected)
            return rejected;

        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return RejectedResult(
                envelopeId,
                binding!.TargetAgentId,
                "IAgentMessageBus is not available; register AgentMessageBus in the host Context (for example via HarnessComposer / Dsh.Agent) before dispatching inbound channel messages.");

        var dedupKey = string.IsNullOrWhiteSpace(message.ExternalMessageId) ? null : $"{binding!.BindingId}:{message.ExternalMessageId}";
        var reservation = ReserveDedup(dedupKey);
        if (reservation.AlreadySeen)
            return DeduplicatedResult(envelopeId, binding!.TargetAgentId);
        if (reservation.WaitForInFlight is { } waitTask)
            return await JoinInFlightAsync(waitTask, envelopeId, binding!.TargetAgentId, cancellationToken).ConfigureAwait(false);

        return await ExecuteInboundDispatchAsync(
            binding!,
            bindingRevision,
            bus,
            message,
            envelopeId,
            dedupKey,
            reservation.InFlightTcs,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SendOutboundAsync(ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var (binding, adapter) = ResolveOutboundTarget(message.BindingId);
        await SendWithTimeoutAsync(adapter, binding, message, cancellationToken).ConfigureAwait(false);
    }

    public AutomationTriggerRule AddTrigger(AutomationTriggerRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.RuleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.SourceKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.EventPattern);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.TargetAgentId.Value);
        ValidateTargetAgentExists(rule.TargetAgentId);

        var normalized = rule.CreatedAt > 0
            ? rule
            : rule with { CreatedAt = _clock.GetUtcNow().ToUnixTimeMilliseconds() };

        long targetRevision;
        lock (_stateLock)
        {
            _triggers[normalized.RuleId] = normalized;
            targetRevision = _triggersPersister.MarkDirty();
        }
        PersistLatestTriggersSync(targetRevision);
        _triggerEngine.EnsureSubscribed();
        return normalized;
    }

    public bool RemoveTrigger(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
            return false;
        long? targetRevision = null;
        bool removed;
        lock (_stateLock)
        {
            removed = _triggers.Remove(ruleId);
            if (removed)
                targetRevision = _triggersPersister.MarkDirty();
        }
        if (targetRevision is { } rev)
            PersistLatestTriggersSync(rev);
        return removed;
    }

    public IReadOnlyList<AutomationTriggerRule> ListTriggers()
    {
        lock (_stateLock)
            return _triggers.Values.OrderBy(t => t.CreatedAt).ThenBy(t => t.RuleId, StringComparer.Ordinal).ToList();
    }

    public async Task<int> FireTriggerAsync(string sourceKind, string eventName, string payloadSummary, CancellationToken cancellationToken = default)
        => (await FireTriggerWithStatusAsync(sourceKind, eventName, payloadSummary, deliveryId: null, cancellationToken).ConfigureAwait(false)).FiredCount;

    internal async Task<TriggerFireResult> FireTriggerWithStatusAsync(
        string sourceKind,
        string eventName,
        string payloadSummary,
        string? deliveryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventName);

        var matching = ListTriggers()
            .Where(rule => rule.Enabled
                && AutomationTriggerEngine.MatchesSourceKind(rule.SourceKind, sourceKind, eventName)
                && AutomationTriggerEngine.MatchesEventPattern(rule.EventPattern, eventName))
            .ToList();
        if (matching.Count == 0)
            return new TriggerFireResult(0, 0);

        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return new TriggerFireResult(0, matching.Count);

        var fired = 0;
        var rejected = 0;
        var now = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var trustLevel = AgentEnvelopeFactory.ResolveTriggerTrust(IsExternalSource(sourceKind));
        foreach (var rule in matching)
        {
            var (ruleFired, ruleRejected) = await FireSingleTriggerAsync(
                rule,
                bus,
                sourceKind,
                eventName,
                payloadSummary,
                deliveryId,
                trustLevel,
                now,
                cancellationToken).ConfigureAwait(false);
            fired += ruleFired;
            rejected += ruleRejected;
        }
        return new TriggerFireResult(fired, rejected);
    }

    internal bool HasPendingReply(string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
            return false;
        lock (_stateLock)
            return _pendingReplies.ContainsKey(correlationId);
    }

    internal async Task TryForwardAgentReplyAsync(
        AgentRuntimeEvent runtimeEvent,
        string? capturedReplyText,
        CancellationToken cancellationToken)
    {
        if (runtimeEvent.Kind != AgentRuntimeEventKind.TurnCompleted
            || string.IsNullOrWhiteSpace(runtimeEvent.CorrelationId)
            || TakePendingReplyTarget(runtimeEvent.CorrelationId) is not { } target)
        {
            return;
        }
        if (string.IsNullOrWhiteSpace(capturedReplyText))
            return;

        var outbound = new ChannelOutboundMessage(
            target.Route.BindingId,
            capturedReplyText,
            target.Route.ThreadId,
            target.Route.ExternalMessageId,
            target.Route.ChannelKey);
        await SendReplyWithRetriesAsync(runtimeEvent, target, outbound, cancellationToken).ConfigureAwait(false);
    }

    internal string? ExtractReplyText(AgentRuntimeEvent runtimeEvent)
    {
        if (!string.IsNullOrWhiteSpace(runtimeEvent.Detail))
            return runtimeEvent.Detail;

        var registry = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        var agent = registry is null ? null : ResolveTargetAgent(registry, runtimeEvent);
        if (agent is null)
            return null;

        var assistantEvent = agent.Session.LastOwnEventWhere(ev =>
            ev.Data is TurnStartPayload
            || (ev.Data is AssistantMessagePayload payload && !string.IsNullOrWhiteSpace(ExtractAssistantText(payload.Message))));
        if (assistantEvent?.Data is not AssistantMessagePayload assistant)
            return null;

        var text = ExtractAssistantText(assistant.Message);
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    protected override bool Check() => Volatile.Read(ref _disposed) == 0;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _triggerEngine.DisposeAsync().ConfigureAwait(false);
        await _bindingsPersister.DisposeAsync().ConfigureAwait(false);
        await _triggersPersister.DisposeAsync().ConfigureAwait(false);
        _dedupIoLock.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _triggerEngine.Dispose();
        _bindingsPersister.Dispose();
        _triggersPersister.Dispose();
        _dedupIoLock.Dispose();
    }

    private async Task<AgentDeliveryResult> ExecuteInboundDispatchAsync(
        ChannelBinding binding,
        long bindingRevision,
        IAgentMessageBus bus,
        ChannelInboundMessage message,
        string envelopeId,
        string? dedupKey,
        TaskCompletionSource<InFlightDeliveryOutcome>? inFlightTcs,
        CancellationToken cancellationToken)
    {
        string? registeredCorrelation = null;
        var delivered = false;
        try
        {
            _triggerEngine.EnsureSubscribed(bus);
            registeredCorrelation = TryRegisterPendingReply(binding, bindingRevision, message, envelopeId);
            var envelope = BuildInboundEnvelope(binding, message, envelopeId, dedupKey);
            var result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            if (result.Status != AgentDeliveryStatus.Rejected)
            {
                delivered = true;
                await PersistDedupIfNeededAsync(dedupKey, cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        finally
        {
            CompleteInboundReservation(dedupKey, inFlightTcs, registeredCorrelation, delivered);
        }
    }

    private AgentEnvelope BuildInboundEnvelope(
        ChannelBinding binding,
        ChannelInboundMessage message,
        string envelopeId,
        string? dedupKey)
    {
        var correlationId = BuildInboundCorrelationId(binding.BindingId, message, envelopeId);
        var sender = new MessagePrincipal(
            PrincipalKind.ExternalChannel,
            message.SenderId,
            string.IsNullOrWhiteSpace(message.SenderName) ? message.SenderId : message.SenderName,
            ChannelId: binding.BindingId);
        return AgentEnvelopeFactory.Create(
            binding.TargetAgentId,
            sender,
            ResolveTrustLevel(binding, message),
            AgentMessageIntent.Task,
            message.Body,
            correlationId: correlationId,
            idempotencyKey: dedupKey ?? envelopeId,
            createdAt: message.Timestamp > 0 ? message.Timestamp : _clock.GetUtcNow().ToUnixTimeMilliseconds(),
            wakeIfSuspended: true,
            metadata: BuildInboundMetadata(binding, message),
            downgradeControl: true,
            envelopeId: envelopeId);
    }

    private string? TryRegisterPendingReply(
        ChannelBinding binding,
        long bindingRevision,
        ChannelInboundMessage message,
        string envelopeId)
    {
        if (string.IsNullOrWhiteSpace(binding.OutboundUrl) || IsAutoReplyDisabled(binding))
            return null;
        var correlationId = BuildInboundCorrelationId(binding.BindingId, message, envelopeId);
        var replyChannelKey = !string.IsNullOrWhiteSpace(message.ChannelKey)
            && !string.Equals(message.ChannelKey.Trim(), "*", StringComparison.Ordinal)
            ? message.ChannelKey
            : binding.ChannelKey;
        var replyNow = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        lock (_stateLock)
        {
            if (!_bindings.TryGetValue(binding.BindingId, out var current)
                || !current.Enabled
                || _bindingRevisions.GetValueOrDefault(binding.BindingId) != bindingRevision)
            {
                return null;
            }
            SweepPendingRepliesLocked(replyNow);
            _pendingReplies[correlationId] = new PendingReplyRoute(
                binding.BindingId,
                bindingRevision,
                replyChannelKey,
                message.ThreadId,
                message.ExternalMessageId,
                replyNow);
            return correlationId;
        }
    }

    private void CompleteInboundReservation(
        string? dedupKey,
        TaskCompletionSource<InFlightDeliveryOutcome>? inFlightTcs,
        string? registeredCorrelation,
        bool delivered)
    {
        lock (_stateLock)
        {
            ReleaseInFlightDedupLocked(dedupKey, inFlightTcs);
            if (!delivered && registeredCorrelation is not null)
                _pendingReplies.Remove(registeredCorrelation);
        }
        inFlightTcs?.TrySetResult(delivered ? InFlightDeliveryOutcome.Accepted : InFlightDeliveryOutcome.Rejected);
    }

    private async Task<(int Fired, int Rejected)> FireSingleTriggerAsync(
        AutomationTriggerRule rule,
        IAgentMessageBus bus,
        string sourceKind,
        string eventName,
        string payloadSummary,
        string? deliveryId,
        MessageTrustLevel trustLevel,
        long nowMs,
        CancellationToken cancellationToken)
    {
        var dedupKey = string.IsNullOrWhiteSpace(deliveryId) ? null : $"trigger:{rule.RuleId}:{deliveryId}";
        var reservation = ReserveDedup(dedupKey);
        if (reservation.AlreadySeen)
            return (0, 0);
        if (reservation.WaitForInFlight is { } waitTask)
        {
            var outcome = await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return outcome == InFlightDeliveryOutcome.Rejected ? (0, 1) : (0, 0);
        }

        var accepted = false;
        try
        {
            _triggerEngine.EnsureSubscribed(bus);
            var envelope = BuildTriggerEnvelope(rule, sourceKind, eventName, payloadSummary, dedupKey, trustLevel, nowMs);
            var result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            if (result.Status == AgentDeliveryStatus.Rejected)
                return (0, 1);

            accepted = true;
            await PersistDedupIfNeededAsync(dedupKey, cancellationToken).ConfigureAwait(false);
            return result.Status == AgentDeliveryStatus.Deduplicated ? (0, 0) : (1, 0);
        }
        finally
        {
            ReleaseDedupReservation(dedupKey, reservation.InFlightTcs, accepted);
        }
    }

    private static AgentEnvelope BuildTriggerEnvelope(
        AutomationTriggerRule rule,
        string sourceKind,
        string eventName,
        string payloadSummary,
        string? dedupKey,
        MessageTrustLevel trustLevel,
        long nowMs)
        => AgentEnvelopeFactory.Create(
            rule.TargetAgentId,
            new MessagePrincipal(PrincipalKind.System, $"trigger:{rule.RuleId}", rule.Name),
            trustLevel,
            AgentMessageIntent.Task,
            FormatTriggerPrompt(rule.PromptTemplate, sourceKind, eventName, payloadSummary),
            correlationId: $"trigger:{rule.RuleId}:{Guid.NewGuid():N}",
            idempotencyKey: dedupKey,
            createdAt: nowMs,
            wakeIfSuspended: rule.WakeAgent,
            metadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["triggerRuleId"] = rule.RuleId,
                ["sourceKind"] = sourceKind,
                ["eventName"] = eventName,
            },
            envelopePrefix: "trg",
            downgradeControl: true);

    private ReplyTarget? TakePendingReplyTarget(string correlationId)
    {
        lock (_stateLock)
        {
            if (!_pendingReplies.Remove(correlationId, out var route))
                return null;
            if (!_bindings.TryGetValue(route.BindingId, out var binding)
                || !binding.Enabled
                || _bindingRevisions.GetValueOrDefault(route.BindingId) != route.BindingRevision)
            {
                return null;
            }
            return ResolveAdapterLocked(binding.AdapterKind) is { } adapter
                ? new ReplyTarget(route, binding, adapter)
                : null;
        }
    }

    private (ChannelBinding Binding, IExternalChannelAdapter Adapter) ResolveOutboundTarget(string bindingId)
    {
        ChannelBinding? binding;
        IExternalChannelAdapter? adapter;
        lock (_stateLock)
        {
            _bindings.TryGetValue(bindingId, out binding);
            adapter = binding is not null ? ResolveAdapterLocked(binding.AdapterKind) : null;
        }
        if (binding is null)
            throw new InvalidOperationException($"Channel binding '{bindingId}' not found.");
        if (!binding.Enabled)
            throw new InvalidOperationException($"Channel binding '{bindingId}' is disabled.");
        if (adapter is null)
            throw new InvalidOperationException($"No external channel adapter registered for '{binding.AdapterKind}'.");
        return (binding, adapter);
    }

    private async Task SendReplyWithRetriesAsync(
        AgentRuntimeEvent runtimeEvent,
        ReplyTarget target,
        ChannelOutboundMessage outbound,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= MaxOutboundReplyAttempts; attempt++)
        {
            try
            {
                await SendWithTimeoutAsync(target.Adapter, target.Binding, outbound, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (IsTransientOutboundFailure(error, cancellationToken))
            {
                lastError = error;
                if (attempt < MaxOutboundReplyAttempts)
                    await Task.Delay(OutboundRetryDelay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                lastError = error;
                break;
            }
        }
        await NotifyOutboundReplyFailureAsync(runtimeEvent, target.Route.BindingId, lastError, cancellationToken).ConfigureAwait(false);
    }

    private static async Task SendWithTimeoutAsync(
        IExternalChannelAdapter adapter,
        ChannelBinding binding,
        ChannelOutboundMessage message,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(OutboundHttpTimeout);
        await adapter.SendAsync(binding, message, timeoutCts.Token).ConfigureAwait(false);
    }

    private static bool IsTransientOutboundFailure(Exception error, CancellationToken shutdownToken)
        => error is HttpRequestException or IOException or TimeoutException
            || (error is OperationCanceledException && !shutdownToken.IsCancellationRequested);

    private async Task NotifyOutboundReplyFailureAsync(
        AgentRuntimeEvent runtimeEvent,
        string bindingId,
        Exception? error,
        CancellationToken cancellationToken)
    {
        var detail = error?.Message ?? "Unknown outbound error.";
        Ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn(
            $"Outbound channel reply failed for binding '{bindingId}' after {MaxOutboundReplyAttempts} attempt(s): {detail}");
        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
            return;
        try
        {
            await bus.PublishEventAsync(
                new AgentRuntimeEvent(
                    $"evt-ch-fail-{Guid.NewGuid():N}",
                    runtimeEvent.AgentId,
                    runtimeEvent.SessionId,
                    AgentRuntimeEventKind.Custom,
                    $"Outbound channel reply failed on binding {bindingId}",
                    _clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    runtimeEvent.CorrelationId,
                    detail),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception notifyError) when (notifyError is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Failure notifications must not propagate unhandled out of the reply worker.
        }
    }

    private DedupReservation ReserveDedup(string? dedupKey)
    {
        if (dedupKey is null)
            return default;
        lock (_stateLock)
        {
            if (_dedupSet.Contains(dedupKey))
                return new DedupReservation(AlreadySeen: true, null, null);
            if (_inFlightDedup.TryGetValue(dedupKey, out var existing))
                return new DedupReservation(AlreadySeen: false, existing.Task, null);
            var tcs = new TaskCompletionSource<InFlightDeliveryOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightDedup[dedupKey] = tcs;
            return new DedupReservation(AlreadySeen: false, null, tcs);
        }
    }

    private void ReleaseDedupReservation(
        string? dedupKey,
        TaskCompletionSource<InFlightDeliveryOutcome>? inFlightTcs,
        bool accepted)
    {
        if (inFlightTcs is null || dedupKey is null)
            return;
        lock (_stateLock)
            ReleaseInFlightDedupLocked(dedupKey, inFlightTcs);
        inFlightTcs.TrySetResult(accepted ? InFlightDeliveryOutcome.Accepted : InFlightDeliveryOutcome.Rejected);
    }

    private void ReleaseInFlightDedupLocked(string? dedupKey, TaskCompletionSource<InFlightDeliveryOutcome>? inFlightTcs)
    {
        if (inFlightTcs is not null && dedupKey is not null
            && _inFlightDedup.TryGetValue(dedupKey, out var current)
            && ReferenceEquals(current, inFlightTcs))
        {
            _inFlightDedup.Remove(dedupKey);
        }
    }

    private async Task PersistDedupIfNeededAsync(string? dedupKey, CancellationToken cancellationToken)
    {
        if (dedupKey is null)
            return;
        bool shouldCompact;
        lock (_stateLock)
        {
            RecordDedupLocked(dedupKey);
            // _dedupOrder bounds active keys in memory to MaxDedupEntries while _dedupLogLines tracks total lines in dedup.jsonl.
            // Compaction rewrites dedup.jsonl from _dedupOrder once _dedupLogLines reaches twice MaxDedupEntries so disk usage stays bounded.
            _dedupLogLines++;
            shouldCompact = _dedupLogLines >= MaxDedupEntries * 2;
        }
        await PersistDedupEntryAsync(dedupKey, shouldCompact, cancellationToken).ConfigureAwait(false);
    }

    private (ChannelBinding? Binding, long Revision) ResolveBindingForInboundWithRevision(ChannelInboundMessage message)
    {
        lock (_stateLock)
        {
            ChannelBinding? resolved;
            if (!string.IsNullOrWhiteSpace(message.BindingId))
            {
                resolved = _bindings.TryGetValue(message.BindingId, out var direct)
                    && BindingMatches(direct, message.AdapterKind, message.ChannelKey)
                    ? direct
                    : null;
            }
            else
            {
                resolved = _bindings.Values.FirstOrDefault(b => BindingMatches(b, message.AdapterKind, message.ChannelKey));
            }
            return resolved is null ? (null, 0) : (resolved, _bindingRevisions.GetValueOrDefault(resolved.BindingId));
        }
    }

    private IExternalChannelAdapter? ResolveAdapterLocked(string adapterKind)
    {
        if (_adapters.TryGetValue(adapterKind, out var adapter))
            return adapter;
        var canonical = CanonicalAdapterKind(adapterKind);
        if (_adapters.TryGetValue(canonical, out var canonicalAdapter))
            return canonicalAdapter;
        if (string.Equals(canonical, "github", StringComparison.Ordinal)
            && _adapters.TryGetValue("webhook", out var webhook))
        {
            return webhook;
        }
        return null;
    }

    internal void ClearPendingReply(string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
            return;
        lock (_stateLock)
            _pendingReplies.Remove(correlationId);
    }

    private void SweepPendingRepliesLocked(long nowMs)
    {
        if (_pendingReplies.Count == 0)
            return;
        var expired = _pendingReplies
            .Where(pair => nowMs - pair.Value.CreatedAtMs > PendingReplyTtlMs)
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in expired)
            _pendingReplies.Remove(key);
        while (_pendingReplies.Count >= MaxPendingReplies)
        {
            var oldest = _pendingReplies.MinBy(pair => pair.Value.CreatedAtMs).Key;
            if (string.IsNullOrEmpty(oldest) || !_pendingReplies.Remove(oldest))
                break;
        }
    }

    private void RemovePendingRepliesForBindingLocked(string bindingId)
    {
        if (_pendingReplies.Count == 0)
            return;
        var toRemove = _pendingReplies
            .Where(pair => string.Equals(pair.Value.BindingId, bindingId, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var correlationId in toRemove)
            _pendingReplies.Remove(correlationId);
    }

    private static IAgent? ResolveTargetAgent(AgentRegistry registry, AgentRuntimeEvent runtimeEvent)
        => runtimeEvent.SessionId is { } sid
            ? registry.Get(sid)
            : registry.List().FirstOrDefault(candidate => candidate.AgentId == runtimeEvent.AgentId);

    private static string ExtractAssistantText(AssistantMessage message)
        => string.Concat(message.Content.OfType<TextBlock>().Select(block => block.Text));

    private void ValidateTargetAgentExists(AgentId agentId)
    {
        var directory = Ctx.Get<IAgentDirectoryStore>(IAgentDirectoryStore.ServiceName, false);
        var manager = Ctx.Get<IPersistentAgentManager>(IPersistentAgentManager.ServiceName, false);
        var registry = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (directory is null && manager is null && registry is null)
            return;
        if (directory?.Get(agentId) is not null
            || manager?.Get(agentId) is not null
            || registry?.GetByAgent(agentId) is not null)
        {
            return;
        }
        throw new ArgumentException(
            $"Target agent '{agentId.Value}' is not registered; create the persistent agent first (for example with persistent_agent_spawn or /agents) before binding a channel or trigger.");
    }

    private static AgentDeliveryResult? ValidateInboundRoute(ChannelBinding? binding, string envelopeId)
    {
        if (binding is null || !binding.Enabled)
        {
            return RejectedResult(
                envelopeId,
                binding?.TargetAgentId ?? default,
                binding is null ? "Channel binding not found." : "Channel binding is disabled.");
        }
        return null;
    }

    private static AgentDeliveryResult RejectedResult(string envelopeId, AgentId targetAgentId, string reason)
        => new(envelopeId, AgentDeliveryStatus.Rejected, targetAgentId, Reason: reason);

    private static AgentDeliveryResult DeduplicatedResult(string envelopeId, AgentId targetAgentId)
        => new(envelopeId, AgentDeliveryStatus.Deduplicated, targetAgentId, Reason: "Duplicate external message ID.");

    private static async Task<AgentDeliveryResult> JoinInFlightAsync(
        Task<InFlightDeliveryOutcome> waitTask,
        string envelopeId,
        AgentId targetAgentId,
        CancellationToken cancellationToken)
    {
        var joinedOutcome = await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        return joinedOutcome == InFlightDeliveryOutcome.Accepted
            ? DeduplicatedResult(envelopeId, targetAgentId)
            : RejectedResult(envelopeId, targetAgentId, "Concurrent delivery failed or was rejected.");
    }

    private static string BuildInboundCorrelationId(string bindingId, ChannelInboundMessage message, string envelopeId)
    {
        var messageKey = !string.IsNullOrWhiteSpace(message.ExternalMessageId) ? message.ExternalMessageId : envelopeId;
        return !string.IsNullOrWhiteSpace(message.ThreadId)
            ? $"channel:{bindingId}:{message.ThreadId}:{messageKey}"
            : $"channel:{bindingId}:{messageKey}";
    }

    private static Dictionary<string, string> BuildInboundMetadata(ChannelBinding binding, ChannelInboundMessage message)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bindingId"] = binding.BindingId,
            ["adapterKind"] = binding.AdapterKind,
            ["channelKey"] = message.ChannelKey,
            ["externalMessageId"] = message.ExternalMessageId,
        };
        if (!string.IsNullOrWhiteSpace(message.ThreadId))
            metadata["threadId"] = message.ThreadId;
        if (!string.IsNullOrWhiteSpace(message.EventType))
            metadata["eventType"] = message.EventType;
        return metadata;
    }

    private static bool BindingMatches(ChannelBinding binding, string adapterKind, string? channelKey)
        => binding.Enabled
            && AdapterMatches(binding.AdapterKind, adapterKind)
            && (string.IsNullOrWhiteSpace(channelKey)
                || binding.ChannelKey == "*"
                || string.Equals(binding.ChannelKey, channelKey, StringComparison.OrdinalIgnoreCase));

    private static MessageTrustLevel ResolveTrustLevel(ChannelBinding binding, ChannelInboundMessage message)
    {
        if (binding.Metadata is null)
            return MessageTrustLevel.ExternalAgent;

        var signatureVerified = message.Headers is not null
            && message.Headers.TryGetValue("x-dsh-signature-verified", out var verified)
            && string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase);
        return AgentEnvelopeFactory.ResolveChannelTrust(
            signatureVerified,
            binding.Metadata.GetValueOrDefault("trustLevel"),
            binding.Metadata.GetValueOrDefault("trustedOwnerPrincipalId"),
            message.SenderId);
    }

    private static bool IsAutoReplyDisabled(ChannelBinding binding)
        => binding.Metadata is not null
            && string.Equals(binding.Metadata.GetValueOrDefault("autoReply"), "false", StringComparison.OrdinalIgnoreCase);

    private static string CanonicalAdapterKind(string adapterKind)
        => adapterKind.ToLowerInvariant() switch
        {
            "webhook" => "github",
            "lark" => "feishu",
            var kind => kind,
        };

    private static bool AdapterMatches(string bindingKind, string messageKind)
        => string.Equals(CanonicalAdapterKind(bindingKind), CanonicalAdapterKind(messageKind), StringComparison.OrdinalIgnoreCase);

    private static bool IsExternalSource(string sourceKind)
        => sourceKind.StartsWith("github", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("webhook", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("slack", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("discord", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("feishu", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("lark", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("dingtalk", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("wecom", StringComparison.OrdinalIgnoreCase);

    private static string FormatTriggerPrompt(string template, string sourceKind, string eventName, string payloadSummary)
    {
        if (string.IsNullOrWhiteSpace(template))
            return $"[{sourceKind}:{eventName}] {payloadSummary}";

        var hasPlaceholder = template.Contains("{source}", StringComparison.Ordinal)
            || template.Contains("{event}", StringComparison.Ordinal)
            || template.Contains("{summary}", StringComparison.Ordinal)
            || template.Contains("{payload}", StringComparison.Ordinal);

        var formatted = template
            .Replace("{source}", sourceKind, StringComparison.Ordinal)
            .Replace("{event}", eventName, StringComparison.Ordinal)
            .Replace("{summary}", payloadSummary, StringComparison.Ordinal)
            .Replace("{payload}", payloadSummary, StringComparison.Ordinal);

        return hasPlaceholder || string.IsNullOrWhiteSpace(payloadSummary)
            ? formatted
            : $"{formatted}\n\nEvent [{sourceKind}:{eventName}]: {payloadSummary}";
    }

    private void RecordDedupLocked(string key)
    {
        if (!_dedupSet.Add(key))
            return;
        _dedupOrder.Enqueue(key);
        while (_dedupOrder.Count > MaxDedupEntries)
        {
            var oldest = _dedupOrder.Dequeue();
            _dedupSet.Remove(oldest);
        }
    }

    private void LoadFromDisk()
    {
        LoadBindingsFromDisk();
        LoadTriggersFromDisk();
        LoadDedupSnapshotFromDisk();
        LoadDedupLogFromDisk();
    }

    private void LoadBindingsFromDisk()
    {
        if (BindingsFilePath() is not { } bindingsPath || !File.Exists(bindingsPath))
            return;
        using var fileLock = OwnerOnlyStorage.AcquireLock(bindingsPath);
        if (OwnerOnlyStorage.ReadJsonWithVerifiedStamp(bindingsPath, DshChannelsJsonContext.Default.ChannelBindingsDocument).Value is not { } bindingsDoc)
            return;
        lock (_stateLock)
        {
            foreach (var binding in bindingsDoc.Bindings)
            {
                _bindings[binding.BindingId] = binding;
                _bindingRevisions[binding.BindingId] = 1;
            }
        }
    }

    private void LoadTriggersFromDisk()
    {
        if (TriggersFilePath() is not { } triggersPath || !File.Exists(triggersPath))
            return;
        using var fileLock = OwnerOnlyStorage.AcquireLock(triggersPath);
        if (OwnerOnlyStorage.ReadJsonWithVerifiedStamp(triggersPath, DshChannelsJsonContext.Default.AutomationTriggersDocument).Value is not { } triggersDoc)
            return;
        lock (_stateLock)
        {
            foreach (var trigger in triggersDoc.Triggers)
                _triggers[trigger.RuleId] = trigger;
        }
    }

    private void LoadDedupSnapshotFromDisk()
    {
        if (DedupFilePath() is not { } dedupPath || !File.Exists(dedupPath))
            return;
        using var fileLock = OwnerOnlyStorage.AcquireLock(dedupPath);
        if (OwnerOnlyStorage.ReadJsonWithVerifiedStamp(dedupPath, DshChannelsJsonContext.Default.ChannelDedupDocument).Value is not { } dedupDoc)
            return;
        lock (_stateLock)
        {
            foreach (var id in dedupDoc.SeenMessageIds)
                RecordDedupLocked(id);
        }
    }

    private void LoadDedupLogFromDisk()
    {
        if (DedupLogPath() is not { } dedupLogPath || !File.Exists(dedupLogPath))
            return;
        using var fileLock = OwnerOnlyStorage.AcquireLock(dedupLogPath);
        var lines = 0;
        foreach (var line in File.ReadLines(dedupLogPath, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            lines++;
            if (JsonSerializer.Deserialize(line, DshChannelsJsonContext.Default.String) is { Length: > 0 } id)
            {
                lock (_stateLock)
                    RecordDedupLocked(id);
            }
        }
        lock (_stateLock)
            _dedupLogLines = lines;
    }

    private void PersistLatestBindingsSync(long targetRevision)
        => _bindingsPersister.FlushSync(
            targetRevision,
            BindingsFilePath(),
            () => { lock (_stateLock) return new ChannelBindingsDocument([.. _bindings.Values]); },
            static (path, document) =>
            {
                using var fileLock = OwnerOnlyStorage.AcquireLock(path);
                OwnerOnlyStorage.WriteJson(path, document, DshChannelsJsonContext.Default.ChannelBindingsDocument);
            });

    private void PersistLatestTriggersSync(long targetRevision)
        => _triggersPersister.FlushSync(
            targetRevision,
            TriggersFilePath(),
            () => { lock (_stateLock) return new AutomationTriggersDocument([.. _triggers.Values]); },
            static (path, document) =>
            {
                using var fileLock = OwnerOnlyStorage.AcquireLock(path);
                OwnerOnlyStorage.WriteJson(path, document, DshChannelsJsonContext.Default.AutomationTriggersDocument);
            });

    private async Task PersistDedupEntryAsync(string dedupKey, bool compact, CancellationToken cancellationToken)
    {
        if (DedupLogPath() is not { } logPath || Volatile.Read(ref _disposed) != 0)
            return;

        await _dedupIoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _disposed) != 0)
                return;
            using var fileLock = OwnerOnlyStorage.AcquireLock(logPath);
            if (!compact)
            {
                OwnerOnlyStorage.AppendJsonLine(logPath, dedupKey, DshChannelsJsonContext.Default.String);
                return;
            }
            CompactDedupLog(logPath);
        }
        finally
        {
            _dedupIoLock.Release();
        }
    }

    private void CompactDedupLog(string logPath)
    {
        List<string> active;
        lock (_stateLock)
        {
            active = [.. _dedupOrder];
            _dedupLogLines = active.Count;
        }
        var sb = new StringBuilder();
        foreach (var key in active)
        {
            sb.Append(JsonSerializer.Serialize(key, DshChannelsJsonContext.Default.String));
            sb.Append('\n');
        }
        OwnerOnlyStorage.WriteAtomic(logPath, Encoding.UTF8.GetBytes(sb.ToString()));
        if (DedupFilePath() is { } legacyPath)
            OwnerOnlyStorage.TryDelete(legacyPath);
    }

    private string? BindingsFilePath()
        => _channelsDirectory is null ? null : Path.Combine(_channelsDirectory, BindingsFileName);

    private string? TriggersFilePath()
        => _channelsDirectory is null ? null : Path.Combine(_channelsDirectory, TriggersFileName);

    private string? DedupFilePath()
        => _channelsDirectory is null ? null : Path.Combine(_channelsDirectory, DedupFileName);

    private string? DedupLogPath()
        => _channelsDirectory is null ? null : Path.Combine(_channelsDirectory, DedupLogFileName);
}
