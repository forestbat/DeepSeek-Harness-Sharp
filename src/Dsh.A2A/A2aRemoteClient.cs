using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using A2A;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Runtime;
using A2AMessage = A2A.Message;
using A2APart = A2A.Part;
using A2ARole = A2A.Role;

namespace Dsh.A2A;

public sealed record A2aTaskView(string Id, string ContextId, string State, string? Answer, string? Error);

public sealed record A2aTaskResult(bool Ok, A2aTaskView? Task, string? Answer, string? Error);

public sealed record A2aTasksResult(bool Ok, IReadOnlyList<A2aTaskView> Tasks, string? Error);

public sealed record A2aCardResult(
    bool Ok,
    string Name,
    string Description,
    string Version,
    bool Streaming,
    IReadOnlyList<string> Interfaces,
    IReadOnlyList<string> Skills,
    string? Error);

/**
 * A2A Client: 用官方 SDK(A2ACardResolver/A2AClient) 调用远端 A2A Server。
 * 支持 TTL 缓存 AgentCard 与可选 contextId 多轮续接。
 */
public sealed class A2aRemoteClient(
    IReadOnlyDictionary<string, A2aRemoteSettings> remotes,
    OutboundProxy? proxy = null,
    TimeSpan? cardCacheTtl = null,
    TimeProvider? clock = null) : IDisposable
{
    private const int MaxCardCacheEntries = 256;
    private const string ProtocolVersionHeader = "A2A-Version";
    private static readonly TimeSpan DefaultCardCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DefaultRpcTimeout = TimeSpan.FromSeconds(30);

    private sealed record CachedCard(AgentCard Card, DateTimeOffset ExpiresAt);

    private readonly IReadOnlyDictionary<string, A2aRemoteSettings> _remotes = remotes;
    private readonly HttpMessageHandler _sharedHandler = (proxy ?? new OutboundProxy()).CreateHandler();
    private readonly TimeSpan _cardCacheTtl = cardCacheTtl ?? DefaultCardCacheTtl;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, CachedCard> _cardCache = new(StringComparer.Ordinal);

    public void Dispose() => _sharedHandler.Dispose();

    public async Task<A2aCardResult> CardAsync(string target, CancellationToken cancellationToken)
    {
        var (baseUri, headers, _) = Resolve(target);
        var card = await GetOrFetchCardAsync(baseUri, headers, DefaultRpcTimeout, cancellationToken).ConfigureAwait(false);
        return new A2aCardResult(
            true,
            card.Name,
            card.Description,
            card.Version,
            card.Capabilities.Streaming ?? false,
            [.. card.SupportedInterfaces.Select(entry => $"{entry.ProtocolBinding} {SanitizeEndpoint(entry.Url) ?? entry.Url}")],
            [.. card.Skills.Select(skill => $"{skill.Id}: {skill.Name}")],
            null);
    }

    public Task<A2aTaskResult> SendAsync(string target, string message, bool wait, int timeoutSeconds, CancellationToken cancellationToken)
        => SendAsync(target, message, wait, TimeSpan.FromSeconds(timeoutSeconds), contextId: null, cancellationToken);

    public Task<A2aTaskResult> SendAsync(
        string target,
        string message,
        bool wait,
        int timeoutSeconds,
        string? contextId,
        CancellationToken cancellationToken = default)
        => SendAsync(target, message, wait, TimeSpan.FromSeconds(timeoutSeconds), contextId, cancellationToken);

    /// <summary>Sends a user message; timeout bounds connect/card discovery, SendMessage RPC, and polling. When wait is true, a hanging connect/RPC throws TimeoutException whereas responsive non-terminal polling returns the latest Task view upon budget exhaustion.</summary>
    public Task<A2aTaskResult> SendAsync(
        string target,
        string message,
        bool wait,
        TimeSpan timeout,
        string? contextId,
        CancellationToken cancellationToken = default)
    {
        var deadline = timeout == Timeout.InfiniteTimeSpan
            ? (DateTimeOffset?)null
            : _clock.GetUtcNow().Add(timeout);
        return WithClientAsync(
            target,
            async (client, ct) =>
            {
                var request = new SendMessageRequest
                {
                    Message = new A2AMessage
                    {
                        MessageId = Guid.NewGuid().ToString("N"),
                        ContextId = A2aContextMapping.NormalizeContextId(contextId),
                        Role = A2ARole.User,
                        Parts = [A2APart.FromText(message)],
                    },
                    Configuration = new SendMessageConfiguration { ReturnImmediately = true },
                };
                var rpcTimeout = ResolveRpcTimeout(deadline, _clock);
                var response = await RunWithRpcTimeoutAsync(
                    rpcTimeout,
                    _clock,
                    "SendMessage",
                    innerCt => client.SendMessageAsync(request, innerCt),
                    ct).ConfigureAwait(false);
                if (response.Task is not { } task)
                    return new A2aTaskResult(true, null, response.Message is { } direct ? Join(direct.Parts) : null, null);
                if (wait)
                    task = await PollAsync(client, task, deadline, _clock, ct).ConfigureAwait(false);
                return new A2aTaskResult(true, View(task), null, null);
            },
            cancellationToken,
            deadline);
    }

    public Task<A2aTaskResult> GetAsync(string target, string taskId, CancellationToken cancellationToken)
        => RunRpcAsync(
            target,
            async (client, ct) =>
            {
                var task = await client.GetTaskAsync(new GetTaskRequest { Id = taskId }, ct).ConfigureAwait(false);
                return new A2aTaskResult(true, View(task), null, null);
            },
            cancellationToken);

    public Task<A2aTasksResult> ListAsync(string target, string? contextId, int pageSize, CancellationToken cancellationToken)
        => RunRpcAsync(
            target,
            async (client, ct) =>
            {
                var response = await client.ListTasksAsync(
                    new ListTasksRequest { ContextId = A2aContextMapping.NormalizeContextId(contextId), PageSize = pageSize },
                    ct).ConfigureAwait(false);
                return new A2aTasksResult(true, [.. response.Tasks.Select(View)], null);
            },
            cancellationToken);

    /// <summary>Polls an existing task up to timeout across connect/card fetch and GetTask RPCs, throwing TimeoutException if non-terminal.</summary>
    internal Task<A2aTaskResult> PollTaskAsync(
        string target,
        string taskId,
        TimeSpan timeout,
        AgentId agentId,
        string safeTargetId,
        CancellationToken cancellationToken = default)
    {
        var deadline = timeout == Timeout.InfiniteTimeSpan
            ? (DateTimeOffset?)null
            : _clock.GetUtcNow().Add(timeout);
        return WithClientAsync(
            target,
            async (client, ct) =>
            {
                var task = await GetTaskWithTimeoutAsync(client, taskId, ResolveRpcTimeout(deadline, _clock), _clock, ct).ConfigureAwait(false);
                task = await PollAsync(client, task, deadline, _clock, ct).ConfigureAwait(false);
                if (!IsTerminal(task.Status.State))
                    throw new TimeoutException($"Timed out waiting for agent execution {agentId.Value} (target {safeTargetId}) after {timeout}.");
                return new A2aTaskResult(true, View(task), null, null);
            },
            cancellationToken,
            deadline);
    }

    public Task<A2aTaskResult> CancelAsync(string target, string taskId, CancellationToken cancellationToken)
        => RunRpcAsync(
            target,
            async (client, ct) =>
            {
                var task = await client.CancelTaskAsync(new CancelTaskRequest { Id = taskId }, ct).ConfigureAwait(false);
                return new A2aTaskResult(true, View(task), null, null);
            },
            cancellationToken);

    private async Task<T> RunRpcAsync<T>(
        string target,
        Func<A2AClient, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var rpcCts = new CancellationTokenSource(DefaultRpcTimeout, _clock);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, rpcCts.Token);
        return await WithClientAsync(target, operation, linkedCts.Token).ConfigureAwait(false);
    }

    private async Task<T> WithClientAsync<T>(
        string target,
        Func<A2AClient, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        DateTimeOffset? deadline = null)
    {
        var connectTimeout = ResolveRpcTimeout(deadline, _clock);
        var (_, client, http) = await ConnectAsync(target, connectTimeout, cancellationToken).ConfigureAwait(false);
        using (http)
        using (client)
        {
            return await operation(client, cancellationToken).ConfigureAwait(false);
        }
    }

    public void InvalidateCardCache(string? target = null)
    {
        if (target is null)
        {
            _cardCache.Clear();
            return;
        }
        var (baseUri, headers, _) = Resolve(target);
        _cardCache.TryRemove(BuildCardCacheKey(baseUri, headers), out _);
    }

    internal static string? SanitizeEndpoint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && IsHttpScheme(uri))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = "",
                Password = "",
                Query = "",
                Fragment = "",
            };
            return builder.Uri.GetLeftPart(UriPartial.Path);
        }
        var cut = raw.IndexOfAny(['?', '#']);
        var stripped = cut >= 0 ? raw[..cut] : raw;
        var schemeEnd = stripped.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd >= 0)
        {
            var authorityStart = schemeEnd + 3;
            var pathStart = stripped.IndexOf('/', authorityStart);
            var authorityEnd = pathStart >= 0 ? pathStart : stripped.Length;
            var at = stripped.IndexOf('@', authorityStart, authorityEnd - authorityStart);
            if (at >= 0)
                stripped = string.Concat(stripped.AsSpan(0, authorityStart), stripped.AsSpan(at + 1));
        }
        return stripped;
    }

    private async Task<(AgentCard Card, A2AClient Client, HttpClient Http)> ConnectAsync(
        string target,
        TimeSpan connectTimeout,
        CancellationToken cancellationToken)
    {
        var (baseUri, headers, configuredRpcUri) = Resolve(target);
        var card = await RunWithRpcTimeoutAsync(
            connectTimeout,
            _clock,
            "Connect",
            innerCt => GetOrFetchCardAsync(baseUri, headers, connectTimeout, innerCt),
            cancellationToken).ConfigureAwait(false);
        var rpcUri = ResolveRpcUri(baseUri, configuredRpcUri, card);
        // 协议版本从 card 自动取(如 qwen 强制要求 A2A-Version: 1.0), 用户不必手填; 显式配置则优先。
        var rpcHeaders = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        if (!rpcHeaders.ContainsKey(ProtocolVersionHeader)
            && card.SupportedInterfaces.FirstOrDefault()?.ProtocolVersion is { Length: > 0 } version)
            rpcHeaders[ProtocolVersionHeader] = version;
        var http = new HttpClient(_sharedHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        Apply(http, rpcHeaders);
        return (card, new A2AClient(rpcUri, http), http);
    }

    private static Uri ResolveRpcUri(Uri baseUri, Uri? configuredRpcUri, AgentCard card)
    {
        var rpc = card.SupportedInterfaces.FirstOrDefault()?.Url;
        if (string.IsNullOrWhiteSpace(rpc))
            return configuredRpcUri ?? baseUri;
        if (!Uri.TryCreate(baseUri, rpc, out var resolved) || !IsHttpScheme(resolved))
            throw new InvalidOperationException($"agent card RPC URL \"{SanitizeEndpoint(rpc) ?? rpc}\" must be a valid http(s) URL");
        var allowed = IsSameOrigin(baseUri, resolved)
            || (configuredRpcUri is not null && IsSameOrigin(configuredRpcUri, resolved));
        if (!allowed)
        {
            throw new InvalidOperationException(
                $"agent card RPC URL \"{SanitizeEndpoint(resolved.AbsoluteUri) ?? resolved.Authority}\" does not match allowed origin \"{SanitizeEndpoint(baseUri.AbsoluteUri)}\"");
        }
        return resolved;
    }

    private static bool IsSameOrigin(Uri left, Uri right)
        => string.Equals(left.Scheme, right.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
            && left.Port == right.Port;

    private static bool IsHttpScheme(Uri uri)
        => string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private async Task<AgentCard> GetOrFetchCardAsync(
        Uri baseUri,
        IReadOnlyDictionary<string, string> headers,
        TimeSpan cardTimeout,
        CancellationToken cancellationToken)
    {
        var cacheKey = BuildCardCacheKey(baseUri, headers);
        var now = _clock.GetUtcNow();
        if (_cardCacheTtl > TimeSpan.Zero
            && _cardCache.TryGetValue(cacheKey, out var cached)
            && cached.ExpiresAt > now)
        {
            return cached.Card;
        }

        using var cardCts = new CancellationTokenSource(cardTimeout, _clock);
        using var linkedCardCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cardCts.Token);
        using var cardHttp = new HttpClient(_sharedHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        Apply(cardHttp, headers);
        var card = await FetchCardAsync(baseUri, cardHttp, linkedCardCts.Token).ConfigureAwait(false);
        if (_cardCacheTtl > TimeSpan.Zero)
        {
            if (_cardCache.Count >= MaxCardCacheEntries)
                TrimCardCache(_clock.GetUtcNow());
            _cardCache[cacheKey] = new CachedCard(card, _clock.GetUtcNow().Add(_cardCacheTtl));
        }
        return card;
    }

    private void TrimCardCache(DateTimeOffset now)
    {
        foreach (var (key, entry) in _cardCache)
        {
            if (entry.ExpiresAt <= now)
                _cardCache.TryRemove(key, out _);
        }
        while (_cardCache.Count >= MaxCardCacheEntries)
        {
            var oldest = _cardCache.MinBy(pair => pair.Value.ExpiresAt);
            if (string.IsNullOrEmpty(oldest.Key) || !_cardCache.TryRemove(oldest.Key, out _))
                break;
        }
    }

    private static string BuildCardCacheKey(Uri baseUri, IReadOnlyDictionary<string, string> headers)
    {
        if (headers.Count == 0)
            return baseUri.AbsoluteUri;
        var sorted = headers
            .Select(pair => (Name: pair.Key.ToLowerInvariant(), pair.Value))
            .OrderBy(pair => pair.Name, StringComparer.Ordinal)
            .ThenBy(pair => pair.Value, StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lengthPrefix = stackalloc byte[sizeof(int)];
        foreach (var (name, value) in sorted)
        {
            AppendLengthPrefixedUtf8(hash, lengthPrefix, name);
            AppendLengthPrefixedUtf8(hash, lengthPrefix, value);
        }
        var digest = Convert.ToHexString(hash.GetHashAndReset());
        return $"{baseUri.AbsoluteUri}|{digest}";
    }

    private static void AppendLengthPrefixedUtf8(IncrementalHash hash, Span<byte> lengthBuffer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        BinaryPrimitives.WriteInt32LittleEndian(lengthBuffer, bytes.Length);
        hash.AppendData(lengthBuffer);
        hash.AppendData(bytes);
    }

    private static void Apply(HttpClient http, IReadOnlyDictionary<string, string> headers)
    {
        foreach (var (name, value) in headers)
            http.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
    }

    /**
     * 自行抓取并解析 agent card, 而不是用 A2ACardResolver: proto3 JSON 会省略空的 repeated 字段,
     * 而 C# SDK 把 skills 等当作必需字段(如 qwen 的 card 不带 skills 时解析直接失败)。这里补齐缺省的空集合。
     */
    private static async Task<AgentCard> FetchCardAsync(Uri baseUri, HttpClient http, CancellationToken cancellationToken)
    {
        var cardUri = new Uri($"{baseUri.ToString().TrimEnd('/')}/.well-known/agent-card.json");
        var safeCardUri = SanitizeEndpoint(cardUri.AbsoluteUri) ?? cardUri.GetLeftPart(UriPartial.Path);
        var json = await http.GetStringAsync(cardUri, cancellationToken).ConfigureAwait(false);
        var node = JsonNode.Parse(json) as JsonObject
            ?? throw new InvalidOperationException($"agent card at {safeCardUri} is not a JSON object");
        foreach (var field in new[] { "supportedInterfaces", "skills", "defaultInputModes", "defaultOutputModes", "signatures" })
            node.TryAdd(field, new JsonArray());
        node.TryAdd("capabilities", new JsonObject());
        return JsonSerializer.Deserialize<AgentCard>(node.ToJsonString(), A2AJsonUtilities.DefaultOptions)
            ?? throw new InvalidOperationException($"agent card at {safeCardUri} could not be parsed");
    }

    private (Uri Base, Dictionary<string, string> Headers, Uri? ConfiguredRpcUri) Resolve(string target)
    {
        if (_remotes.TryGetValue(target, out var remote) && remote.Url is { Length: > 0 } url)
        {
            var (baseUri, headers) = Parse(url);
            foreach (var (name, value) in remote.Headers)
                headers[name] = value;
            if (remote.Token is { Length: > 0 } token && !headers.ContainsKey("authorization"))
                headers["authorization"] = $"Bearer {token}";
            Uri? configuredRpcUri = null;
            if (!string.IsNullOrWhiteSpace(remote.RpcUrl))
            {
                if (!Uri.TryCreate(remote.RpcUrl, UriKind.Absolute, out var parsedRpc) || !IsHttpScheme(parsedRpc))
                {
                    throw new InvalidOperationException(
                        $"a2a remote \"{target}\" rpc_url \"{SanitizeEndpoint(remote.RpcUrl) ?? remote.RpcUrl}\" is not an absolute http(s) URL");
                }
                configuredRpcUri = parsedRpc;
            }
            return (baseUri, headers, configuredRpcUri);
        }
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && IsHttpScheme(uri))
        {
            var (baseUri, headers) = Parse(target);
            return (baseUri, headers, null);
        }
        var safeTarget = SanitizeEndpoint(target) ?? target;
        throw new InvalidOperationException(
            $"a2a target \"{safeTarget}\" is neither a configured remote nor an absolute http(s) URL"
            + (_remotes.Count > 0 ? $" (configured: {string.Join(", ", _remotes.Keys)})" : ""));
    }

    /**
     * 一个目标就是一条 URL: 查询串里的 token 变成 Authorization: Bearer, 其余键值变成请求头。
     * 于是任何 A2A server 的连接信息都能压成一行字符串(便于粘贴/脚本产出), 不必展开成 YAML 的头映射。
     */
    private static (Uri Base, Dictionary<string, string> Headers) Parse(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || !IsHttpScheme(uri))
            throw new InvalidOperationException($"invalid a2a URL \"{SanitizeEndpoint(raw) ?? raw}\"");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var query = uri.Query.StartsWith('?') ? uri.Query[1..] : uri.Query;
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var name = Uri.UnescapeDataString(separator < 0 ? pair : pair[..separator]);
            var value = separator < 0 ? "" : Uri.UnescapeDataString(pair[(separator + 1)..]);
            if (name.Length == 0)
                continue;
            if (string.Equals(name, "token", StringComparison.OrdinalIgnoreCase))
                headers["authorization"] = $"Bearer {value}";
            else
                headers[name] = value;
        }
        var baseUri = new UriBuilder(uri) { Query = "", Fragment = "" }.Uri;
        return (baseUri, headers);
    }

    private static async Task<T> RunWithRpcTimeoutAsync<T>(
        TimeSpan timeout,
        TimeProvider clock,
        string operationName,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(timeout, clock);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        try
        {
            return await operation(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"A2A {operationName} RPC timed out after {timeout}.");
        }
    }

    private static TimeSpan ResolveRpcTimeout(DateTimeOffset? deadline, TimeProvider clock)
    {
        if (deadline is not { } limit)
            return DefaultRpcTimeout;
        var remaining = limit - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero)
            return TimeSpan.FromMilliseconds(1);
        return remaining < DefaultRpcTimeout ? remaining : DefaultRpcTimeout;
    }

    private static Task<AgentTask> GetTaskWithTimeoutAsync(
        A2AClient client,
        string taskId,
        TimeSpan rpcTimeout,
        TimeProvider clock,
        CancellationToken cancellationToken)
        => RunWithRpcTimeoutAsync(
            rpcTimeout,
            clock,
            "GetTask",
            ct => client.GetTaskAsync(new GetTaskRequest { Id = taskId }, ct),
            cancellationToken);

    private static async Task<AgentTask> PollAsync(
        A2AClient client,
        AgentTask task,
        DateTimeOffset? deadline,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var delayMs = AgentExecutionHandlePolling.DefaultPollInitialDelayMs;
        try
        {
            while (!IsTerminal(task.Status.State))
            {
                if (deadline is { } limit)
                {
                    var remaining = limit - clock.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                        break;
                    var stepDelay = Math.Min(delayMs, Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)));
                    await Task.Delay(TimeSpan.FromMilliseconds(stepDelay), clock, cancellationToken).ConfigureAwait(false);
                    remaining = limit - clock.GetUtcNow();
                    if (remaining <= TimeSpan.Zero)
                        break;
                }
                else
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), clock, cancellationToken).ConfigureAwait(false);
                }
                task = await GetTaskWithTimeoutAsync(client, task.Id, ResolveRpcTimeout(deadline, clock), clock, cancellationToken).ConfigureAwait(false);
                delayMs = Math.Min(delayMs * 2, AgentExecutionHandlePolling.DefaultPollMaxDelayMs);
            }
            return task;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var cancelCts = new CancellationTokenSource(DefaultRpcTimeout, clock);
                await client.CancelTaskAsync(new CancelTaskRequest { Id = task.Id }, cancelCts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    private static bool IsTerminal(TaskState state)
        => state is TaskState.Completed or TaskState.Failed or TaskState.Canceled or TaskState.Rejected;

    private static A2aTaskView View(AgentTask task)
    {
        var text = ExtractAnswer(task);
        return task.Status.State is TaskState.Failed or TaskState.Rejected
            ? new A2aTaskView(task.Id, task.ContextId, task.Status.State.ToString(), null, text)
            : new A2aTaskView(task.Id, task.ContextId, task.Status.State.ToString(), text, null);
    }

    private static string? ExtractAnswer(AgentTask task)
    {
        if (task.Status.Message is { Parts.Count: > 0 } message)
        {
            var fromStatus = Join(message.Parts);
            if (fromStatus.Length > 0)
                return fromStatus;
        }
        if (task.Artifacts is { Count: > 0 } artifacts)
        {
            var fromArtifacts = string.Concat(artifacts.SelectMany(artifact => Join(artifact.Parts)));
            if (fromArtifacts.Length > 0)
                return fromArtifacts;
        }
        return null;
    }

    private static string Join(IEnumerable<A2APart> parts)
        => string.Concat(parts.Select(part => part.Text).Where(text => !string.IsNullOrEmpty(text)));
}
