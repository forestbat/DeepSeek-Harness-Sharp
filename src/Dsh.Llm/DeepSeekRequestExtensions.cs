using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dsh.Runtime;

namespace Dsh.Llm;

public sealed record DeepSeekExtensionHeaderRequest(
    string Hostname,
    string? SessionId,
    GeneratePurpose? Purpose);

public sealed record DeepSeekExtensionFieldRequest(
    string Hostname,
    string? SessionId,
    GeneratePurpose? Purpose,
    JsonObject Body,
    CancellationToken CancellationToken);

public sealed record DeepSeekExtensionContribution
{
    public JsonNode? Value { get; }
    public ReadOnlyMemory<byte>? RawUtf8Json { get; }
    public Func<Task>? OnAccept { get; }

    public DeepSeekExtensionContribution(JsonNode value, Func<Task>? onAccept = null)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
        OnAccept = onAccept;
    }

    private DeepSeekExtensionContribution(ReadOnlyMemory<byte> rawUtf8Json, Func<Task>? onAccept)
    {
        RawUtf8Json = rawUtf8Json;
        OnAccept = onAccept;
    }

    public static DeepSeekExtensionContribution FromRawUtf8Json(ReadOnlyMemory<byte> utf8Json, Func<Task>? onAccept = null)
        => new(utf8Json, onAccept);

    public void WriteTo(Utf8JsonWriter writer)
    {
        if (RawUtf8Json is { } raw)
            writer.WriteRawValue(raw.Span);
        else
            Value!.WriteTo(writer);
    }
}

public sealed record DeepSeekPreparedExtensions(
    IReadOnlyDictionary<string, DeepSeekExtensionContribution> Fields,
    Func<Task> AcceptAsync);

public interface IDeepSeekExtensionFieldProvider
{
    Task<DeepSeekExtensionContribution?> PrepareAsync(DeepSeekExtensionFieldRequest request);
}

public interface IDeepSeekExtensionHeaderProvider
{
    string? GetValue(DeepSeekExtensionHeaderRequest request);
}

/**
 * Plugins contribute validated top-level request fields and `x-deepseek-harness-` headers for DeepSeek requests.
 */
public sealed partial class DeepSeekRequestExtensionRegistry : Service
{
    public const string ServiceName = "deepseekLlmApiExtensions";

    private static readonly HashSet<string> ReservedAdapterHeaders = new(StringComparer.Ordinal)
    {
        "x-deepseek-harness-user-id",
        "x-deepseek-harness-session-id",
        "x-deepseek-harness-compact",
    };

    [GeneratedRegex("""^x-deepseek-harness-[0-9a-z]+(?:-[0-9a-z]+)*$""")]
    private static partial Regex HeaderNamePattern();

    [GeneratedRegex("""^[\x21-\x7e](?:[\t\x20-\x7e]*[\x21-\x7e])?$""")]
    private static partial Regex HeaderValuePattern();

    private readonly Lock _gate = new();
    private readonly Dictionary<string, IDeepSeekExtensionFieldProvider> _providers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IDeepSeekExtensionHeaderProvider> _headerProviders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warnedFields = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warnedHeaders = new(StringComparer.Ordinal);
    private readonly Logger _logger;

    public DeepSeekRequestExtensionRegistry(Context ctx) : base(ctx, ServiceName)
    {
        _logger = ctx.LoggerFor(ServiceName);
    }

    public static DeepSeekRequestExtensionRegistry Ensure(Context ctx)
        => ctx.Get<DeepSeekRequestExtensionRegistry>(ServiceName, false) ?? new DeepSeekRequestExtensionRegistry(ctx);

    public bool HasFieldProviders
    {
        get
        {
            lock (_gate)
                return _providers.Count > 0;
        }
    }

    public IDisposable Register(string fieldName, IDeepSeekExtensionFieldProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrEmpty(fieldName) || !string.Equals(fieldName, fieldName.Trim(), StringComparison.Ordinal))
            throw new ArgumentException("DeepSeek extension field must be a non-blank trimmed string.", nameof(fieldName));
        lock (_gate)
        {
            if (!_providers.TryAdd(fieldName, provider))
                throw new InvalidOperationException($"DeepSeek extension field \"{fieldName}\" is already registered.");
        }
        return new CallbackDisposable(() =>
        {
            lock (_gate)
                _providers.Remove(fieldName);
        });
    }

    public IDisposable RegisterHeader(string headerName, IDeepSeekExtensionHeaderProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!HeaderNamePattern().IsMatch(headerName))
            throw new ArgumentException($"DeepSeek extension header \"{headerName}\" must match x-deepseek-harness-<kebab-case>.", nameof(headerName));
        if (ReservedAdapterHeaders.Contains(headerName))
            throw new ArgumentException($"DeepSeek extension header \"{headerName}\" is reserved for the adapter.", nameof(headerName));
        lock (_gate)
        {
            if (!_headerProviders.TryAdd(headerName, provider))
                throw new InvalidOperationException($"DeepSeek extension header \"{headerName}\" is already registered.");
        }
        return new CallbackDisposable(() =>
        {
            lock (_gate)
                _headerProviders.Remove(headerName);
        });
    }

    public IReadOnlyDictionary<string, string> PrepareHeaders(DeepSeekExtensionHeaderRequest request)
    {
        KeyValuePair<string, IDeepSeekExtensionHeaderProvider>[] snapshot;
        lock (_gate)
            snapshot = [.. _headerProviders];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, provider) in snapshot)
        {
            string? raw;
            try
            {
                raw = provider.GetValue(request);
            }
            catch (Exception error)
            {
                WarnHeaderOnce(name, $"header preparation failed: {error.Message}");
                continue;
            }
            if (raw is null)
                continue;
            if (!HeaderValuePattern().IsMatch(raw))
            {
                WarnHeaderOnce(name, "header value contains forbidden whitespace or non-ASCII characters");
                continue;
            }
            result[name] = raw;
        }
        return result;
    }

    public async Task<DeepSeekPreparedExtensions> PrepareAsync(DeepSeekExtensionFieldRequest request)
    {
        request.CancellationToken.ThrowIfCancellationRequested();
        KeyValuePair<string, IDeepSeekExtensionFieldProvider>[] snapshot;
        lock (_gate)
            snapshot = [.. _providers];
        if (snapshot.Length == 0)
            return new DeepSeekPreparedExtensions(new Dictionary<string, DeepSeekExtensionContribution>(), () => Task.CompletedTask);

        var prepared = await Task.WhenAll(snapshot.Select(entry => PrepareSingleAsync(entry.Key, entry.Value, request))).ConfigureAwait(false);
        request.CancellationToken.ThrowIfCancellationRequested();

        var fields = new Dictionary<string, DeepSeekExtensionContribution>(StringComparer.Ordinal);
        var callbacks = new List<Func<Task>>();
        foreach (var item in prepared)
        {
            if (item is null)
                continue;
            fields[item.Value.Field] = item.Value.Contribution;
            if (item.Value.Contribution.OnAccept is { } accept)
                callbacks.Add(accept);
        }

        Task? acceptance = null;
        var acceptGate = new Lock();
        return new DeepSeekPreparedExtensions(fields, () =>
        {
            lock (acceptGate)
                return acceptance ??= AcceptAllAsync(callbacks);
        });
    }

    private async Task<(string Field, DeepSeekExtensionContribution Contribution)?> PrepareSingleAsync(
        string field,
        IDeepSeekExtensionFieldProvider provider,
        DeepSeekExtensionFieldRequest request)
    {
        try
        {
            var contribution = await provider.PrepareAsync(request).ConfigureAwait(false);
            return contribution is null ? null : (field, contribution);
        }
        catch (OperationCanceledException) when (request.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            WarnFieldOnce(field, error);
            return null;
        }
    }

    private static async Task AcceptAllAsync(IReadOnlyList<Func<Task>> callbacks)
    {
        if (callbacks.Count == 0)
            return;
        var exceptions = new List<Exception>();
        foreach (var callback in callbacks)
        {
            try
            {
                await callback().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                exceptions.Add(error);
            }
        }
        if (exceptions.Count == 1)
            throw exceptions[0];
        if (exceptions.Count > 1)
            throw new AggregateException("DeepSeek LLM API extension acceptance failed", exceptions);
    }

    private void WarnFieldOnce(string field, Exception error)
    {
        lock (_gate)
        {
            if (!_warnedFields.Add(field))
                return;
        }
        _logger.Warn("%s", $"deepseek-llm-api-extensions: omitting field \"{field}\" because preparation failed: {error.Message}");
    }

    private void WarnHeaderOnce(string header, string reason)
    {
        lock (_gate)
        {
            if (!_warnedHeaders.Add(header))
                return;
        }
        _logger.Warn("%s", $"deepseek-llm-api-extensions: omitting header \"{header}\" ({reason})");
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;

        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
