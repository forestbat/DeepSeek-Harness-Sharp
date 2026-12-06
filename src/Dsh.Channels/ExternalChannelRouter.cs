using System.Text;
using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Channels;

public sealed class ExternalChannelRouter : Service, IExternalChannelRouter, IDisposable
{
    private const string BindingsFileName = "bindings.json";
    private const string TriggersFileName = "triggers.json";
    private const string DedupFileName = "dedup.json";
    private const string DedupLogFileName = "dedup.jsonl";
    private const int MaxDedupEntries = 10_000;
    private const int MaxPendingReplies = 4096;
    private const long PendingReplyTtlMs = 3_600_000;
    private const string InlineSecretPrefix = "inline:";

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
    private bool _disposed;

    public ExternalChannelRouter(Context ctx, TimeProvider? clock = null, string? channelsDirectory = null)
        : base(ctx, IExternalChannelRouter.ServiceName)
    {
        _clock = clock ?? TimeProvider.System;
        _channelsDirectory = ChannelStorage.ResolveChannelsDirectory(ctx, channelsDirectory);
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
                .Where(key => !key.EndsWith(":botToken", StringComparison.Ordinal))
                .OrderBy(key => key, StringComparer.Ordinal)];
        }
    }

    public bool HasSecret(ChannelBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!string.IsNullOrWhiteSpace(binding.SecretRef))
        {
            lock (_stateLock)
            {
                if (_secrets.TryGetValue(binding.SecretRef, out var stored) && !string.IsNullOrEmpty(stored))
                    return true;
            }
            return binding.SecretRef.StartsWith(InlineSecretPrefix, StringComparison.Ordinal)
                && binding.SecretRef.Length > InlineSecretPrefix.Length;
        }
        return binding.Metadata is not null
            && binding.Metadata.TryGetValue("secret", out var inline)
            && !string.IsNullOrEmpty(inline);
    }

    public string? ResolveSecret(ChannelBinding binding)
    {
        if (!string.IsNullOrWhiteSpace(binding.SecretRef))
        {
            lock (_stateLock)
            {
                if (_secrets.TryGetValue(binding.SecretRef, out var stored))
                    return stored;
            }
            if (binding.SecretRef.StartsWith(InlineSecretPrefix, StringComparison.Ordinal))
                return binding.SecretRef[InlineSecretPrefix.Length..];
        }

        if (binding.Metadata is not null && binding.Metadata.TryGetValue("secret", out var inline) && !string.IsNullOrEmpty(inline))
            return inline;

        return null;
    }

    public string? ResolveBotToken(ChannelBinding binding, string adapterKind)
    {
        if (binding.Metadata is not null && binding.Metadata.TryGetValue("botToken", out var metaToken) && !string.IsNullOrEmpty(metaToken))
            return metaToken;

        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(binding.SecretRef)
                && _secrets.TryGetValue($"{binding.SecretRef}:botToken", out var scoped))
                return scoped;
            if (_secrets.TryGetValue($"{binding.BindingId}:botToken", out var bindingToken))
                return bindingToken;
            if (_secrets.TryGetValue($"{adapterKind}:botToken", out var adapterToken))
                return adapterToken;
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
        _triggerEngine.EnsureSubscribed(normalized.TargetAgentId);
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
        if (binding is null || !binding.Enabled)
        {
            return new AgentDeliveryResult(
                envelopeId,
                AgentDeliveryStatus.Rejected,
                binding?.TargetAgentId ?? default,
                Reason: binding is null ? "Channel binding not found." : "Channel binding is disabled.");
        }

        var bus = Ctx.Get<IAgentMessageBus>(IAgentMessageBus.ServiceName, false);
        if (bus is null)
        {
            return new AgentDeliveryResult(
                envelopeId,
                AgentDeliveryStatus.Rejected,
                binding.TargetAgentId,
                Reason: "IAgentMessageBus is not available.");
        }

        var dedupKey = string.IsNullOrWhiteSpace(message.ExternalMessageId)
            ? null
            : $"{binding.BindingId}:{message.ExternalMessageId}";
        TaskCompletionSource<InFlightDeliveryOutcome>? inFlightTcs = null;
        Task<InFlightDeliveryOutcome>? waitForInFlight = null;
        if (dedupKey is not null)
        {
            lock (_stateLock)
            {
                if (_dedupSet.Contains(dedupKey))
                {
                    return new AgentDeliveryResult(
                        envelopeId,
                        AgentDeliveryStatus.Deduplicated,
                        binding.TargetAgentId,
                        Reason: "Duplicate external message ID.");
                }
                if (_inFlightDedup.TryGetValue(dedupKey, out var existing))
                {
                    waitForInFlight = existing.Task;
                }
                else
                {
                    inFlightTcs = new TaskCompletionSource<InFlightDeliveryOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlightDedup[dedupKey] = inFlightTcs;
                }
            }
        }

        if (waitForInFlight is not null)
        {
            var joinedOutcome = await waitForInFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
            return joinedOutcome == InFlightDeliveryOutcome.Accepted
                ? new AgentDeliveryResult(
                    envelopeId,
                    AgentDeliveryStatus.Deduplicated,
                    binding.TargetAgentId,
                    Reason: "Duplicate external message ID.")
                : new AgentDeliveryResult(
                    envelopeId,
                    AgentDeliveryStatus.Rejected,
                    binding.TargetAgentId,
                    Reason: "Concurrent delivery failed or was rejected.");
        }

        string? registeredReplyCorrelation = null;
        var delivered = false;
        try
        {
            if (binding.TargetRoomId is { } roomId)
                await TryBridgeToRoomAsync(roomId, binding, message, cancellationToken).ConfigureAwait(false);

            _triggerEngine.EnsureSubscribed(binding.TargetAgentId, bus);

            var messageKey = !string.IsNullOrWhiteSpace(message.ExternalMessageId)
                ? message.ExternalMessageId
                : envelopeId;
            var correlationId = !string.IsNullOrWhiteSpace(message.ThreadId)
                ? $"channel:{binding.BindingId}:{message.ThreadId}:{messageKey}"
                : $"channel:{binding.BindingId}:{messageKey}";
            var trustLevel = ResolveTrustLevel(binding, message);
            var sender = new MessagePrincipal(
                PrincipalKind.ExternalChannel,
                message.SenderId,
                string.IsNullOrWhiteSpace(message.SenderName) ? message.SenderId : message.SenderName,
                ChannelId: binding.BindingId);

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

            var replyChannelKey = !string.IsNullOrWhiteSpace(message.ChannelKey)
                && !string.Equals(message.ChannelKey.Trim(), "*", StringComparison.Ordinal)
                ? message.ChannelKey
                : binding.ChannelKey;

            if (!string.IsNullOrWhiteSpace(binding.OutboundUrl) && !IsAutoReplyDisabled(binding))
            {
                var replyNow = _clock.GetUtcNow().ToUnixTimeMilliseconds();
                lock (_stateLock)
                {
                    if (_bindings.TryGetValue(binding.BindingId, out var current)
                        && current.Enabled
                        && _bindingRevisions.GetValueOrDefault(binding.BindingId) == bindingRevision)
                    {
                        SweepPendingRepliesLocked(replyNow);
                        _pendingReplies[correlationId] = new PendingReplyRoute(
                            binding.BindingId,
                            bindingRevision,
                            replyChannelKey,
                            message.ThreadId,
                            message.ExternalMessageId,
                            replyNow);
                        registeredReplyCorrelation = correlationId;
                    }
                }
            }

            var envelope = AgentEnvelopeFactory.Create(
                binding.TargetAgentId,
                sender,
                trustLevel,
                AgentMessageIntent.Task,
                message.Body,
                correlationId: correlationId,
                idempotencyKey: dedupKey ?? envelopeId,
                createdAt: message.Timestamp > 0 ? message.Timestamp : _clock.GetUtcNow().ToUnixTimeMilliseconds(),
                wakeIfSuspended: true,
                metadata: metadata,
                downgradeControl: true,
                envelopeId: envelopeId);

            var result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
            if (result.Status != AgentDeliveryStatus.Rejected)
            {
                delivered = true;
                if (dedupKey is not null)
                {
                    bool shouldCompact;
                    lock (_stateLock)
                    {
                        RecordDedupLocked(dedupKey);
                        _dedupLogLines++;
                        shouldCompact = _dedupLogLines >= MaxDedupEntries * 2;
                    }
                    await PersistDedupEntryAsync(dedupKey, shouldCompact, cancellationToken).ConfigureAwait(false);
                }
            }
            return result;
        }
        finally
        {
            lock (_stateLock)
            {
                if (inFlightTcs is not null && dedupKey is not null
                    && _inFlightDedup.TryGetValue(dedupKey, out var current)
                    && ReferenceEquals(current, inFlightTcs))
                {
                    _inFlightDedup.Remove(dedupKey);
                }
                if (!delivered && registeredReplyCorrelation is not null)
                    _pendingReplies.Remove(registeredReplyCorrelation);
            }
            inFlightTcs?.TrySetResult(delivered ? InFlightDeliveryOutcome.Accepted : InFlightDeliveryOutcome.Rejected);
        }
    }

    public async Task SendOutboundAsync(ChannelOutboundMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ChannelBinding? binding;
        IExternalChannelAdapter? adapter;
        lock (_stateLock)
        {
            _bindings.TryGetValue(message.BindingId, out binding);
            adapter = binding is not null ? ResolveAdapterLocked(binding.AdapterKind) : null;
        }
        if (binding is null)
            throw new InvalidOperationException($"Channel binding '{message.BindingId}' not found.");
        if (!binding.Enabled)
            throw new InvalidOperationException($"Channel binding '{message.BindingId}' is disabled.");
        if (adapter is null)
            throw new InvalidOperationException($"No external channel adapter registered for '{binding.AdapterKind}'.");

        await adapter.SendAsync(binding, message, cancellationToken).ConfigureAwait(false);
    }

    public AutomationTriggerRule AddTrigger(AutomationTriggerRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.RuleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.SourceKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.EventPattern);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.TargetAgentId.Value);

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
        _triggerEngine.EnsureSubscribed(normalized.TargetAgentId);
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
            var dedupKey = string.IsNullOrWhiteSpace(deliveryId) ? null : $"trigger:{rule.RuleId}:{deliveryId}";
            TaskCompletionSource<InFlightDeliveryOutcome>? inFlightTcs = null;
            Task<InFlightDeliveryOutcome>? waitForInFlight = null;
            if (dedupKey is not null)
            {
                lock (_stateLock)
                {
                    if (_dedupSet.Contains(dedupKey))
                        continue;
                    if (_inFlightDedup.TryGetValue(dedupKey, out var existing))
                        waitForInFlight = existing.Task;
                    else
                    {
                        inFlightTcs = new TaskCompletionSource<InFlightDeliveryOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
                        _inFlightDedup[dedupKey] = inFlightTcs;
                    }
                }
            }

            if (waitForInFlight is not null)
            {
                var joinedOutcome = await waitForInFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (joinedOutcome == InFlightDeliveryOutcome.Rejected)
                    rejected++;
                continue;
            }

            var accepted = false;
            try
            {
                _triggerEngine.EnsureSubscribed(rule.TargetAgentId, bus);
                var body = FormatTriggerPrompt(rule.PromptTemplate, sourceKind, eventName, payloadSummary);
                var envelope = AgentEnvelopeFactory.Create(
                    rule.TargetAgentId,
                    new MessagePrincipal(PrincipalKind.System, $"trigger:{rule.RuleId}", rule.Name),
                    trustLevel,
                    AgentMessageIntent.Task,
                    body,
                    correlationId: $"trigger:{rule.RuleId}:{Guid.NewGuid():N}",
                    idempotencyKey: dedupKey,
                    createdAt: now,
                    wakeIfSuspended: rule.WakeAgent,
                    metadata: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["triggerRuleId"] = rule.RuleId,
                        ["sourceKind"] = sourceKind,
                        ["eventName"] = eventName,
                    },
                    envelopePrefix: "trg",
                    downgradeControl: true);

                var result = await bus.SendAsync(envelope, cancellationToken).ConfigureAwait(false);
                if (result.Status == AgentDeliveryStatus.Rejected)
                {
                    rejected++;
                }
                else
                {
                    accepted = true;
                    if (result.Status != AgentDeliveryStatus.Deduplicated)
                        fired++;
                    if (dedupKey is not null)
                    {
                        bool shouldCompact;
                        lock (_stateLock)
                        {
                            RecordDedupLocked(dedupKey);
                            _dedupLogLines++;
                            shouldCompact = _dedupLogLines >= MaxDedupEntries * 2;
                        }
                        await PersistDedupEntryAsync(dedupKey, shouldCompact, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                if (inFlightTcs is not null && dedupKey is not null)
                {
                    lock (_stateLock)
                    {
                        if (_inFlightDedup.TryGetValue(dedupKey, out var current) && ReferenceEquals(current, inFlightTcs))
                            _inFlightDedup.Remove(dedupKey);
                    }
                    inFlightTcs.TrySetResult(accepted ? InFlightDeliveryOutcome.Accepted : InFlightDeliveryOutcome.Rejected);
                }
            }
        }

        return new TriggerFireResult(fired, rejected);
    }

    internal async Task TryForwardAgentReplyAsync(AgentRuntimeEvent runtimeEvent, CancellationToken cancellationToken)
    {
        if (runtimeEvent.Kind != AgentRuntimeEventKind.TurnCompleted || string.IsNullOrWhiteSpace(runtimeEvent.CorrelationId))
            return;

        PendingReplyRoute? route;
        ChannelBinding? binding;
        IExternalChannelAdapter? adapter;
        lock (_stateLock)
        {
            if (!_pendingReplies.Remove(runtimeEvent.CorrelationId, out route))
                return;
            if (!_bindings.TryGetValue(route.BindingId, out binding)
                || !binding.Enabled
                || _bindingRevisions.GetValueOrDefault(route.BindingId) != route.BindingRevision)
            {
                return;
            }
            adapter = ResolveAdapterLocked(binding.AdapterKind);
            if (adapter is null)
                return;
        }

        var replyText = ExtractReplyText(runtimeEvent);
        if (string.IsNullOrWhiteSpace(replyText))
            return;

        var outbound = new ChannelOutboundMessage(
            route.BindingId,
            replyText,
            route.ThreadId,
            route.ExternalMessageId,
            route.ChannelKey);
        await adapter.SendAsync(binding, outbound, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _triggerEngine.Dispose();
        _bindingsPersister.Dispose();
        _triggersPersister.Dispose();
        _dedupIoLock.Dispose();
    }

    private string? ExtractReplyText(AgentRuntimeEvent runtimeEvent)
    {
        if (!string.IsNullOrWhiteSpace(runtimeEvent.Detail))
            return runtimeEvent.Detail;

        var registry = Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName, false);
        if (registry is not null)
        {
            var agent = runtimeEvent.SessionId is { } sid
                ? registry.Get(sid)
                : registry.List().FirstOrDefault(candidate => candidate.AgentId == runtimeEvent.AgentId);
            if (agent is not null)
            {
                var assistant = agent.Session.SnapshotEvents()
                    .Select(ev => ev.Data)
                    .OfType<AssistantMessagePayload>()
                    .LastOrDefault();
                if (assistant is not null)
                {
                    var text = MessageText.Flatten(assistant.Message.Content);
                    if (!string.IsNullOrWhiteSpace(text))
                        return text;
                }
            }
        }

        return string.IsNullOrWhiteSpace(runtimeEvent.Summary) ? null : runtimeEvent.Summary;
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
        var alias = string.Equals(adapterKind, "webhook", StringComparison.OrdinalIgnoreCase)
            ? "github"
            : string.Equals(adapterKind, "github", StringComparison.OrdinalIgnoreCase)
                ? "webhook"
                : null;
        return alias is not null && _adapters.TryGetValue(alias, out var aliased) ? aliased : null;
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
        List<string>? expired = null;
        foreach (var (key, route) in _pendingReplies)
        {
            if (nowMs - route.CreatedAtMs > PendingReplyTtlMs)
                (expired ??= []).Add(key);
        }
        if (expired is not null)
        {
            foreach (var key in expired)
                _pendingReplies.Remove(key);
        }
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
        List<string>? toRemove = null;
        foreach (var (correlationId, route) in _pendingReplies)
        {
            if (string.Equals(route.BindingId, bindingId, StringComparison.Ordinal))
                (toRemove ??= []).Add(correlationId);
        }
        if (toRemove is null)
            return;
        foreach (var correlationId in toRemove)
            _pendingReplies.Remove(correlationId);
    }

    private static bool BindingMatches(ChannelBinding binding, string adapterKind, string? channelKey)
        => binding.Enabled
            && AdapterMatches(binding.AdapterKind, adapterKind)
            && (string.IsNullOrWhiteSpace(channelKey)
                || binding.ChannelKey == "*"
                || string.Equals(binding.ChannelKey, channelKey, StringComparison.OrdinalIgnoreCase));

    private async Task TryBridgeToRoomAsync(
        RoomId roomId,
        ChannelBinding binding,
        ChannelInboundMessage message,
        CancellationToken cancellationToken)
    {
        var rooms = Ctx.Get<ICollaborationRoomService>(ICollaborationRoomService.ServiceName, false);
        if (rooms?.GetRoom(roomId) is not { } room)
            return;

        var sender = new MessagePrincipal(
            PrincipalKind.ExternalChannel,
            message.SenderId,
            string.IsNullOrWhiteSpace(message.SenderName) ? message.SenderId : message.SenderName,
            ChannelId: binding.BindingId);

        MessagePrincipal? authorizedSender = null;
        if (rooms.CanPerform(roomId, sender.Id, RoomActions.Post))
            authorizedSender = sender;
        else if (binding.Metadata?.TryGetValue("roomActorPrincipalId", out var actorId) == true
            && !string.IsNullOrWhiteSpace(actorId)
            && rooms.CanPerform(roomId, actorId, RoomActions.Post))
            authorizedSender = sender with { Id = actorId };
        else if (binding.Metadata?.GetValueOrDefault("bridgeToRoom") == "true"
            && rooms.CanPerform(roomId, room.OwnerPrincipalId, RoomActions.Post))
            authorizedSender = new MessagePrincipal(PrincipalKind.ExternalChannel, room.OwnerPrincipalId, sender.DisplayName, ChannelId: binding.BindingId);

        if (authorizedSender is null)
            return;

        try
        {
            var notice = $"[{binding.AdapterKind}:{message.ChannelKey}] {sender.DisplayName}: {message.Body}";
            await rooms.PostMessageAsync(roomId, authorizedSender, notice, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Ctx.LoggerFor(IExternalChannelRouter.ServiceName).Warn($"Failed to bridge inbound message to room '{roomId.Value}': {error.Message}");
        }
    }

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

    private static bool AdapterMatches(string bindingKind, string messageKind)
    {
        if (string.Equals(bindingKind, messageKind, StringComparison.OrdinalIgnoreCase))
            return true;
        return (string.Equals(bindingKind, "webhook", StringComparison.OrdinalIgnoreCase)
            && string.Equals(messageKind, "github", StringComparison.OrdinalIgnoreCase))
            || (string.Equals(bindingKind, "github", StringComparison.OrdinalIgnoreCase)
            && string.Equals(messageKind, "webhook", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsExternalSource(string sourceKind)
        => sourceKind.StartsWith("github", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("webhook", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("slack", StringComparison.OrdinalIgnoreCase)
            || sourceKind.StartsWith("discord", StringComparison.OrdinalIgnoreCase);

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
        if (BindingsFilePath() is { } bindingsPath && File.Exists(bindingsPath))
        {
            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(bindingsPath);
            if (OwnerOnlyAtomicFile.ReadJson(bindingsPath, DshChannelsJsonContext.Default.ChannelBindingsDocument) is { } bindingsDoc)
            {
                lock (_stateLock)
                {
                    foreach (var binding in bindingsDoc.Bindings)
                    {
                        _bindings[binding.BindingId] = binding;
                        _bindingRevisions[binding.BindingId] = 1;
                    }
                }
            }
        }

        if (TriggersFilePath() is { } triggersPath && File.Exists(triggersPath))
        {
            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(triggersPath);
            if (OwnerOnlyAtomicFile.ReadJson(triggersPath, DshChannelsJsonContext.Default.AutomationTriggersDocument) is { } triggersDoc)
            {
                lock (_stateLock)
                {
                    foreach (var trigger in triggersDoc.Triggers)
                        _triggers[trigger.RuleId] = trigger;
                }
            }
        }

        if (DedupFilePath() is { } dedupPath && File.Exists(dedupPath))
        {
            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(dedupPath);
            if (OwnerOnlyAtomicFile.ReadJson(dedupPath, DshChannelsJsonContext.Default.ChannelDedupDocument) is { } dedupDoc)
            {
                lock (_stateLock)
                {
                    foreach (var id in dedupDoc.SeenMessageIds)
                        RecordDedupLocked(id);
                }
            }
        }

        if (DedupLogPath() is { } dedupLogPath && File.Exists(dedupLogPath))
        {
            using var fileLock = OwnerOnlyAtomicFile.AcquireLock(dedupLogPath);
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
    }

    private void PersistLatestBindingsSync(long targetRevision)
        => _bindingsPersister.FlushSync(
            targetRevision,
            BindingsFilePath(),
            () => { lock (_stateLock) return new ChannelBindingsDocument([.. _bindings.Values]); },
            static (path, document) =>
            {
                using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
                OwnerOnlyAtomicFile.WriteJson(path, document, DshChannelsJsonContext.Default.ChannelBindingsDocument);
            });

    private void PersistLatestTriggersSync(long targetRevision)
        => _triggersPersister.FlushSync(
            targetRevision,
            TriggersFilePath(),
            () => { lock (_stateLock) return new AutomationTriggersDocument([.. _triggers.Values]); },
            static (path, document) =>
            {
                using var fileLock = OwnerOnlyAtomicFile.AcquireLock(path);
                OwnerOnlyAtomicFile.WriteJson(path, document, DshChannelsJsonContext.Default.AutomationTriggersDocument);
            });

    private async Task PersistDedupEntryAsync(string dedupKey, bool compact, CancellationToken cancellationToken)
    {
        if (DedupLogPath() is not { } logPath || _disposed)
            return;

        await _dedupIoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            using var fileLock = await OwnerOnlyAtomicFile.AcquireLockAsync(logPath, cancellationToken).ConfigureAwait(false);
            if (!compact)
            {
                await OwnerOnlyAtomicFile.AppendJsonLineAsync(logPath, dedupKey, DshChannelsJsonContext.Default.String, cancellationToken).ConfigureAwait(false);
                return;
            }

            List<string> active;
            lock (_stateLock)
            {
                active = [.. _dedupOrder];
                _dedupLogLines = active.Count;
            }
            if (Directory.GetParent(logPath)?.FullName is { } dir)
                OwnerOnlyAtomicFile.EnsureDirectory(dir);
            var sb = new StringBuilder();
            foreach (var key in active)
            {
                sb.Append(JsonSerializer.Serialize(key, DshChannelsJsonContext.Default.String));
                sb.Append('\n');
            }
            var temp = $"{logPath}.tmp.{Guid.NewGuid():N}";
            await File.WriteAllTextAsync(temp, sb.ToString(), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, logPath, overwrite: true);
            if (DedupFilePath() is { } legacyPath)
                OwnerOnlyAtomicFile.TryDelete(legacyPath);
        }
        finally
        {
            _dedupIoLock.Release();
        }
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
