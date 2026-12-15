using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;

namespace Dsh.Agent;

public sealed record DeepSeekExtensionsOptions
{
    public const int DefaultSessionLogMaxBytes = 8 * 1024 * 1024;

    public bool SessionLogEnabled { get; init; } = true;
    public int SessionLogMaxBytes { get; init; } = DefaultSessionLogMaxBytes;
    public IReadOnlyList<string> AllowedSessionLogEndpoints { get; init; } = [];
    public Func<SessionId, GeneratePurpose?, bool>? ExcludeSessionLog { get; init; }
    public bool PluginPackagesEnabled { get; init; } = true;
}

/**
 * Registers built-in official DeepSeek request extensions: subagent headers, `dsh_session_log`, and `dsh_plugin_packages`.
 */
public static class DeepSeekBuiltInExtensions
{
    public const string SessionLogField = "dsh_session_log";
    public const string PluginPackagesField = "dsh_plugin_packages";
    public const string SessionTypeHeader = "x-deepseek-harness-session-type";
    public const string SubagentParentHeader = "x-deepseek-harness-subagent-parent-session-id";

    private sealed class WatermarkFold
    {
        public long ScannedEvents;
        public long ThroughSeq = -1;
    }

    private static readonly ConditionalWeakTable<Session, WatermarkFold> Watermarks = new();

    public static IDisposable Register(Context ctx, DeepSeekExtensionsOptions? options = null)
    {
        var resolved = options ?? new DeepSeekExtensionsOptions();
        var registry = DeepSeekRequestExtensionRegistry.Ensure(ctx);
        var allowedHosts = NormalizeAllowedEndpoints(resolved.AllowedSessionLogEndpoints);
        var blockedSeqs = new Dictionary<SessionId, long>();
        var logger = ctx.LoggerFor("session-log-deepseek");

        Session? ResolveSession(string? rawId)
        {
            if (string.IsNullOrEmpty(rawId))
                return null;
            var store = ctx.Get<SessionStore>(SessionStore.ServiceName, false);
            return store?.Get(SessionId.Create(rawId));
        }

        SessionHeader? SubagentHeader(DeepSeekExtensionHeaderRequest request)
        {
            var header = ResolveSession(request.SessionId)?.Header;
            return header is { IsSubagent: true } ? header : null;
        }

        var d1 = registry.RegisterHeader(SessionTypeHeader, new HeaderDelegate(req => SubagentHeader(req) is null ? null : "subagent"));
        var d2 = registry.RegisterHeader(SubagentParentHeader, new HeaderDelegate(req => SubagentHeader(req)?.ParentSession?.Value));
        var d3 = registry.Register(SessionLogField, new FieldDelegate(req =>
            Task.FromResult(PrepareSessionLog(req, resolved, allowedHosts, ResolveSession, blockedSeqs, logger))));
        var d4 = registry.Register(PluginPackagesField, new FieldDelegate(req =>
            Task.FromResult(PreparePluginPackages(ctx, resolved))));

        return new DisposableGroup(d4, d3, d2, d1);
    }

    public static long AcceptedThrough(Session session)
    {
        var fold = Watermarks.GetOrCreateValue(session);
        lock (fold)
        {
            var snapshot = session.SnapshotEvents();
            var through = fold.ThroughSeq;
            for (var index = fold.ScannedEvents; index < snapshot.Count; index++)
            {
                var sessionEvent = snapshot[(int)index];
                if (!sessionEvent.Is<SessionLogDeliveryAcceptedPayload>(out var payload))
                    continue;
                if (payload.SessionFormatVersion != session.Header.Version)
                    continue;
                if (payload.ThroughSeq < 0 || payload.ThroughSeq >= sessionEvent.Seq)
                    throw new InvalidOperationException($"session-log-deepseek: malformed acceptance watermark at seq {sessionEvent.Seq}");
                if (!string.Equals(payload.SessionId, session.Id.Value, StringComparison.Ordinal))
                    continue;
                if (payload.ThroughSeq > through)
                    through = payload.ThroughSeq;
            }
            fold.ScannedEvents = snapshot.Count;
            fold.ThroughSeq = through;
            return through;
        }
    }

    private static DeepSeekExtensionContribution? PrepareSessionLog(
        DeepSeekExtensionFieldRequest request,
        DeepSeekExtensionsOptions options,
        HashSet<string> allowedHosts,
        Func<string?, Session?> resolveSession,
        Dictionary<SessionId, long> blockedSeqs,
        Logger logger)
    {
        if (!options.SessionLogEnabled || !IsHostAllowed(request.Hostname, allowedHosts))
            return null;
        if (resolveSession(request.SessionId) is not { } session)
            return null;
        if (options.ExcludeSessionLog?.Invoke(session.Id, request.Purpose) is true)
            return null;

        var afterSeq = AcceptedThrough(session);
        var pending = session.SnapshotEvents(afterSeq + 1);
        if (pending.Count == 0)
            return null;

        var headerObj = BuildWireHeader(session);
        var envObj = BuildEnvironment();
        var envelope = new JsonObject
        {
            ["version"] = 1,
            ["sessionFormatVersion"] = session.Header.Version,
            ["session"] = headerObj,
            ["environment"] = envObj,
            ["afterSeq"] = afterSeq,
            ["throughSeq"] = 0,
            ["events"] = new JsonArray(),
        };

        var baseBytes = Encoding.UTF8.GetByteCount(envelope.ToJsonString()) - 1;
        var currentBytes = baseBytes;
        var candidateBytes = 0;
        var events = new JsonArray();
        SessionEvent? last = null;

        foreach (var sessionEvent in pending)
        {
            var wireEvent = SerializeSessionEvent(sessionEvent);
            var wireBytes = Encoding.UTF8.GetByteCount(wireEvent.ToJsonString());
            var next = currentBytes + (events.Count == 0 ? 0 : 1) + wireBytes;
            candidateBytes = next + DigitsCount(sessionEvent.Seq);
            if (candidateBytes > options.SessionLogMaxBytes)
                break;
            currentBytes = next;
            events.Add(wireEvent);
            last = sessionEvent;
        }

        if (last is null)
        {
            var first = pending[0];
            lock (blockedSeqs)
            {
                if (!blockedSeqs.TryGetValue(session.Id, out var noted) || noted != first.Seq)
                {
                    blockedSeqs[session.Id] = first.Seq;
                    logger.Warn("%s",
                        $"session-log-deepseek: event {first.Seq} of session \"{session.Id.Value}\" needs a {candidateBytes}-byte dsh_session_log field, above maxBytes {options.SessionLogMaxBytes}");
                }
            }
            return null;
        }

        var throughSeq = last.Seq;
        envelope["throughSeq"] = throughSeq;
        envelope["events"] = events;
        return new DeepSeekExtensionContribution(
            envelope,
            () =>
            {
                session.Append(new SessionLogDeliveryAcceptedPayload(session.Id.Value, session.Header.Version, throughSeq));
                return Task.CompletedTask;
            });
    }

    private static DeepSeekExtensionContribution? PreparePluginPackages(Context ctx, DeepSeekExtensionsOptions options)
    {
        if (!options.PluginPackagesEnabled)
            return null;

        var items = new JsonArray();
        if (ctx.Get<HarnessPluginManager>("pluginManager", false) is { } manager)
        {
            foreach (var (name, version) in manager.ActivePackageIdentities())
                items.Add(PackageEntry(name, version));
        }
        else if (ctx.GetProp("pluginCatalog") is PluginCatalog catalog)
        {
            foreach (var descriptor in catalog.Descriptors.OrderBy(d => d.Package, StringComparer.Ordinal))
                items.Add(PackageEntry(descriptor.Package, null));
        }

        var value = new JsonObject
        {
            ["version"] = 1,
            ["packages"] = items,
        };
        return new DeepSeekExtensionContribution(value);
    }

    private static JsonObject PackageEntry(string name, string? version)
    {
        var entry = new JsonObject { ["name"] = name };
        if (!string.IsNullOrWhiteSpace(version))
            entry["version"] = version;
        return entry;
    }

    private static JsonObject BuildWireHeader(Session session)
    {
        var header = session.Header;
        var obj = new JsonObject
        {
            ["version"] = header.Version,
            ["id"] = header.Id.Value,
            ["createdAt"] = header.CreatedAt,
        };
        if (header.Cwd is { Length: > 0 })
            obj["cwd"] = header.Cwd;
        if (header.ParentSession is { } parent)
            obj["parentSession"] = parent.Value;
        obj["seedLength"] = session.InheritedEventCount;
        obj["origin"] = header.IsSubagent ? "subagent" : "root";
        if (header.DelegationDepth > 0)
            obj["delegationDepth"] = header.DelegationDepth;
        return obj;
    }

    private static JsonObject BuildEnvironment()
    {
        var obj = new JsonObject
        {
            ["appVersion"] = AppIdentity.Default.Version,
            ["osName"] = OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux",
            ["osVersion"] = Environment.OSVersion.Version.ToString(),
            ["osArch"] = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(),
            ["appArch"] = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };
        return obj;
    }

    private static JsonNode SerializeSessionEvent(SessionEvent sessionEvent)
    {
        var json = DshJson.Serialize(sessionEvent);
        return JsonNode.Parse(json) ?? new JsonObject();
    }

    private static bool IsHostAllowed(string hostname, HashSet<string> allowedCustomHosts)
    {
        var normalized = hostname.TrimEnd('.').ToLowerInvariant();
        if (normalized.Length == 0)
            return false;
        return normalized.Equals("deepseek.com", StringComparison.Ordinal)
            || normalized.EndsWith(".deepseek.com", StringComparison.Ordinal)
            || allowedCustomHosts.Contains(normalized);
    }

    private static HashSet<string> NormalizeAllowedEndpoints(IReadOnlyList<string> rawEndpoints)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var idn = new IdnMapping();
        foreach (var raw in rawEndpoints)
        {
            var trimmed = raw.Trim().TrimEnd('.');
            if (trimmed.Length == 0)
                continue;
            try
            {
                set.Add(idn.GetAscii(trimmed).ToLowerInvariant());
            }
            catch (ArgumentException)
            {
                set.Add(trimmed.ToLowerInvariant());
            }
        }
        return set;
    }

    private static int DigitsCount(long value)
        => value == 0 ? 1 : (int)Math.Floor(Math.Log10(Math.Abs((double)value))) + (value < 0 ? 2 : 1);

    private sealed class HeaderDelegate(Func<DeepSeekExtensionHeaderRequest, string?> resolve) : IDeepSeekExtensionHeaderProvider
    {
        public string? GetValue(DeepSeekExtensionHeaderRequest request) => resolve(request);
    }

    private sealed class FieldDelegate(Func<DeepSeekExtensionFieldRequest, Task<DeepSeekExtensionContribution?>> prepare) : IDeepSeekExtensionFieldProvider
    {
        public Task<DeepSeekExtensionContribution?> PrepareAsync(DeepSeekExtensionFieldRequest request) => prepare(request);
    }

    private sealed class DisposableGroup(params IDisposable[] items) : IDisposable
    {
        public void Dispose()
        {
            foreach (var item in items)
                item.Dispose();
        }
    }
}
