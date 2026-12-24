using System.Buffers;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.DeepSeek;

public sealed record DeepSeekConnectionOptions(
    string BaseUrl,
    string ApiKeyEnv,
    RequestDefaults Defaults,
    int MaxTokens,
    int DefaultContextWindow,
    IReadOnlyList<ProviderModelSpec> DeclaredModels,
    DeepSeekModelListing Listing,
    long StreamIdleTimeoutMs,
    ResolvedRetryPolicy RetryPolicy,
    AppIdentity? ClientIdentity = null,
    JsonObject? RequestBody = null,
    bool ModelsOnly = false,
    DeepSeekImageBudgetOptions? ImageBudgetsOverride = null,
    ProviderFilePolicy? FilePolicyOverride = null)
{
    public const long DefaultStreamIdleTimeoutMs = 300_000;
    public const int DefaultContextWindowValue = 1_000_000;
    public const int DefaultMaxTokens = 256_000;

    public DeepSeekImageBudgetOptions ImageBudgets => ImageBudgetsOverride ?? new();
    public ProviderFilePolicy FilePolicy => FilePolicyOverride ?? new();
}

public sealed class DeepSeekAdapterOptions
{
    public required Func<DeepSeekConnectionOptions> Options { get; init; }
    public required Func<DeepSeekConnectionOptions, CancellationToken, Task<LlmCredential>> ResolveCredential { get; init; }
    public required Func<string> ResolveUserId { get; init; }
    public Action<LlmCredential>? RejectCredential { get; init; }
    public DeepSeekRequestExtensionRegistry? Extensions { get; init; }
    public Action<string>? LogWarning { get; init; }
    public HttpClient? HttpClient { get; init; }
    public ProviderFileStore? FileStore { get; init; }
}

/**
 * Direct DeepSeek Messages transport with endpoint model discovery and request extensions.
 */
public sealed class DeepSeekAdapter : LlmAdapter
{
    private static readonly ReasoningEffortId OffEffort = ReasoningEffortId.Create("off");
    private static readonly ReasoningEffortId LowEffort = ReasoningEffortId.Create("low");
    private static readonly ReasoningEffortId HighEffort = ReasoningEffortId.Create("high");
    private static readonly ReasoningEffortId MaxEffort = ReasoningEffortId.Create("max");

    private static readonly IReadOnlyList<LlmReasoningEffortInfo> ReasoningEfforts =
    [
        new(OffEffort, "Off", "Use for simple tasks that do not need reasoning."),
        new(LowEffort, "Low", "Prefer for routine or latency-sensitive tasks."),
        new(HighEffort, "High", "The default balance for most tasks."),
        new(MaxEffort, "Max", "Reserve for the hardest quality-first tasks."),
    ];

    private static readonly IReadOnlyList<LlmReasoningEffortInfo> OffOnlyReasoningEfforts =
    [
        new(OffEffort, "Off", "Use for simple tasks that do not need reasoning."),
    ];

    private readonly ModelsDevReasoningSource _modelsDev = new("deepseek");
    private readonly DeepSeekAdapterOptions _config;
    private readonly HttpClient _http;
    private readonly ProviderFileStore _fileStore;
    private readonly HashSet<string> _warnedMessages = new(StringComparer.Ordinal);
    private readonly Lock _warnGate = new();

    public DeepSeekAdapter(string providerId, DeepSeekAdapterOptions config)
    {
        ProviderInfo = new LlmProviderInfo(providerId, "DeepSeek");
        _config = config;
        _http = config.HttpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _fileStore = config.FileStore ?? new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
    }

    public override LlmProviderInfo ProviderInfo { get; }

    public override ResolvedRetryPolicy ProviderRetryPolicy => _config.Options().RetryPolicy;

    public override IReadOnlyList<LlmModelInfo> ListModels()
    {
        var connection = _config.Options();
        connection.Listing.RequestRefresh();
        var discovered = connection.Listing.Entries;
        var ids = connection.DeclaredModels.Select(model => model.Id)
            .Concat(connection.ModelsOnly ? Enumerable.Empty<string>() : discovered.Select(model => model.Id))
            .Distinct(StringComparer.Ordinal);
        return
        [
            .. ids.Select(id => new LlmModelInfo(
                ProviderInfo.Id,
                id,
                NameOf(connection, id),
                null,
                InputModalitiesOf(connection, id))),
        ];
    }

    public override LlmResolvedModelInfo ResolveModel(string model)
    {
        var connection = _config.Options();
        var configured = connection.DeclaredModels.FirstOrDefault(entry => entry.Id == model);
        if (configured?.SystemPromptUpdate is { } systemPromptUpdate
            && systemPromptUpdate != SystemPromptUpdateModes.InHistory)
        {
            throw new LlmException(new LlmFailure(
                $"catalog model \"{model}\" systemPromptUpdate must be \"{SystemPromptUpdateModes.InHistory}\" when present",
                "INVALID_MODEL_INFO"));
        }
        if (configured?.ToolUpdate is { } toolUpdate
            && toolUpdate is not (ToolUpdateModes.AdditionOnly or ToolUpdateModes.InHistory))
        {
            throw new LlmException(new LlmFailure(
                $"catalog model \"{model}\" toolUpdate must be \"{ToolUpdateModes.AdditionOnly}\" or \"{ToolUpdateModes.InHistory}\" when present",
                "INVALID_MODEL_INFO"));
        }
        var listed = connection.Listing.Find(model);
        var promptUpdate = ResolveSystemPromptUpdate(configured, listed);
        var resolvedToolUpdate = ResolveToolUpdate(configured, listed, model);
        return new LlmResolvedModelInfo(
            ProviderInfo.Id,
            model,
            NameOf(connection, model),
            null,
            InputModalitiesOf(connection, model),
            listed?.ContextWindow ?? configured?.ContextWindow ?? connection.DefaultContextWindow,
            listed?.MaxOutputTokens ?? configured?.MaxOutputTokens ?? connection.MaxTokens,
            ReasoningOf(listed) ?? _modelsDev.ReasoningFor(model) ?? DefaultReasoning(connection),
            promptUpdate,
            resolvedToolUpdate);
    }

    private static string NameOf(DeepSeekConnectionOptions connection, string model)
        => connection.DeclaredModels.FirstOrDefault(entry => entry.Id == model)?.Name
            ?? connection.Listing.Find(model)?.Name
            ?? model;

    private IReadOnlyList<string> InputModalitiesOf(DeepSeekConnectionOptions connection, string model)
        => connection.Listing.Find(model)?.InputModalities
            ?? _modelsDev.InputModalitiesFor(model)
            ?? ["text"];

    private static string? ResolveSystemPromptUpdate(ProviderModelSpec? configured, DeepSeekListedModel? listed)
    {
        if (configured?.SystemPromptUpdate is not null)
            return configured.SystemPromptUpdate;
        if (listed?.SystemPromptUpdate is { Length: > 0 } declared)
            return declared == SystemPromptUpdateModes.InHistory ? SystemPromptUpdateModes.InHistory : null;
        return null;
    }

    private static string? ResolveToolUpdate(ProviderModelSpec? configured, DeepSeekListedModel? listed, string model)
    {
        if (string.Equals(model, "deepseek-chat", StringComparison.Ordinal))
            return null;
        if (configured?.ToolUpdate is not null)
            return configured.ToolUpdate;
        if (listed?.ToolUpdate is ToolUpdateModes.AdditionOnly or ToolUpdateModes.InHistory)
            return listed.ToolUpdate;
        return string.Equals(model, "deepseek-flash", StringComparison.Ordinal) ? ToolUpdateModes.AdditionOnly : null;
    }

    private static LlmModelReasoningInfo? ReasoningOf(DeepSeekListedModel? listed)
    {
        if (listed?.Efforts is not { Count: > 0 } efforts)
            return null;
        var info = LlmModelReasoningInfo.FromIds(efforts);
        return listed.DefaultEffort is { Length: > 0 } declared
            && efforts.Contains(declared, StringComparer.Ordinal)
                ? info with { DefaultEffort = ReasoningEffortId.Create(declared) }
                : info;
    }

    private static LlmModelReasoningInfo DefaultReasoning(DeepSeekConnectionOptions connection)
        => connection.Defaults.Thinking == "disabled"
            ? new LlmModelReasoningInfo(OffOnlyReasoningEfforts, OffEffort)
            : new LlmModelReasoningInfo(ReasoningEfforts, connection.Defaults.ReasoningEffort switch
            {
                "off" => OffEffort,
                "low" => LowEffort,
                "max" => MaxEffort,
                _ => HighEffort,
            });

    public override PreparedAdapterCall PrepareCall(string model, CancellationToken cancellationToken)
    {
        var connection = _config.Options();
        return new PreparedAdapterCall(model, (options, ct) => StreamWithConnection(options, connection, ct));
    }

    public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
        => StreamWithConnection(options, _config.Options(), cancellationToken);

    private async IAsyncEnumerable<StreamChunk> StreamWithConnection(
        GenerateOptions options,
        DeepSeekConnectionOptions connection,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var preparedImages = DeepSeekImages.Prepare(options, connection, InputModalitiesOf(connection, options.Model));

        var credential = await _config.ResolveCredential(connection, cancellationToken).ConfigureAwait(false);
        using var watchdog = new IdleWatchdog(cancellationToken, connection.StreamIdleTimeoutMs);

        IAsyncEnumerator<StreamChunk> iterator;
        try
        {
            iterator = Request(preparedImages, watchdog, connection, credential)
                .GetAsyncEnumerator();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new LlmException(new LlmFailure("DeepSeek request aborted by caller", "ABORTED"));
        }

        await using (iterator)
        {
            while (true)
            {
                bool moved;
                StreamChunk? current = null;
                LlmException? failure = null;
                try
                {
                    moved = await iterator.MoveNextAsync().ConfigureAwait(false);
                    if (moved)
                        current = iterator.Current;
                }
                catch (LlmException error)
                {
                    failure = error;
                    moved = false;
                }
                catch (OperationCanceledException error)
                {
                    failure = BuildCancellationFailure(error, watchdog, cancellationToken, connection);
                    moved = false;
                }
                catch (Exception error)
                {
                    failure = new LlmException(new LlmFailure(
                        $"DeepSeek API stream from {connection.BaseUrl} failed: {error.Message}",
                        LlmFailureCodes.Transport), error);
                    moved = false;
                }
                if (failure is not null)
                    throw failure;
                if (!moved)
                    yield break;
                yield return current!;
            }
        }
    }

    private static LlmException BuildCancellationFailure(
        OperationCanceledException error,
        IdleWatchdog watchdog,
        CancellationToken callerToken,
        DeepSeekConnectionOptions connection)
    {
        if (watchdog.TimedOut)
        {
            return new LlmException(new LlmFailure(
                $"DeepSeek stream idle timeout after {connection.StreamIdleTimeoutMs}ms",
                LlmFailureCodes.Timeout), error);
        }
        if (callerToken.IsCancellationRequested)
            return new LlmException(new LlmFailure("DeepSeek request aborted by caller", "ABORTED"), error);
        return new LlmException(new LlmFailure(
            $"DeepSeek API stream from {connection.BaseUrl} failed: {error.Message}",
            LlmFailureCodes.Transport), error);
    }

    private async IAsyncEnumerable<StreamChunk> Request(
        DeepSeekPreparedImages preparedImages,
        IdleWatchdog watchdog,
        DeepSeekConnectionOptions connection,
        LlmCredential credential)
    {
        var requestToken = watchdog.Token;
        Action onActivity = watchdog.Pulse;
        var options = preparedImages.Options;
        var configured = connection.DeclaredModels.FirstOrDefault(entry => entry.Id == options.Model);
        var listed = connection.Listing.Find(options.Model);
        var defaultMaxTokens = listed?.MaxOutputTokens ?? configured?.MaxOutputTokens ?? connection.MaxTokens;
        var inHistory = ResolveSystemPromptUpdate(configured, listed) == SystemPromptUpdateModes.InHistory;
        var toolUpdate = ResolveToolUpdate(configured, listed, options.Model);
        var toolUpdateEnabled = !string.IsNullOrEmpty(toolUpdate) && options.ToolHistory is { IsComplete: true };
        var effectiveOptions = options;
        if (!toolUpdateEnabled)
        {
            var stripped = ToolUpdates.Project(options.Messages, options.Tools, null, options.ToolHistory);
            if (!ReferenceEquals(stripped.Messages, options.Messages) || !ReferenceEquals(stripped.Tools, options.Tools))
                effectiveOptions = options.WithProjection(stripped.Messages, stripped.Tools);
        }

        var messagesUrl = MessagesApi.MessagesUrl(connection.BaseUrl);
        var hostname = Uri.TryCreate(messagesUrl, UriKind.Absolute, out var uri) ? uri.Host : "";
        var extraHeaders = _config.Extensions?.PrepareHeaders(
            new DeepSeekExtensionHeaderRequest(hostname, options.SessionId?.Value, options.Purpose));

        var fileConnection = new ProviderFileConnection(
            connection.BaseUrl,
            FilesApiSpec.Anthropic,
            credential,
            extraHeaders,
            _http,
            connection.ClientIdentity);
        var requestFiles = new ProviderRequestFiles(
            _fileStore,
            fileConnection,
            connection.FilePolicy,
            requestToken);

        var inline = false;
        while (true)
        {
            requestToken.ThrowIfCancellationRequested();
            requestFiles.BeginAttempt();
            Dictionary<string, string>? fileIds = null;
            if (!inline && preparedImages.RetainedRefs.Count > 0)
            {
                var suspendUploadWatchdogs = connection.FilePolicy.UploadTimeoutMs > 0;
                using var outerWatchdogPause = suspendUploadWatchdogs ? StreamWatchdog.SuspendCurrent() : null;
                if (suspendUploadWatchdogs)
                    watchdog.Suspend();
                try
                {
                    fileIds = await requestFiles.ResolveAllAsync(
                        preparedImages.RetainedRefs,
                        attachment => AttachmentResolution.Resolve(effectiveOptions, attachment, cacheResolved: false))
                        .ConfigureAwait(false);
                }
                catch (FileResolutionException error)
                {
                    if (error.InnerException is OperationCanceledException && watchdog.UpstreamCancelled)
                        throw error.InnerException;
                    if (ShouldRetryFilesInsteadOfOffload(error.InnerException, effectiveOptions, connection))
                        throw UnwrapFileResolutionFailure(error.InnerException, connection);
                    inline = true;
                    continue;
                }
                finally
                {
                    if (suspendUploadWatchdogs)
                        watchdog.Resume();
                }
            }
            if (inline && preparedImages.RetainedRefs.Count > 0)
                DeepSeekImages.EnsureInlineBudget(effectiveOptions, connection);

            var body = WireSerialize.SerializeRequest(
                effectiveOptions,
                connection.Defaults,
                defaultMaxTokens,
                inHistory,
                reason => WarnOnce($"replay:{options.Provider}/{options.Model}:{reason}",
                    $"unusable Messages replay state on assistant history for route \"{options.Provider}/{options.Model}\"; sending provider-neutral content ({reason})"),
                fileIds,
                (attachment, fileId, location) => requestFiles.Record(attachment, fileId, location));

            var (payload, acceptAsync) = await PreparePayloadWithExtensionsAsync(
                body, connection.RequestBody, hostname, effectiveOptions, requestToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Post, messagesUrl);
            var identity = connection.ClientIdentity ?? AppIdentity.Default;
            credential.Apply(request);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            request.Headers.TryAddWithoutValidation("anthropic-version", MessagesApi.AnthropicVersion);
            request.Headers.TryAddWithoutValidation("user-agent", identity.UserAgent);
            request.Headers.TryAddWithoutValidation("x-deepseek-harness-user-id", _config.ResolveUserId());
            if (options.SessionId is { } sessionId)
                request.Headers.TryAddWithoutValidation("x-deepseek-harness-session-id", sessionId.Value);
            if (options.Purpose is GeneratePurpose.Compaction)
                request.Headers.TryAddWithoutValidation("x-deepseek-harness-compact", "1");
            if (extraHeaders is not null)
            {
                foreach (var (name, value) in extraHeaders)
                    request.Headers.TryAddWithoutValidation(name, value);
            }
            if (body.HasToolChanges && toolUpdateEnabled)
                AddBetaHeader(request, MessagesApi.ToolChangesBeta);
            if (fileIds is { Count: > 0 })
                AddBetaHeader(request, MessagesApi.FilesBeta);
            var content = new ReadOnlyMemoryContent(payload);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Content = content;

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is not LlmException)
            {
                if (requestToken.IsCancellationRequested)
                    throw;
                throw new LlmException(new LlmFailure(
                    $"DeepSeek API request to {connection.BaseUrl} failed: {error.Message}",
                    LlmFailureCodes.Transport), error);
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var (rawResponse, bodyReadFailed) = await ReadErrorBodyAsync(response.Content, requestToken).ConfigureAwait(false);
                    var (failure, detail) = BuildHttpFailure(response, rawResponse, credential);
                    if (!bodyReadFailed && await requestFiles.TryPrepareStaleRetryAsync((int)response.StatusCode, detail, requestToken).ConfigureAwait(false))
                        continue;

                    var message = requestFiles.FormatImageErrorMessage((int)response.StatusCode, failure.Message, detail);
                    throw new LlmException(
                        failure with { Message = message },
                        new Exception(rawResponse.Length > 0 ? rawResponse : $"DeepSeek HTTP {(int)response.StatusCode}"));
                }

                try
                {
                    await acceptAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    WarnOnce($"unaccepted:{options.Provider}/{options.Model}",
                        $"route \"{options.Provider}/{options.Model}\" request extension acceptance failed: {error.Message}");
                }

                onActivity();
                var stream = await response.Content.ReadAsStreamAsync(requestToken).ConfigureAwait(false);
                await foreach (var chunk in WireTranslate.Translate(
                    SseParser.Parse(stream, onActivity, requestToken),
                    options.Model,
                    requestToken).ConfigureAwait(false))
                {
                    yield return chunk;
                }
                yield break;
            }
        }
    }

    private static void AddBetaHeader(HttpRequestMessage request, string beta)
    {
        if (request.Headers.TryGetValues("anthropic-beta", out var existing))
        {
            var values = existing
                .SelectMany(item => item.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToList();
            if (!values.Contains(beta, StringComparer.Ordinal))
                values.Add(beta);
            request.Headers.Remove("anthropic-beta");
            request.Headers.TryAddWithoutValidation("anthropic-beta", string.Join(',', values));
            return;
        }
        request.Headers.TryAddWithoutValidation("anthropic-beta", beta);
    }

    private async Task<(ReadOnlyMemory<byte> Payload, Func<Task> AcceptAsync)> PreparePayloadWithExtensionsAsync(
        WireRequest body,
        JsonObject? requestBody,
        string hostname,
        GenerateOptions options,
        CancellationToken cancellationToken)
    {
        var extensions = _config.Extensions;
        var hasExtensions = extensions is not null && extensions.HasFieldProviders;
        if (!hasExtensions && requestBody is not { Count: > 0 })
            return (SerializeBaseRequestUtf8(body), () => Task.CompletedTask);

        var baseJson = JsonSerializer.SerializeToNode(body, DeepSeekWireJsonContext.Default.WireRequest)!.AsObject();
        RequestBodyOverrides.Merge(baseJson, requestBody);
        if (!hasExtensions)
            return (WriteJsonObjectUtf8(baseJson), () => Task.CompletedTask);
        DeepSeekPreparedExtensions prepared;
        try
        {
            prepared = await extensions!.PrepareAsync(new DeepSeekExtensionFieldRequest(
                hostname, options.SessionId?.Value, options.Purpose, baseJson, cancellationToken)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new LlmException(new LlmFailure(
                $"DeepSeek request extension preparation failed: {LlmFailureClassifiers.ErrorChain(error)}",
                "REQUEST_EXTENSION"), error);
        }

        if (prepared.Fields.Count == 0)
            return (WriteJsonObjectUtf8(baseJson), prepared.AcceptAsync);

        foreach (var field in prepared.Fields.Keys)
        {
            if (baseJson.ContainsKey(field))
            {
                throw new LlmException(new LlmFailure(
                    $"DeepSeek request extension field {JsonSerializer.Serialize(field)} collides with the base request",
                    "REQUEST_EXTENSION"));
            }
        }

        try
        {
            return (WriteMergedRequestUtf8(baseJson, prepared.Fields), prepared.AcceptAsync);
        }
        catch (Exception error)
        {
            WarnOnce($"omitted:{options.Provider}/{options.Model}",
                $"sending route \"{options.Provider}/{options.Model}\" without request extension fields {string.Join(", ", prepared.Fields.Keys)} because they failed to serialize: {error.Message}");
            return (WriteJsonObjectUtf8(baseJson), () => Task.CompletedTask);
        }
    }

    private static byte[] SerializeBaseRequestUtf8(WireRequest body)
        => JsonSerializer.SerializeToUtf8Bytes(body, DeepSeekWireJsonContext.Default.WireRequest);

    private static ReadOnlyMemory<byte> WriteJsonObjectUtf8(JsonObject obj)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            obj.WriteTo(writer);
        return buffer.WrittenMemory;
    }

    private static ReadOnlyMemory<byte> WriteMergedRequestUtf8(
        JsonObject baseJson,
        IReadOnlyDictionary<string, DeepSeekExtensionContribution> fields)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, node) in baseJson)
            {
                writer.WritePropertyName(key);
                if (node is null)
                    writer.WriteNullValue();
                else
                    node.WriteTo(writer);
            }
            foreach (var (field, contribution) in fields)
            {
                writer.WritePropertyName(field);
                contribution.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return buffer.WrittenMemory;
    }

    private (LlmFailure Failure, string Detail) BuildHttpFailure(HttpResponseMessage response, string rawResponse, LlmCredential credential)
    {
        var status = (int)response.StatusCode;
        var (failure, detail) = WireTranslate.BuildErrorWithDetail(rawResponse, status, response.Headers);
        if (status is 401 or 403 && credential.Scheme == LlmCredentialScheme.DshAuthToken)
        {
            _config.RejectCredential?.Invoke(credential);
            failure = failure with
            {
                Message = $"{failure.Message}（DeepSeek 账号登录态已失效，请重新登录）",
                Code = LlmFailureCodes.AccountTokenInvalid,
            };
        }
        return (failure, detail);
    }

    private static async Task<(string Body, bool BodyReadFailed)> ReadErrorBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            return (await content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false), false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            return ("", true);
        }
    }

    private static bool ShouldRetryFilesInsteadOfOffload(
        Exception? inner,
        GenerateOptions options,
        DeepSeekConnectionOptions connection)
    {
        if (inner is LlmException { Failure.Code: LlmFailureCodes.InvalidRequest or LlmFailureCodes.Quota })
            return true;
        if (DeepSeekImages.FitsInlineBudget(options, connection))
            return false;
        // Over-inline-budget requests must surface failures instead of triggering permanent offload unless the endpoint lacks Files API (404/405/501).
        return inner is not ProviderFilesException { Failure.Code: LlmFailureCodes.FilesApi, Failure.Status: 404 or 405 or 501 };
    }

    private static LlmException UnwrapFileResolutionFailure(Exception? inner, DeepSeekConnectionOptions connection)
        => inner switch
        {
            LlmException llm => llm,
            OperationCanceledException canceled => new LlmException(
                new LlmFailure($"Files API upload timed out after {connection.FilePolicy.UploadTimeoutMs}ms.", LlmFailureCodes.Timeout),
                canceled),
            IOException io => new LlmException(
                new LlmFailure($"Files API upload index I/O failed: {io.Message}", LlmFailureCodes.Transport),
                io),
            _ => new LlmException(
                new LlmFailure($"Files API upload failed: {inner?.Message ?? "unknown error"}", LlmFailureCodes.FilesApi),
                inner),
        };

    private void WarnOnce(string key, string message)
    {
        lock (_warnGate)
        {
            if (!_warnedMessages.Add(key))
                return;
        }
        _config.LogWarning?.Invoke(message);
    }

    private sealed class IdleWatchdog : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly CancellationToken _upstream;
        private readonly CancellationTokenSource _source;
        private readonly Timer _timer;
        private readonly long _timeoutMs;
        private bool _suspended;
        private bool _disposed;

        public IdleWatchdog(CancellationToken upstream, long timeoutMs)
        {
            _upstream = upstream;
            _source = CancellationTokenSource.CreateLinkedTokenSource(upstream);
            _timeoutMs = timeoutMs;
            _timer = new Timer(_ =>
            {
                lock (_gate)
                {
                    if (_disposed || _suspended)
                        return;
                    TimedOut = true;
                    _source.Cancel();
                }
            }, null, timeoutMs, Timeout.Infinite);
        }

        public CancellationToken Token => _source.Token;

        public bool UpstreamCancelled => _upstream.IsCancellationRequested;

        public bool TimedOut { get; private set; }

        public void Suspend()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _suspended = true;
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        public void Resume()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _suspended = false;
                _timer.Change(_timeoutMs, Timeout.Infinite);
            }
        }

        public void Pulse()
        {
            lock (_gate)
            {
                if (!_disposed && !_suspended)
                    _timer.Change(_timeoutMs, Timeout.Infinite);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _timer.Dispose();
                _source.Dispose();
            }
        }
    }
}

public static class DeepSeekJson
{
    public static readonly JsonSerializerOptions Options = DeepSeekWireJsonContext.Default.Options;
}
