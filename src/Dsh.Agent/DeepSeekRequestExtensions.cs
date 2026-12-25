using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    private static readonly byte[] EnvironmentUtf8Json = BuildEnvironmentUtf8Json();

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
            Task.FromResult(PreparePluginPackages(ctx, resolved, req.CancellationToken))));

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

        var measureBuffer = new ArrayBufferWriter<byte>();
        using (var measureWriter = new Utf8JsonWriter(measureBuffer))
            WriteSessionLogEnvelope(measureWriter, session, afterSeq, throughSeq: 0, "[]"u8);

        var currentBytes = measureBuffer.WrittenCount - 1;
        var candidateBytes = 0;
        var eventCount = 0;
        var eventBuffer = new ArrayBufferWriter<byte>();
        using var eventWriter = new Utf8JsonWriter(eventBuffer);
        var eventsBuffer = new ArrayBufferWriter<byte>();
        eventsBuffer.Write("["u8);
        SessionEvent? last = null;

        foreach (var sessionEvent in pending)
        {
            eventBuffer.Clear();
            eventWriter.Reset(eventBuffer);
            DshJson.Serialize(eventWriter, sessionEvent);
            eventWriter.Flush();

            var wireBytes = eventBuffer.WrittenCount;
            var next = currentBytes + (eventCount == 0 ? 0 : 1) + wireBytes;
            candidateBytes = next + DigitsCount(sessionEvent.Seq);
            if (candidateBytes > options.SessionLogMaxBytes)
                break;

            if (eventCount > 0)
                eventsBuffer.Write(","u8);
            eventsBuffer.Write(eventBuffer.WrittenSpan);
            currentBytes = next;
            eventCount++;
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

        eventsBuffer.Write("]"u8);
        var throughSeq = last.Seq;
        var outputBuffer = new ArrayBufferWriter<byte>(currentBytes + DigitsCount(throughSeq));
        using (var outputWriter = new Utf8JsonWriter(outputBuffer))
            WriteSessionLogEnvelope(outputWriter, session, afterSeq, throughSeq, eventsBuffer.WrittenSpan);

        return DeepSeekExtensionContribution.FromRawUtf8Json(
            outputBuffer.WrittenMemory,
            () =>
            {
                session.Append(new SessionLogDeliveryAcceptedPayload(session.Id.Value, session.Header.Version, throughSeq));
                return Task.CompletedTask;
            });
    }

    private static DeepSeekExtensionContribution? PreparePluginPackages(
        Context ctx, DeepSeekExtensionsOptions options, CancellationToken cancellationToken)
    {
        if (!options.PluginPackagesEnabled)
            return null;

        var items = new JsonArray();
        if (ctx.Get<HarnessPluginManager>("pluginManager", false) is { } manager)
        {
            foreach (var (name, version) in manager.ActivePackageIdentities(cancellationToken))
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

    private static void WriteSessionLogEnvelope(
        Utf8JsonWriter writer,
        Session session,
        long afterSeq,
        long throughSeq,
        ReadOnlySpan<byte> rawEventsArray)
    {
        writer.WriteStartObject();
        writer.WriteNumber("version", 1);
        writer.WriteNumber("sessionFormatVersion", session.Header.Version);
        writer.WritePropertyName("session");
        WriteWireHeader(writer, session);
        writer.WritePropertyName("environment");
        writer.WriteRawValue(EnvironmentUtf8Json, skipInputValidation: true);
        writer.WriteNumber("afterSeq", afterSeq);
        writer.WriteNumber("throughSeq", throughSeq);
        writer.WritePropertyName("events");
        writer.WriteRawValue(rawEventsArray, skipInputValidation: true);
        writer.WriteEndObject();
    }

    private static void WriteWireHeader(Utf8JsonWriter writer, Session session)
    {
        var header = session.Header;
        writer.WriteStartObject();
        writer.WriteNumber("version", header.Version);
        writer.WriteString("id", header.Id.Value);
        writer.WriteNumber("createdAt", header.CreatedAt);
        if (header.Cwd is { Length: > 0 })
            writer.WriteString("cwd", header.Cwd);
        if (header.ParentSession is { } parent)
            writer.WriteString("parentSession", parent.Value);
        writer.WriteNumber("seedLength", session.InheritedEventCount);
        writer.WriteString("origin", header.IsSubagent ? "subagent" : "root");
        if (header.DelegationDepth is { } delegationDepth && delegationDepth > 0)
            writer.WriteNumber("delegationDepth", delegationDepth);
        writer.WriteEndObject();
    }

    private static byte[] BuildEnvironmentUtf8Json()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("appVersion", AppIdentity.Default.Version);
            writer.WriteString("osName", OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux");
            writer.WriteString("osVersion", Environment.OSVersion.Version.ToString());
            writer.WriteString("osArch", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());
            writer.WriteString("appArch", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
            writer.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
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
    {
        var count = value < 0 ? 2 : 1;
        while ((value /= 10) != 0)
            count++;
        return count;
    }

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
