using System.Text.Json;
using Dsh.Runtime;

namespace Dsh.Plugins;

/// <summary>The explicit capability boundary shared by managed and native plugins.</summary>
public interface IPluginHost
{
    IDisposable RegisterTool(PluginToolDefinition definition);
    ValueTask<JsonElement> CallAsync(string operation, JsonElement arguments, CancellationToken cancellationToken = default);
    void Log(int level, string message);
}

public interface IPluginHostFactory
{
    const string ServiceName = "pluginCapabilities";

    IPluginHost Create(string package, Context context);
}

/** Optional worker bridge for callbacks whose pipeline lives in the host. */
public interface IPluginHostRemoteCalls
{
    IDisposable RegisterEventDispatcher(Func<string, string, Task<string>> dispatch);
    IDisposable RegisterCallbackDispatcher(Func<string, string, Task<string>> dispatch);
}

public sealed record PluginToolDefinition(
    string Name,
    string Description,
    JsonElement Parameters,
    Func<JsonElement, CancellationToken, ValueTask<JsonElement>> Execute)
{
    public JsonElement? OutputSchema { get; init; }
    public long? TimeoutMs { get; init; }
    public string? AgentId { get; init; }

    /** Returns a JSON array of content blocks for published tool output, or null to use the default text render. */
    public Func<JsonElement, JsonElement, string?>? Render { get; init; }

    /** Returns the JSON presentation metadata for one completed call, or null when the tool declares none. */
    public Func<JsonElement, JsonElement, JsonElement?>? PresentationMeta { get; init; }

    /** Returns whether concurrent calls with these arguments are safe; null leaves the host default. */
    public Func<JsonElement, bool>? IsConcurrencySafe { get; init; }

    /** Returns a JSON array of content blocks replacing the finalized result content, or null to keep it. */
    public Func<JsonElement, JsonElement, string?>? FinalizeContent { get; init; }

    /** Executes with the host-provided JSON execution context; null falls back to Execute. */
    public Func<JsonElement, JsonElement, CancellationToken, ValueTask<JsonElement>>? ExecuteWithContext { get; init; }
}

public static class PluginHostOperations
{
    /// <summary>Maximum encoded capability or worker protocol frame size.</summary>
    public const int MaximumFrameBytes = 1024 * 1024;

    /// <summary>Maximum tool registrations owned by a capability host or shared worker.</summary>
    public const int MaximumTools = 256;

    /// <summary>{path, offset?, count?} returns {data: base64, length, eof}.</summary>
    public const string ReadFile = "files.read";

    /// <summary>{path, data: base64, append?} returns {bytesWritten}.</summary>
    public const string WriteFile = "files.write";

    /// <summary>{url, method?, headers?, body?: base64} returns {status, headers, body: base64}.</summary>
    public const string SendHttp = "http.send";

    /// <summary>{capabilities: string[]} requires direct Node capabilities before activation.</summary>
    public const string RequireCapabilities = "runtime.requireCapabilities";
}
