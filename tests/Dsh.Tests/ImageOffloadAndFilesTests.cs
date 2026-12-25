using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Compaction;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;
using Dsh.Persistence;
using Dsh.Persistence.Database;
using Dsh.Runtime;
using Message = Dsh.Llm.Message;

namespace Dsh.Tests;

public sealed class ImageOffloadAndFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"dsh-img-offload-{Guid.NewGuid():N}");

    public ImageOffloadAndFilesTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static ImageAttachmentRef FakeImageRef(string seed, long bytes, int width = 100, int height = 100, string? name = null)
        => new(new string(seed[0], 64), "image/png", bytes, width, height, name);

    [Fact]
    public void AttachmentStore_AllowsImagesUpTo32MiB_AndRejectsLarger()
    {
        Assert.Equal(32 * 1024 * 1024, ImageAttachments.MaxBytes);

        var ctx = new Context();
        var store = new FileAttachmentStore(ctx, Path.Combine(_root, "attachments"));
        var over5MiB = AttachmentTests.PngBytes(6 * 1024 * 1024);
        var stored = store.Put(over5MiB, "image/png", 800, 600, "large.png");
        Assert.Equal(over5MiB.Length, stored.Bytes);
        Assert.True(File.Exists(store.TryResolveReadPath(stored.AttachmentId)));

        var over32MiB = AttachmentTests.PngBytes(32 * 1024 * 1024 + 1);
        Assert.Throws<ArgumentException>(() => store.Put(over32MiB, "image/png", 800, 600, "huge.png"));
        var over32Ex = Assert.Throws<LlmException>(() => ImageAttachments.EnsureWithinRequestLimit(over32MiB.Length, "huge.png"));
        Assert.Equal(LlmFailureCodes.InvalidRequest, over32Ex.Failure.Code);
    }

    [Fact]
    public void ImageBlock_JsonRoundTripsOffloadedFlagCleanly()
    {
        var reference = FakeImageRef("a", 512, 64, 32, "chart.png");
        ContentBlock retained = new ImageBlock(reference);
        ContentBlock offloaded = new ImageBlock(reference, Offloaded: true);

        var retainedJson = DshJson.Serialize(retained);
        var offloadedJson = DshJson.Serialize(offloaded);

        Assert.DoesNotContain("\"offloaded\"", retainedJson, StringComparison.Ordinal);
        Assert.Contains("\"offloaded\":true", offloadedJson, StringComparison.Ordinal);

        var restoredRetained = Assert.IsType<ImageBlock>(DshJson.Deserialize<ContentBlock>(retainedJson));
        var restoredOffloaded = Assert.IsType<ImageBlock>(DshJson.Deserialize<ContentBlock>(offloadedJson));
        Assert.False(restoredRetained.Offloaded);
        Assert.True(restoredOffloaded.Offloaded);
    }

    [Fact]
    public void OffloadedImages_ProjectsOnlyOffloadedOccurrencesAcrossMessagesAndToolResults()
    {
        var first = FakeImageRef("a", 1024, 10, 20, "first.png");
        var second = FakeImageRef("b", 2048, 30, 40, "second.png");
        var nested = FakeImageRef("c", 4096, 50, 60, "nested.png");
        var callId = ToolCallId.Create("call_1");

        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "deepseek-v4",
            Messages =
            [
                MessageFactory.CreateUserMessage([new ImageBlock(first, Offloaded: true), new ImageBlock(second)]),
                MessageFactory.CreateToolResultMessage(callId, [new ImageBlock(nested, Offloaded: true)], false),
            ],
        };

        var withoutOffload = options.WithMessages([MessageFactory.CreateUserMessage([new ImageBlock(second)])]);
        Assert.Same(withoutOffload, OffloadedImages.Project(withoutOffload));

        var projected = OffloadedImages.Project(options, r => r.AttachmentId == first.AttachmentId ? "/ro/first.png" : null);

        var userTexts = projected.Messages[0].Content.OfType<TextBlock>().ToList();
        Assert.Single(userTexts);
        Assert.Contains("image omitted to fit request image limits", userTexts[0].Text, StringComparison.Ordinal);
        Assert.Contains("/ro/first.png", userTexts[0].Text, StringComparison.Ordinal);
        Assert.Single(projected.Messages[0].Content.OfType<ImageBlock>());
        Assert.Equal(second.AttachmentId, projected.Messages[0].Content.OfType<ImageBlock>().Single().Attachment.AttachmentId);

        var toolResult = Assert.Single(projected.Messages[1].Content.OfType<ToolResultBlock>());
        var toolText = Assert.IsType<TextBlock>(Assert.Single(toolResult.Content));
        Assert.Contains("Ask the user to attach it again", toolText.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequestImageBudgets_MatchesDeterministicByteCountAndQuantumMath()
    {
        const long miB = 1024L * 1024;
        var refs = Enumerable.Range(0, 129)
            .Select(i => new ImageAttachmentRef($"{i:D64}", "image/png", miB, 10, 10))
            .ToList();

        var messages = new List<Message>
        {
            MessageFactory.CreateUserMessage([.. refs.Select(r => (ContentBlock)new ImageBlock(r))]),
        };

        var budget = new ImageRequestBudget(
            ImageBudgetRepresentation.Raw,
            MaxBytes: 128 * miB,
            MaxImages: 600,
            ByteQuantum: 64 * miB,
            CountQuantum: 20);
        var failure = RequestImageBudgets.CheckBudget(messages, budget, r => r.Bytes, "raw overflow");

        Assert.NotNull(failure);
        Assert.Equal(LlmFailureCodes.ImageOffloadRequired, failure!.Code);
        Assert.Equal(64, failure.OffloadImages);

        var twoLarge = MessageFactory.CreateUserMessage(
        [
            new ImageBlock(FakeImageRef("a", 64 * miB)),
            new ImageBlock(FakeImageRef("b", 64 * miB)),
            new ImageBlock(FakeImageRef("c", miB)),
        ]);
        var exactQuantumOverflow = RequestImageBudgets.CheckBudget([twoLarge], budget, r => r.Bytes, "raw overflow");
        Assert.Equal(1, exactQuantumOverflow?.OffloadImages);

        var base64Budget = new ImageRequestBudget(ImageBudgetRepresentation.Base64, MaxBytes: 8);
        var smallMessages = new List<Message>
        {
            MessageFactory.CreateUserMessage(
            [
                new ImageBlock(FakeImageRef("1", 3)),
                new ImageBlock(FakeImageRef("2", 3)),
                new ImageBlock(FakeImageRef("3", 3)),
            ]),
        };
        Assert.Equal(1, RequestImageBudgets.RequiredOffloadCount(smallMessages, base64Budget, r => r.Bytes));
    }

    [Fact]
    public async Task ProviderFilesClient_SupportsAnthropicAndOpenAiSpecsAndRefusesRedirects()
    {
        var seenRequests = new List<(string Method, string Url, bool HasAnthropicVersion, string? Beta, string Body)>();
        var handler = new StubHttpHandler(async (request, ct) =>
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var hasVersion = request.Headers.Contains("anthropic-version");
            var beta = request.Headers.TryGetValues("anthropic-beta", out var betas) ? string.Join(',', betas) : null;
            var url = request.RequestUri!.ToString();
            seenRequests.Add((request.Method.Method, url, hasVersion, beta, body));

            if (url.Contains("redirect", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.Redirect);

            var isAnthropic = url.Contains("/anthropic/", StringComparison.Ordinal);
            if (request.Method == HttpMethod.Post && url.EndsWith("/files", StringComparison.Ordinal))
            {
                var json = isAnthropic
                    ? """{"id":"file_ant_1","type":"file","mime_type":"image/png","size_bytes":16,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-img.png"}"""
                    : """{"id":"file_oai_1","object":"file","bytes":16,"created_at":1767225600,"filename":"dsh-img.png"}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Get && url.Contains("/files?", StringComparison.Ordinal))
            {
                var json = isAnthropic
                    ? """{"data":[{"id":"file_ant_1","type":"file","mime_type":"image/png","size_bytes":16,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-img.png"}],"first_id":"file_ant_1","last_id":"file_ant_1","has_more":false}"""
                    : """{"object":"list","data":[{"id":"file_oai_1","object":"file","bytes":16,"created_at":1767225600,"filename":"dsh-img.png"}],"has_more":false}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Get)
            {
                var json = isAnthropic
                    ? """{"id":"file_ant_1","type":"file","mime_type":"image/png","size_bytes":16,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-img.png"}"""
                    : """{"id":"file_oai_1","object":"file","bytes":16,"created_at":1767225600,"filename":"dsh-img.png"}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            if (request.Method == HttpMethod.Delete)
            {
                var json = isAnthropic
                    ? """{"id":"file_ant_1","type":"file_deleted"}"""
                    : """{"id":"file_oai_1","object":"file","deleted":true}""";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var credential = new LlmCredential("test-key", LlmCredentialScheme.ApiKey);
        var png = AttachmentTests.PngBytes(16);

        using var antClient = new ProviderFilesClient(new ProviderFilesClientOptions(
            "https://example.invalid/anthropic", FilesApiSpec.Anthropic, credential, HttpClient: http));
        var antUploaded = await antClient.UploadAsync(png, "image/png", "dsh-img.png", 7200, TestContext.Current.CancellationToken);
        Assert.Equal("file_ant_1", antUploaded.Id);
        Assert.Equal(antUploaded.CreatedAtSeconds + 7200, antUploaded.ExpiresAtSeconds);
        var antListed = await antClient.ListAsync(after: "c0", limit: 10, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(antListed.Data);
        await antClient.DeleteAsync("file_ant_1", TestContext.Current.CancellationToken);

        Assert.True(seenRequests[0].HasAnthropicVersion);
        Assert.Equal(ProviderFilesClient.AnthropicFilesBeta, seenRequests[0].Beta);
        Assert.Contains("expires_after[seconds]", seenRequests[0].Body, StringComparison.Ordinal);
        Assert.Contains("after_id=c0", seenRequests[1].Url, StringComparison.Ordinal);

        using var oaiClient = new ProviderFilesClient(new ProviderFilesClientOptions(
            "https://example.invalid/openai/v1", FilesApiSpec.OpenAi, new LlmCredential("oai-key", LlmCredentialScheme.Bearer), HttpClient: http));
        var oaiUploaded = await oaiClient.UploadAsync(png, "image/png", "dsh-img.png", 3600, TestContext.Current.CancellationToken);
        Assert.Equal("file_oai_1", oaiUploaded.Id);
        var oaiListed = await oaiClient.ListAsync(after: "c1", limit: 5, order: "asc", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(oaiListed.Data);
        await oaiClient.DeleteAsync("file_oai_1", TestContext.Current.CancellationToken);

        Assert.False(seenRequests[3].HasAnthropicVersion);
        Assert.Contains("user_data", seenRequests[3].Body, StringComparison.Ordinal);
        Assert.Contains("after=c1", seenRequests[4].Url, StringComparison.Ordinal);
        Assert.Contains("order=asc", seenRequests[4].Url, StringComparison.Ordinal);
        Assert.Contains("purpose=user_data", seenRequests[4].Url, StringComparison.Ordinal);

        using var redirectClient = new ProviderFilesClient(new ProviderFilesClientOptions(
            "https://redirect.invalid", FilesApiSpec.OpenAi, credential, HttpClient: http));
        var redirectError = await Assert.ThrowsAsync<LlmException>(() =>
            redirectClient.ListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(LlmFailureCodes.Transport, redirectError.Failure.Code);
    }

    [Fact]
    public async Task ProviderFileStore_ReusesV3Index_ReclaimsOwnedQuota_AndAppliesTimeoutBackoff()
    {
        var indexPath = Path.Combine(_root, "llm-deepseek", "files-v3.json");
        var nowMs = 1_767_225_600_000L;
        var uploadCount = 0;
        var quotaTriggered = false;
        var deletedIds = new List<string>();
        var hangUpload = false;

        var handler = new StubHttpHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/files", StringComparison.Ordinal))
            {
                if (hangUpload)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), ct);
                }
                if (!quotaTriggered && uploadCount == 0)
                {
                    quotaTriggered = true;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"storage quota exceeded"}}""", Encoding.UTF8, "application/json"),
                    };
                }
                uploadCount += 1;
                var id = $"file_{uploadCount}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"id":"{{id}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-test.png"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/files", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":[{"id":"old_other","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2025-12-01T00:00:00Z","filename":"user-upload.png"},{"id":"old_dsh","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2025-12-02T00:00:00Z","filename":"dsh-stale.png"}],"first_id":"old_other","last_id":"old_dsh","has_more":false}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (request.Method == HttpMethod.Delete)
            {
                var id = path.Split('/')[^1];
                deletedIds.Add(id);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"{{id}}","type":"file_deleted"}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var connection = new ProviderFileConnection("https://api.example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k1", LlmCredentialScheme.ApiKey), HttpClient: http);
        var policy = new ProviderFilePolicy(UploadTimeoutMs: 5_000, UploadRetryDelayMs: 5);
        var bytes = AttachmentTests.PngBytes(32);
        var att1 = FakeImageRef("a", 32, 10, 10, "a.png");

        // Non-quota 500/401 messages mentioning "storage" must never trigger quota deletion.
        Assert.False(new ProviderFilesException("server", 500, "storage service unavailable").IsQuotaError);
        Assert.False(new ProviderFilesException("auth", 401, "storage denied").IsQuotaError);
        Assert.True(new ProviderFilesException("quota", 400, "storage quota exceeded").IsQuotaError);

        // 1. Upload hits quota error -> reclaims only dsh-* owned remote file -> retries & persists to v3 index
        var store1 = new ProviderFileStore(ProviderUploadIndex.ForFile(indexPath), () => nowMs);
        var first = await store1.EnsureUploadedAsync(att1, bytes, connection, policy, TestContext.Current.CancellationToken);
        Assert.Equal("file_1", first.FileId);
        Assert.Equal(["old_dsh"], deletedIds);
        Assert.Contains("\"formatVersion\": 3", File.ReadAllText(indexPath), StringComparison.Ordinal);

        // 2. Fresh store instance reuses persisted index entry
        var store2 = new ProviderFileStore(ProviderUploadIndex.ForFile(indexPath), () => nowMs);
        var second = await store2.EnsureUploadedAsync(att1, bytes, connection, policy, TestContext.Current.CancellationToken);
        Assert.Equal("file_1", second.FileId);
        Assert.Equal(1, uploadCount);

        // 3. Different credential scopes do not share file IDs
        var connOtherKey = connection with { Credential = new LlmCredential("k2", LlmCredentialScheme.ApiKey) };
        var third = await store2.EnsureUploadedAsync(att1, bytes, connOtherKey, policy, TestContext.Current.CancellationToken);
        Assert.Equal("file_2", third.FileId);

        // 4. Timeout backoff: timeout sets 1 skip; skipped attempt fails with FILES_API_SKIPPED; probe clears backoff
        hangUpload = true;
        var timeoutPolicy = policy with { UploadTimeoutMs = 150 };
        var att2 = FakeImageRef("b", 32, 10, 10, "b.png");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store2.EnsureUploadedAsync(att2, bytes, connection, timeoutPolicy, TestContext.Current.CancellationToken));

        var skipped = await Assert.ThrowsAsync<LlmException>(() =>
            store2.EnsureUploadedAsync(att2, bytes, connection, timeoutPolicy, TestContext.Current.CancellationToken));
        Assert.Equal(LlmFailureCodes.FilesApiSkipped, skipped.Failure.Code);

        hangUpload = false;
        var recovered = await store2.EnsureUploadedAsync(att2, bytes, connection, policy, TestContext.Current.CancellationToken);
        Assert.Equal("file_3", recovered.FileId);

        // 5. Concurrent waiters on the same inflight key share one upload without NRE or CTS disposal races
        var attConcurrent = FakeImageRef("c", 32, 10, 10, "c.png");
        var parallelTasks = Enumerable.Range(0, 6)
            .Select(_ => store2.EnsureUploadedAsync(attConcurrent, bytes, connection, policy, TestContext.Current.CancellationToken))
            .ToArray();
        var parallelResults = await Task.WhenAll(parallelTasks);
        Assert.All(parallelResults, item => Assert.Equal("file_4", item.FileId));

        // 6. Quota reclamation removes deleted file IDs from the persisted local index across scopes
        var scope1 = ProviderUploadIndex.ComputeScope(Endpoint.VersionedRoot(connection.BaseUrl), connection.Credential);
        var staleVariant = ProviderUploadIndex.ComputeVariantId(connection.Spec, FakeImageRef("d", 32, 10, 10, "old.png"));
        var seededOld = new ProviderUploadRecord(
            scope1,
            ProviderUploadIndex.NormalizeAttachmentDigest(new string('d', 64)),
            staleVariant,
            "old_dsh",
            32,
            nowMs,
            nowMs + 100_000_000L);
        Assert.True((await ProviderUploadIndex.ForFile(indexPath).CommitAsync(seededOld, nowMs, 1_000L, TestContext.Current.CancellationToken)).Accepted);
        Assert.Contains("old_dsh", File.ReadAllText(indexPath), StringComparison.Ordinal);

        var deleted = await store2.ReclaimOldestOwnedAsync(connection, policy, 10, TestContext.Current.CancellationToken);
        Assert.True(deleted > 0);
        Assert.DoesNotContain("old_dsh", File.ReadAllText(indexPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeepSeekAdapter_UploadsFiles_RecoversStaleFileIdOnce_AndFallsBackInline()
    {
        var bytes = AttachmentTests.PngBytes(32);
        var att = FakeImageRef("a", 32, 20, 20, "img.png");
        var uploadCalls = 0;
        var messagesRequests = new List<(string? Beta, string Body)>();
        var staleOnce = true;

        var handler = new StubHttpHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (path.EndsWith("/files", StringComparison.Ordinal))
            {
                uploadCalls += 1;
                var id = $"file_{uploadCalls}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"id":"{{id}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-img.png"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            if (path.EndsWith("/messages", StringComparison.Ordinal))
            {
                var beta = request.Headers.TryGetValues("anthropic-beta", out var b) ? string.Join(',', b) : null;
                messagesRequests.Add((beta, body));
                if (staleOnce)
                {
                    staleOnce = false;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"file_id file_1 not found or expired"}}""", Encoding.UTF8, "application/json"),
                    };
                }
                return AttachmentTests.OkSseResponse();
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var indexPath = Path.Combine(_root, "stale-files-v3.json");
        var fileStore = new ProviderFileStore(ProviderUploadIndex.ForFile(indexPath));
        var adapter = CreateTestAdapter(handler, fileStore: fileStore);
        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
            Attachments = new Dictionary<string, byte[]> { [att.AttachmentId] = bytes },
        };

        await foreach (var _ in adapter.Stream(options, TestContext.Current.CancellationToken))
        {
        }

        Assert.Equal(2, uploadCalls);
        Assert.Equal(2, messagesRequests.Count);
        Assert.Contains(MessagesApi.FilesBeta, messagesRequests[0].Beta, StringComparison.Ordinal);
        Assert.Contains("\"file_id\":\"file_1\"", messagesRequests[0].Body, StringComparison.Ordinal);
        Assert.Contains("\"file_id\":\"file_2\"", messagesRequests[1].Body, StringComparison.Ordinal);

        // When /files returns HTTP 500, falls back to inline base64 within 20 MiB budget
        var fallbackHandler = new StubHttpHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"error":{"type":"api_error","message":"files service down"}}""", Encoding.UTF8, "application/json"),
                };
            }
            var body = await request.Content!.ReadAsStringAsync(ct);
            messagesRequests.Add((request.Headers.TryGetValues("anthropic-beta", out var b) ? string.Join(',', b) : null, body));
            return AttachmentTests.OkSseResponse();
        });
        var fallbackAdapter = CreateTestAdapter(fallbackHandler);
        await foreach (var _ in fallbackAdapter.Stream(options, TestContext.Current.CancellationToken))
        {
        }
        Assert.Contains("\"base64\"", messagesRequests[^1].Body, StringComparison.Ordinal);
        Assert.DoesNotContain(MessagesApi.FilesBeta, messagesRequests[^1].Beta ?? "", StringComparison.Ordinal);

        // Large image over inline budget hitting /files timeout surfaces TIMEOUT instead of forcing permanent offload
        var timeoutHandler = new StubHttpHandler(async (request, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return AttachmentTests.OkSseResponse();
        });
        var timeoutBudget = new DeepSeekImageBudgetOptions(
            MaxRequestFilesBytes: 1024,
            MaxInlineRequestImageBytes: 20,
            ImageOffloadByteQuantum: 1,
            InlineImageOffloadByteQuantum: 1,
            ImageOffloadCountQuantum: 1);
        var largeTimeoutAdapter = CreateTestAdapter(timeoutHandler, timeoutBudget, uploadTimeoutMs: 80);
        var timeoutEx = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in largeTimeoutAdapter.Stream(options, TestContext.Current.CancellationToken))
            {
            }
        });
        Assert.Equal(LlmFailureCodes.Timeout, timeoutEx.Failure.Code);
    }

    [Fact]
    public async Task CompactionImageOffload_RecoversAgentRequestsThroughDurableImageOffload()
    {
        var attStoreDir = Path.Combine(_root, "attachments");
        var dbPath = Path.Combine(_root, "sessions.db");
        var ctx = new Context();
        var sessions = new SessionStore(ctx);
        var store = new FileAttachmentStore(ctx, attStoreDir);
        _ = new SessionProjectionRegistry(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        _ = new ToolRuntime(ctx);
        var agents = new AgentRegistry(ctx);
        using var persistence = new DatabaseSessionPersistence(dbPath);
        _ = new AgentLoop(ctx, new AgentLoopConfig(), _ => persistence);
        var llm = new LlmRuntime(ctx);
        using var meter = new TokenMeter(ctx);
        using var offloadService = new CompactionImageOffload(ctx);
        using var compaction = new BasicCompactionEngine(ctx, new BasicCompactionConfig { Auto = false });

        var smallBudget = new DeepSeekImageBudgetOptions(
            MaxRequestFilesBytes: 40,
            MaxInlineRequestImageBytes: 40,
            MaxImagesPerRequest: 600,
            ImageOffloadByteQuantum: 1,
            InlineImageOffloadByteQuantum: 1,
            ImageOffloadCountQuantum: 1);

        var capturedBodies = new List<string>();
        var handler = new StubHttpHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }
            var body = await request.Content!.ReadAsStringAsync(ct);
            capturedBodies.Add(body);
            return AttachmentTests.OkSseResponse();
        });

        using var reg = llm.RegisterAdapter(["deepseek"], CreateTestAdapter(handler, smallBudget));
        var sessionId = SessionId.Create("offload-agent-test");
        var handle = await agents.Create(
            new CreateAgentOptions(sessionId, null, new AgentOptions("deepseek", "vision")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        var session = agent.Session;

        var img1 = store.Put(AttachmentTests.PngBytes(30), "image/png", 10, 10, "first.png");
        var img2 = store.Put(AttachmentTests.PngBytes(30), "image/png", 10, 10, "second.png");

        // Agent loop executes -> first attempt throws IMAGE_OFFLOAD_REQUIRED (60 > 40 -> offload 1) ->
        // CompactionImageOffload records image/offload target [0] -> AgentLoopAgent retries cleanly with 1 retained + 1 placeholder!
        agent.Followup(MessageFactory.CreateUserMessage([new ImageBlock(img1), new ImageBlock(img2), new TextBlock("describe remaining")]));
        await agent.WhenIdle();

        Assert.Single(capturedBodies);
        Assert.Contains("image omitted to fit request image limits", capturedBodies[0], StringComparison.Ordinal);
        Assert.Contains("first.png", capturedBodies[0], StringComparison.Ordinal);
        Assert.Contains("\"base64\"", capturedBodies[0], StringComparison.Ordinal);
        Assert.Contains(session.ResidentEvents(), ev => ev.Type == SessionEventTypes.ImageOffload);

        // Save fold snapshot & restore via SQLite to verify image/offload persistence across restart
        session.FoldToEnd();
        var persistHandle = persistence.Create(session.Header);
        persistHandle.Append(session.SnapshotEvents());
        persistHandle.Flush();
        persistHandle.Close();
        persistence.SaveSurfaceFold(session.Id, session.FoldSnapshot()!);
        var loadedFold = persistence.TryLoadSurfaceFold(session.Id);
        Assert.NotNull(loadedFold?.OffloadedImages);
        Assert.Single(loadedFold!.OffloadedImages!);
    }

    [Fact]
    public void Session_RebaseUnsaved_ShiftsImageOffloadTargetSeqs_AndSanitizesCorruptFoldMeta()
    {
        var dbPath = Path.Combine(_root, "rebase.db");
        var manual = new DatabaseWriteBatch(int.MaxValue, int.MaxValue, TimeSpan.FromHours(1));
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create("offload-rebase-test"),
            CreatedAt = 1_700_000_000_000,
            Cwd = _root,
            IsSeeded = false,
        };
        using var persistence = new DatabaseSessionPersistence(dbPath, writeBatch: manual);
        using var handle = persistence.Create(header);
        var session = Session.Create(header.Id, header: header);
        handle.TailSource = from => [.. session.SnapshotEvents(from)];
        handle.RebaseSource = session.RebaseUnsaved;
        session.AttachSequencer(handle.Sequencer);

        handle.Append(
        [
            session.Append(new TurnStartPayload(1)),
            session.Append(new StepStartPayload(1, 1)),
        ]);
        handle.Flush();

        var img = FakeImageRef("r", 32, 10, 10, "rebase.png");
        var bufferedUser = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var bufferedOffload = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(bufferedUser.Seq, [0])]));
        handle.Append([bufferedUser, bufferedOffload]);
        Assert.Equal(2L, bufferedUser.Seq);
        Assert.Equal(3L, bufferedOffload.Seq);

        using (var rival = new DatabaseSessionPersistence(dbPath, writeBatch: manual))
        using (var rivalHandle = rival.Open(header.Id, SessionAccess.Write))
        {
            rivalHandle.Append([new SessionEvent
            {
                Type = SessionEventTypes.UserMessage,
                Seq = 2,
                Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Data = new UserMessagePayload(MessageFactory.CreateUserText("rival")),
                SurfaceOp = new SurfaceOp.Append(),
            }]);
            rivalHandle.Flush();
        }

        handle.Flush();
        using var reader = persistence.Open(header.Id, SessionAccess.Read);
        var stored = reader.Read().ToList();
        var persistedOffload = Assert.IsType<ImageOffloadPayload>(stored[4].Data);
        var shiftedTarget = Assert.Single(persistedOffload.Targets);
        Assert.Equal(3L, shiftedTarget.Seq);
        Assert.Equal([0], shiftedTarget.ImageIndexes);
        var derived = session.DeriveEventMessage(stored[3]);
        Assert.NotNull(derived);
        var block = Assert.IsType<ImageBlock>(Assert.Single(derived!.Content));
        Assert.True(block.Offloaded);

        // Save corrupt fold snapshot via SQLite and restore through Session.FromWindow so real persistence/adoption/sanitization execute end-to-end.
        handle.Dispose();
        reader.Dispose();
        var corruptSnapshot = new SurfaceFoldSnapshot(
            [0, 3],
            LogLength: 5,
            TotalEvents: 5,
            ReplaceGeneration: 2,
            OffloadedImages:
            [
                new ImageOffloadTarget(-1, [0], SourceSeq: 4),
                new ImageOffloadTarget(0, [0], SourceSeq: 4),
                new ImageOffloadTarget(3, null!, SourceSeq: 4),
                new ImageOffloadTarget(3, [0, -2, 0, 5], SourceSeq: 4),
            ],
            OffloadTracked: true);
        persistence.SaveSurfaceFold(header.Id, corruptSnapshot);
        var loadedCorruptFold = persistence.TryLoadSurfaceFold(header.Id)!;
        var window = persistence.TryOpenWindow(header.Id)!.Value;
        var restored = Session.FromWindow(header.Id, window, header, 0, loadedCorruptFold);
        var derivedRestored = restored.DeriveEventMessage(restored.EventAt(3)!);
        Assert.NotNull(derivedRestored);
        Assert.True(Assert.IsType<ImageBlock>(Assert.Single(derivedRestored!.Content)).Offloaded);
        Assert.Equal([0], restored.SurfaceManager.OffloadedIndexesFor(3));
        Assert.Null(restored.SurfaceManager.OffloadedIndexesFor(0));
        Assert.Null(restored.SurfaceManager.OffloadedIndexesFor(99));
        Assert.NotEmpty(restored.SurfaceManager.Damage);
    }

    [Fact]
    public async Task Session_Revert_UndoesImageOffloadFromRevertedRange_OnFullAndWindowedRestore()
    {
        var dbPath = Path.Combine(_root, "revert-offload.db");
        using var persistence = new DatabaseSessionPersistence(dbPath);
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create("revert-offload-session"),
            CreatedAt = 1_700_000_000_000,
            Cwd = _root,
            IsSeeded = false,
        };
        var session = Session.Create(header.Id, header: header);
        var img = FakeImageRef("r", 64, 20, 20, "kept.png");
        session.Append(new TurnStartPayload(1));
        var userEvent = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img), new TextBlock("q")])), new SurfaceOp.Append());
        session.Append(new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new TextBlock("a")], "deepseek", "vision")), new SurfaceOp.Append());
        var turnEnd = session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var offloadEvent = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(userEvent.Seq, [0])]));

        // Before revert: seq 1 image is offloaded.
        var offloadedMsg = Assert.IsType<UserMessage>(session.DeriveEventMessage(session.EventAt(userEvent.Seq)!));
        Assert.True(Assert.IsType<ImageBlock>(offloadedMsg.Content[0]).Offloaded);

        // ClipTo must also drop offloads whose source event seq is past durableEvents.
        var fullFold = session.FoldSnapshot()!;
        var clipped = fullFold.ClipTo(offloadEvent.Seq)!;
        Assert.Null(clipped.OffloadedImages);

        // Reverting directly to offloadEvent.Seq (with no shadowed surface nodes -> surfaceOp null) must undo the offload on earlier userEvent.
        var directRevert = session.Revert(offloadEvent.Seq, "undo offload");
        Assert.NotNull(directRevert);
        Assert.Null(directRevert!.SurfaceOp);
        var restoredDirect = Assert.IsType<UserMessage>(session.DeriveEventMessage(session.EventAt(userEvent.Seq)!));
        Assert.False(Assert.IsType<ImageBlock>(restoredDirect.Content[0]).Offloaded);

        // Re-apply offload after turnEnd, then revert back to turnEnd.Seq so both surface nodes and offload are reverted.
        var secondOffload = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(userEvent.Seq, [0])]));
        session.Append(new UserMessagePayload(MessageFactory.CreateUserText("after")), new SurfaceOp.Append());
        Assert.True(Assert.IsType<ImageBlock>(session.DeriveEventMessage(session.EventAt(userEvent.Seq)!)!.Content[0]).Offloaded);
        Assert.NotNull(session.Revert(turnEnd.Seq, "revert turn end and later offload"));
        var restoredAfterTurnRevert = Assert.IsType<UserMessage>(session.DeriveEventMessage(session.EventAt(userEvent.Seq)!));
        Assert.False(Assert.IsType<ImageBlock>(restoredAfterTurnRevert.Content[0]).Offloaded);

        var allEvents = session.SnapshotEvents();
        using (var handle = persistence.Create(header))
        {
            handle.Append([.. allEvents.Take(allEvents.Count - 2)]);
            handle.Flush();
            handle.Append([.. allEvents.Skip(allEvents.Count - 2)]);
            handle.Flush();
        }
        session.FoldToEnd();
        persistence.SaveSurfaceFold(header.Id, session.FoldSnapshot()!);
        var loadedFold = persistence.TryLoadSurfaceFold(header.Id)!;
        var window = persistence.TryOpenWindow(header.Id);
        Assert.NotNull(window);
        var windowed = Session.FromWindow(header.Id, window!.Value, header, 0, loadedFold);
        var windowedUser = Assert.IsType<UserMessage>(windowed.DeriveEventMessage(windowed.EventAt(userEvent.Seq)!));
        Assert.False(Assert.IsType<ImageBlock>(windowedUser.Content[0]).Offloaded);
    }

    [Fact]
    public void FoldCheckpoint_RejectsCorruptMeta_AndSanitizesOutOfBoundsAdoptedPrefixOffloads()
    {
        var jsonlRoot = Path.Combine(_root, "jsonl-fold");
        using var jsonl = new JsonlSessionPersistence(jsonlRoot, compression: JsonlCompression.Zstd);
        var id = SessionId.Create("corrupt-fold-test");
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = id,
            CreatedAt = 1_700_000_000_000,
            Cwd = _root,
            IsSeeded = false,
        };
        var img = FakeImageRef("p", 32, 10, 10, "p.png");
        using var handle = jsonl.Create(header);
        var session = Session.Create(id, header: header);
        session.AttachSequencer(handle.Sequencer);
        var e0 = session.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        handle.Append([e0]);
        handle.Flush();
        var e1 = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(e0.Seq, [0])]));
        var e2 = session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        handle.Append([e1, e2]);
        handle.Flush();
        session.FoldToEnd();
        jsonl.SaveSurfaceFold(id, session.FoldSnapshot()!);

        // Overwrite frame 3 of .surface with malformed JSON -> TryLoadSurfaceFold must return null rather than stripping OffloadedImages.
        var sidecarPath = Directory.GetFiles(jsonlRoot, "*.surface", SearchOption.AllDirectories).Single();
        var originalBytes = File.ReadAllBytes(sidecarPath);
        var scan = ZstdFrames.Scan(originalBytes);
        Assert.Equal(3, scan.Frames.Count);
        var badFrame = ZstdFrames.CompressFrame(Encoding.UTF8.GetBytes("{corrupt-json"), TestContext.Current.CancellationToken);
        using (var rebuilt = new MemoryStream())
        {
            rebuilt.Write(originalBytes, 0, scan.Frames[2].Start);
            rebuilt.Write(badFrame, 0, badFrame.Length);
            File.WriteAllBytes(sidecarPath, rebuilt.ToArray());
        }
        Assert.Null(jsonl.TryLoadSurfaceFold(id));

        // Legacy checkpoint with OffloadTracked: false and planted SourceSeq=null targets preserves OffloadTracked: false across JSONL/SQLite SyncFrom and rebuilds authentic SourceSeq before Revert.
        var plantedLegacy = new SurfaceFoldSnapshot(
            [0L],
            e2.Seq + 1,
            e2.Seq + 1,
            1,
            OffloadedImages: [new ImageOffloadTarget(e0.Seq, [0], SourceSeq: null)],
            OffloadTracked: false);
        jsonl.SaveSurfaceFold(id, plantedLegacy);
        var reloadedFalseFold = jsonl.TryLoadSurfaceFold(id)!;
        Assert.False(reloadedFalseFold.OffloadTracked);

        var carryDbPath = Path.Combine(_root, "carry-false.db");
        using (var carryDb = new DatabaseSessionPersistence(carryDbPath, writeBatch: new DatabaseWriteBatch(1, 128, TimeSpan.FromMilliseconds(5)), packChunks: false))
        {
            Assert.True(carryDb.SyncFrom(jsonlRoot) > 0);
            var carried = carryDb.TryLoadSurfaceFold(id)!;
            Assert.False(carried.OffloadTracked);
            var carriedWindow = carryDb.TryOpenWindow(id)!.Value;
            var windowedLegacy = Session.FromWindow(id, carriedWindow, header, 0, carried);
            Assert.True(Assert.IsType<ImageBlock>(windowedLegacy.DeriveEventMessage(windowedLegacy.EventAt(e0.Seq)!)!.Content[0]).Offloaded);
            Assert.NotNull(windowedLegacy.Revert(e1.Seq, "undo legacy offload"));
            Assert.False(Assert.IsType<ImageBlock>(windowedLegacy.DeriveEventMessage(windowedLegacy.EventAt(e0.Seq)!)!.Content[0]).Offloaded);
            windowedLegacy.FoldToEnd();
            carryDb.SaveSurfaceFold(id, windowedLegacy.FoldSnapshot()!);
            var afterRevertFold = carryDb.TryLoadSurfaceFold(id)!;
            Assert.True(afterRevertFold.OffloadTracked);
            Assert.Null(afterRevertFold.OffloadedImages);
        }

        // Meta JSON containing null array entries {"offloadedImages":[null,{"seq":0,"imageIndexes":null}]} must decode and adopt cleanly.
        var nullItemFrame = ZstdFrames.CompressFrame(Encoding.UTF8.GetBytes("""{"offloadedImages":[null,{"seq":0,"imageIndexes":null}],"offloadTracked":true}"""), TestContext.Current.CancellationToken);
        using (var rebuiltNullMeta = new MemoryStream())
        {
            rebuiltNullMeta.Write(originalBytes, 0, scan.Frames[2].Start);
            rebuiltNullMeta.Write(nullItemFrame, 0, nullItemFrame.Length);
            File.WriteAllBytes(sidecarPath, rebuiltNullMeta.ToArray());
        }
        var decodedNullFold = jsonl.TryLoadSurfaceFold(id)!;
        Assert.Null(decodedNullFold.OffloadedImages);

        // Adopted resident/prefix offload pointing to out-of-range index [5] must sanitize safely when deriving instead of crashing DeriveMessages.
        var events = session.SnapshotEvents();
        var badAdopted = new SurfaceFoldSnapshot(
            [0L],
            events.Count,
            events.Count,
            1,
            OffloadedImages: [new ImageOffloadTarget(0, [5], SourceSeq: 1)],
            OffloadTracked: true);
        var windowedBad = Session.FromWindow(
            id,
            new SessionWindow(events.Count, events.Count, [], seq => [.. events.Skip((int)seq)]),
            header,
            0,
            badAdopted,
            sealSeed: false);
        var safeMessages = windowedBad.DeriveMessages();
        Assert.Single(safeMessages);
        Assert.False(Assert.IsType<ImageBlock>(safeMessages[0].Content[0]).Offloaded);
    }

    [Fact]
    public async Task LargeImageFilesFailure_RetriesServerAndDoesNotOffload_AndIndexDropsOnlyBadRecords()
    {
        var ct = TestContext.Current.CancellationToken;
        var indexPath = Path.Combine(_root, "resilient-index", "files-v3.json");
        var index = ProviderUploadIndex.ForFile(indexPath);
        var nowMs = 1_767_225_600_000L;

        // 1. Custom non-hex attachment ID + corrupt record tolerance: custom record stays cached; single bad record drops itself only.
        var bytes = AttachmentTests.PngBytes(32);
        var conn = new ProviderFileConnection("https://api.example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k1", LlmCredentialScheme.ApiKey));
        var scope = ProviderUploadIndex.ComputeScope(Endpoint.VersionedRoot(conn.BaseUrl), conn.Credential);
        var validAtt = new ImageAttachmentRef("img-1", "image/png", bytes.Length, 10, 10, "custom.png");
        var variantId = ProviderUploadIndex.ComputeVariantId(conn.Spec, validAtt);
        var customRecord = new ProviderUploadRecord(
            scope,
            ProviderUploadIndex.NormalizeAttachmentDigest(validAtt.AttachmentId),
            variantId,
            "file_custom_1",
            bytes.Length,
            nowMs,
            nowMs + 100_000_000L);
        Assert.True((await index.CommitAsync(customRecord, nowMs, 1_000L, ct)).Accepted);

        var jsonText = File.ReadAllText(indexPath);
        using var doc = JsonDocument.Parse(jsonText);
        var corruptedJson = $$"""
            {
              "formatVersion": 3,
              "records": [
                {{doc.RootElement.GetProperty("records")[0].GetRawText()}},
                { "scope": "not-hex", "attachmentId": "", "variantId": "bad", "fileId": "", "bytes": -1, "createdAt": 0, "expiresAt": 0 }
              ]
            }
            """;
        File.WriteAllText(indexPath, corruptedJson);
        var reloaded = ProviderUploadIndex.ForFile(indexPath);
        var kept = await reloaded.GetAsync(scope, variantId, nowMs, 1_000L, ct);
        Assert.NotNull(kept);
        Assert.Equal("file_custom_1", kept!.FileId);

        // 2. HTTP 500 on over-inline-budget request retries UploadMaxRetries times and surfaces SERVER instead of triggering permanent offload.
        var attempts = 0;
        var serverDownHandler = new StubHttpHandler((_, _) =>
        {
            attempts += 1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":{"type":"api_error","message":"upstream storage busy"}}""", Encoding.UTF8, "application/json"),
            });
        });
        var overInlineBudget = new DeepSeekImageBudgetOptions(
            MaxRequestFilesBytes: 1024,
            MaxInlineRequestImageBytes: 20,
            ImageOffloadByteQuantum: 1,
            InlineImageOffloadByteQuantum: 1,
            ImageOffloadCountQuantum: 1);
        var serverDownAdapter = CreateTestAdapter(serverDownHandler, overInlineBudget);
        var largeOpts = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(validAtt)])],
            Attachments = new Dictionary<string, byte[]> { [validAtt.AttachmentId] = bytes },
        };
        var serverEx = await Assert.ThrowsAnyAsync<LlmException>(async () =>
        {
            await foreach (var _ in serverDownAdapter.Stream(largeOpts, ct))
            {
            }
        });
        Assert.Equal(LlmFailureCodes.Server, serverEx.Failure.Code);
        Assert.Equal(3, attempts);

        // 3. ReclaimOldestOwnedAsync tolerates individual 404 delete errors and still finishes the remaining deletions; CommitAsync exception deletes remote orphan.
        var deleteAttempts = 0;
        var deletedSecond = false;
        var orphanCleaned = false;
        var quotaHandler = new StubHttpHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/files", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"data":[{"id":"dsh_gone","type":"file","mime_type":"image/png","size_bytes":16,"created_at":"2025-12-01T00:00:00Z","filename":"dsh-1.png"},{"id":"dsh_ok","type":"file","mime_type":"image/png","size_bytes":16,"created_at":"2025-12-02T00:00:00Z","filename":"dsh-2.png"}],"first_id":"dsh_gone","last_id":"dsh_ok","has_more":false}""",
                        Encoding.UTF8,
                        "application/json"),
                });
            }
            if (request.Method == HttpMethod.Delete && path.EndsWith("/dsh_gone", StringComparison.Ordinal))
            {
                deleteAttempts += 1;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("""{"error":{"type":"not_found_error","message":"already expired"}}""", Encoding.UTF8, "application/json"),
                });
            }
            if (request.Method == HttpMethod.Delete && path.EndsWith("/dsh_ok", StringComparison.Ordinal))
            {
                deleteAttempts += 1;
                deletedSecond = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"dsh_ok","type":"file_deleted"}""", Encoding.UTF8, "application/json"),
                });
            }
            if (request.Method == HttpMethod.Delete && path.EndsWith("/file_orphan", StringComparison.Ordinal))
            {
                orphanCleaned = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"file_orphan","type":"file_deleted"}""", Encoding.UTF8, "application/json"),
                });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/files", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"file_orphan","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-orphan.png"}""", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var quotaHttp = new HttpClient(quotaHandler) { Timeout = Timeout.InfiniteTimeSpan };
        var partialReclaimStore = new ProviderFileStore(index, () => nowMs);
        var partialConn = conn with { HttpClient = quotaHttp };
        Assert.Equal(1, await partialReclaimStore.ReclaimOldestOwnedAsync(partialConn, new ProviderFilePolicy(), 10, ct));
        Assert.Equal(2, deleteAttempts);
        Assert.True(deletedSecond);

        // Lock index path with a directory conflict on SaveFile so CommitAsync fails, verifying uploaded remote file is cleaned up.
        var blockedIndexPath = Path.Combine(_root, "blocked-idx", "files-v3.json");
        Directory.CreateDirectory(blockedIndexPath);
        var blockedStore = new ProviderFileStore(ProviderUploadIndex.ForFile(blockedIndexPath), () => nowMs);
        var blockedEx = await Record.ExceptionAsync(() => blockedStore.EnsureUploadedAsync(validAtt, bytes, partialConn, new ProviderFilePolicy(), ct));
        Assert.True(blockedEx is IOException or UnauthorizedAccessException, $"Expected IOException or UnauthorizedAccessException, got {blockedEx?.GetType().Name}");
        Assert.True(orphanCleaned);

        // 4. FilesApiSkipped is retryable by default for agent auto-recovery.
        Assert.Contains(LlmFailureCodes.FilesApiSkipped, ResolvedRetryPolicy.DefaultRetryableCodes);
    }

    [Fact]
    public void WireSerialize_RecordsImageLocationsAfterMergingAndReorderingUserMessages()
    {
        var imgFirstUser = FakeImageRef("1", 32, 10, 10, "user-first.png");
        var imgToolResult = FakeImageRef("2", 32, 20, 20, "tool-second.png");
        var imgSecondUser = FakeImageRef("3", 32, 30, 30, "user-third.png");
        var callId = ToolCallId.Create("call_wire_loc");
        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages =
            [
                MessageFactory.CreateAssistantMessage([new ToolCallBlock(callId, "img_tool", "{}")], "deepseek", "vision"),
                MessageFactory.CreateUserMessage([new ImageBlock(imgFirstUser)]),
                MessageFactory.CreateToolResultMessage(callId, [new ImageBlock(imgToolResult)], false),
                MessageFactory.CreateUserMessage([new ImageBlock(imgSecondUser)]),
            ],
        };
        var fileIds = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [imgFirstUser.AttachmentId] = "file_u1",
            [imgToolResult.AttachmentId] = "file_t1",
            [imgSecondUser.AttachmentId] = "file_u2",
        };
        var recorded = new List<(string FileId, ImageWireLocation Location)>();
        _ = WireSerialize.SerializeRequest(
            options,
            new RequestDefaults(),
            fileIds: fileIds,
            onFileImage: (_, fileId, location) => recorded.Add((fileId, location)));

        // After merging the three user/tool-result messages into wire message 2 and moving tool_result first, order must be file_t1 (#1), file_u1 (#2), file_u2 (#3).
        Assert.Equal(
            [("file_t1", new ImageWireLocation(2, 1)), ("file_u1", new ImageWireLocation(2, 2)), ("file_u2", new ImageWireLocation(2, 3))],
            recorded);
    }

    [Fact]
    public async Task Watchdogs_SuspendOuterAndInnerAcrossMultiImageUploadWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var refs = Enumerable.Range(0, 3).Select(i => FakeImageRef($"{i + 1}", 32, 10, 10, $"img-{i}.png")).ToArray();
        var attachments = refs.ToDictionary(r => r.AttachmentId, _ => bytes, StringComparer.Ordinal);
        var uploadNum = 0;

        var handler = new StubHttpHandler(async (request, reqCt) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                await Task.Delay(90, reqCt);
                var id = $"file_w_{Interlocked.Increment(ref uploadNum)}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""{"id":"{{id}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-w.png"}""",
                        Encoding.UTF8,
                        "application/json"),
                };
            }
            return AttachmentTests.OkSseResponse();
        });

        var ctx = new Context();
        var llm = new LlmRuntime(ctx, streamLimits: new LlmStreamLimits(IdleTimeoutMs: 110, MaxLifetimeMs: 190));
        var adapter = CreateTestAdapter(handler, streamIdleTimeoutMs: 110, uploadTimeoutMs: 5_000, uploadConcurrency: 1);
        using var reg = llm.RegisterAdapter(["deepseek"], adapter);

        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([.. refs.Select(r => (ContentBlock)new ImageBlock(r))])],
            Attachments = attachments,
            Cancellation = ct,
        };

        var chunks = new List<StreamChunk>();
        await foreach (var chunk in llm.Stream(options).WithCancellation(ct))
            chunks.Add(chunk);

        Assert.Equal(3, uploadNum);
        Assert.DoesNotContain(chunks, c => c is StreamChunk.Finish { Reason: FinishReason.Error });
    }

    [Fact]
    public async Task LazyAttachmentStore_SkipsReadsOnCacheHitTextOnlyAndRawOffload()
    {
        var ct = TestContext.Current.CancellationToken;
        var ctx = new Context();
        var inner = new FileAttachmentStore(ctx, Path.Combine(_root, "lazy-att"));
        var counting = new CountingAttachmentStore(inner);
        var bytes = AttachmentTests.PngBytes(48);
        var att1 = counting.Put(bytes, "image/png", 10, 10, "lazy1.png");
        var att2 = counting.Put(bytes, "image/png", 10, 10, "lazy2.png");

        var index = ProviderUploadIndex.CreateInMemory();
        var fileStore = new ProviderFileStore(index);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("test-key", LlmCredentialScheme.ApiKey));
        var scope = ProviderUploadIndex.ComputeScope(Endpoint.VersionedRoot(conn.BaseUrl), conn.Credential);
        await index.CommitAsync(
            new ProviderUploadRecord(scope, ProviderUploadIndex.NormalizeAttachmentDigest(att1.AttachmentId), ProviderUploadIndex.ComputeVariantId(conn.Spec, att1), "file_cached_1", att1.Bytes, nowMs, nowMs + 100_000_000L),
            nowMs,
            1_000L,
            ct);

        var handler = new StubHttpHandler((_, _) => Task.FromResult(AttachmentTests.OkSseResponse()));
        var llm = new LlmRuntime(ctx);
        var adapter = CreateTestAdapter(handler, fileStore: fileStore);
        using var reg = llm.RegisterAdapter(["deepseek"], adapter);

        // 1. Warm index cache hit -> zero TryRead calls
        await foreach (var _ in llm.Stream(new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att1)])],
            AttachmentStore = counting,
            Cancellation = ct,
        }).WithCancellation(ct)) { }
        Assert.Equal(0, counting.ReadCount);

        // 2. Text-only model drops image before MissingImages -> zero TryRead and zero Exists calls
        counting.ResetCounts();
        using var textReg = llm.RegisterAdapter(["textonly"], CreateTestAdapter(handler, modelId: "text-model", modalities: ["text"]));
        await foreach (var _ in llm.Stream(new GenerateOptions
        {
            Provider = "textonly",
            Model = "text-model",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att2)])],
            AttachmentStore = counting,
            Cancellation = ct,
        }).WithCancellation(ct)) { }
        Assert.Equal((0, 0), (counting.ReadCount, counting.ExistsCount));

        // 3. Raw budget overflow -> throws IMAGE_OFFLOAD_REQUIRED with zero TryRead calls
        counting.ResetCounts();
        var tinyRawBudget = new DeepSeekImageBudgetOptions(MaxRequestFilesBytes: 40, MaxInlineRequestImageBytes: 40, ImageOffloadByteQuantum: 1, InlineImageOffloadByteQuantum: 1, ImageOffloadCountQuantum: 1);
        using var tinyReg = llm.RegisterAdapter(["tinydp"], CreateTestAdapter(handler, tinyRawBudget));
        var offloadChunks = new List<StreamChunk>();
        await foreach (var c in llm.Stream(new GenerateOptions
        {
            Provider = "tinydp",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att2)])],
            AttachmentStore = counting,
            Cancellation = ct,
        }).WithCancellation(ct))
            offloadChunks.Add(c);
        var finish = Assert.IsType<StreamChunk.Finish>(Assert.Single(offloadChunks));
        Assert.Equal(LlmFailureCodes.ImageOffloadRequired, Assert.IsType<FinishReason.Error>(finish.Reason).Failure.Code);
        Assert.Equal(0, counting.ReadCount);

        // 4. Files API upload miss reads bytes once without retaining them in ResolvedAttachmentCache.
        counting.ResetCounts();
        var uploadMissHandler = new StubHttpHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"file_miss_att2","type":"file","mime_type":"image/png","size_bytes":48,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-lazy2.png"}""", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(AttachmentTests.OkSseResponse());
        });
        var missAdapter = CreateTestAdapter(uploadMissHandler, fileStore: new ProviderFileStore(ProviderUploadIndex.CreateInMemory()));
        using var missReg = llm.RegisterAdapter(["dp_miss"], missAdapter);
        var missOptions = new GenerateOptions
        {
            Provider = "dp_miss",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att2)])],
            Cancellation = ct,
        }.WithAttachmentStore(counting);
        await foreach (var _ in llm.Stream(missOptions).WithCancellation(ct)) { }
        Assert.Equal(1, counting.ReadCount);
        // If Files API upload miss had populated ResolvedAttachmentCache, subsequent inline serialization on missOptions would hit cache instead of reading once.
        _ = WireSerialize.SerializeMessages(missOptions);
        Assert.Equal(2, counting.ReadCount);
        // Subsequent inline call on missOptions hits cache populated by the inline serialization pass cleanly.
        _ = WireSerialize.SerializeMessages(missOptions);
        Assert.Equal(2, counting.ReadCount);

        // 5. Custom IAttachmentStore using default IAttachmentStore.Exists checks existence via TryResolveReadPath when a candidate path is supplied without calling TryRead.
        var pathOnlyStore = new PathOnlyAttachmentStore(inner, _root);
        var missingRef = FakeImageRef("9", 48, 10, 10, "missing.png");
        Assert.True(AttachmentResolution.IsAvailable(new GenerateOptions { Provider = "deepseek", Model = "vision", Messages = [], AttachmentStore = pathOnlyStore }, att1.AttachmentId));
        Assert.False(AttachmentResolution.IsAvailable(new GenerateOptions { Provider = "deepseek", Model = "vision", Messages = [], AttachmentStore = pathOnlyStore }, missingRef.AttachmentId));
        Assert.Equal(0, pathOnlyStore.ReadCount);
    }

    [Fact]
    public async Task FilesApiErrors_ClassifyCorrectly_AndPreserveOverInlineBudgetWithoutOffload()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(64);
        var att = FakeImageRef("cls", 64, 10, 10, "cls.png");
        var deletedBilling = new List<string>();
        var filesResponseStatus = HttpStatusCode.RequestTimeout;
        var filesResponseBody = """{"error":{"message":"upload timeout"}}""";

        var handler = new StubHttpHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/files", StringComparison.Ordinal))
            {
                if (request.Method == HttpMethod.Get)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"data":[],"has_more":false}""", Encoding.UTF8, "application/json") });
                return Task.FromResult(new HttpResponseMessage(filesResponseStatus)
                {
                    Content = new StringContent(filesResponseBody, Encoding.UTF8, "application/json"),
                });
            }
            if (path.Contains("/files/", StringComparison.Ordinal) && request.Method == HttpMethod.Delete)
            {
                deletedBilling.Add(path);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(AttachmentTests.OkSseResponse());
        });

        var budget = new DeepSeekImageBudgetOptions(MaxRequestFilesBytes: 1024, MaxInlineRequestImageBytes: 32, ImageOffloadByteQuantum: 1, InlineImageOffloadByteQuantum: 1, ImageOffloadCountQuantum: 1);
        var adapter = CreateTestAdapter(handler, budget);
        var options = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
            Attachments = new Dictionary<string, byte[]> { [att.AttachmentId] = bytes },
            Cancellation = ct,
        };

        async Task<LlmFailure> ExpectFailureAsync(HttpStatusCode status, string body)
        {
            filesResponseStatus = status;
            filesResponseBody = body;
            var ex = await Assert.ThrowsAnyAsync<LlmException>(async () =>
            {
                await foreach (var _ in adapter.Stream(options, ct)) { }
            });
            return ex.Failure;
        }

        Assert.Equal(LlmFailureCodes.Timeout, (await ExpectFailureAsync(HttpStatusCode.RequestTimeout, """{"error":{"message":"slow"}}""")).Code);
        Assert.Equal(LlmFailureCodes.Transport, (await ExpectFailureAsync(HttpStatusCode.Conflict, """{"error":{"message":"upload conflict"}}""")).Code);
        Assert.Equal(LlmFailureCodes.InvalidRequest, (await ExpectFailureAsync(HttpStatusCode.RequestEntityTooLarge, """{"error":{"message":"payload exceeds limit"}}""")).Code);
        Assert.Equal(LlmFailureCodes.Quota, (await ExpectFailureAsync(HttpStatusCode.TooManyRequests, """{"error":{"message":"You exceeded your current quota, please check billing."}}""")).Code);
        Assert.Equal(LlmFailureCodes.Quota, (await ExpectFailureAsync(HttpStatusCode.BadRequest, """{"error":{"message":"storage quota exceeded"}}""")).Code);
        Assert.Empty(deletedBilling);

        // Endpoint lacking /v1/files (404) still falls back to IMAGE_OFFLOAD_REQUIRED when over inline budget.
        Assert.Equal(LlmFailureCodes.ImageOffloadRequired, (await ExpectFailureAsync(HttpStatusCode.NotFound, """{"error":{"message":"not found"}}""")).Code);
    }

    [Fact]
    public void TokenMeter_And_ToolResultPruner_MaintainOffloadAndRevertTokens()
    {
        var ctx = new Context();
        using var meter = new TokenMeter(ctx);
        var pruner = new ToolResultPruner(ctx, new ToolResultPruneConfig { ThresholdChars = 80, HeadChars = 20, TailChars = 10 });

        var session = Session.Create(SessionId.Create("prune-meter-revert"));
        var callId = ToolCallId.Create("call_img_prune");
        var img = new ImageAttachmentRef("f1e2d3c4b5a69788796a5b4c3d2e1f00112233445566778899aabbccddeeff00", "image/png", 2048, 800, 600);
        var longText = new string('x', 240);

        session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("deepseek", "vision")), RequestHeaderReasons.Initial));
        session.Append(new TurnStartPayload(1));
        session.Append(new StepStartPayload(1, 1));
        session.Append(new AssistantMessagePayload(1, 1, MessageFactory.CreateAssistantMessage([new ToolCallBlock(callId, "read", "{}")], "deepseek", "vision")), new SurfaceOp.Append());
        var toolEv = session.Append(new ToolResultPayload(1, 1, MessageFactory.CreateToolResultMessage(callId, [new ImageBlock(img), new TextBlock(longText)], false)), new SurfaceOp.Append());
        session.Append(new StepEndPayload(1, 1));
        session.Append(new StepStartPayload(1, 2));
        session.Append(new AssistantMessagePayload(1, 2, MessageFactory.CreateAssistantMessage([new TextBlock("done")], "deepseek", "vision"), Usage: new TokenUsage(10_000, 100)), new SurfaceOp.Append());
        session.Append(new StepEndPayload(1, 2));
        session.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));

        var initialMeasurement = meter.Measure(session);
        Assert.IsType<TokenMeasurementBaseline.Usage>(initialMeasurement.Baseline);

        var offloadEv = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(toolEv.Seq, [0])]));
        var withOffloadMeasurement = meter.Measure(session);
        Assert.IsType<TokenMeasurementBaseline.Estimated>(withOffloadMeasurement.Baseline);

        var directUndo = session.Revert(offloadEv.Seq, "undo offload only");
        Assert.NotNull(directUndo);
        Assert.Null(directUndo!.SurfaceOp);
        var restoredMeasurement = meter.Measure(session);
        Assert.Equal(initialMeasurement.SurfaceTokens, restoredMeasurement.SurfaceTokens);
        Assert.NotEqual(withOffloadMeasurement.SurfaceTokens, restoredMeasurement.SurfaceTokens);
        using (var freshMeter = new TokenMeter(new Context()))
            Assert.Equal(freshMeter.Measure(session).SurfaceTokens, restoredMeasurement.SurfaceTokens);

        // Re-offload, prune long text, verify replacement keeps raw un-offloaded payload + re-emits image/offload targeting replacement, then revert replacement+offload.
        _ = session.Append(new ImageOffloadPayload([new ImageOffloadTarget(toolEv.Seq, [0])]));
        var pruneResult = pruner.PruneSession(session);
        var entry = Assert.Single(pruneResult.Pruned);
        var replacedEvent = session.EventAt(entry.ReplacementSeq)!;
        var rawReplaced = Assert.IsType<ToolResultPayload>(replacedEvent.Data);
        Assert.False(Assert.IsType<ImageBlock>(rawReplaced.Message.Block.Content[0]).Offloaded);
        var derivedReplaced = Assert.IsType<ToolResultMessage>(session.DeriveEventMessage(replacedEvent));
        Assert.True(Assert.IsType<ImageBlock>(derivedReplaced.Block.Content[0]).Offloaded);

        var prunedOffloaded = meter.Measure(session);
        using (var freshPrunedMeter = new TokenMeter(new Context()))
            Assert.Equal(freshPrunedMeter.Measure(session).SurfaceTokens, prunedOffloaded.SurfaceTokens);
        Assert.NotNull(session.Revert(entry.ReplacementSeq + 1, "undo re-offload on pruned"));
        var prunedRestored = meter.Measure(session);
        Assert.NotEqual(prunedOffloaded.SurfaceTokens, prunedRestored.SurfaceTokens);
        using (var freshRestoredMeter = new TokenMeter(new Context()))
            Assert.Equal(freshRestoredMeter.Measure(session).SurfaceTokens, prunedRestored.SurfaceTokens);
    }

    [Fact]
    public async Task ProviderFiles_RecoversMultipleStaleIds_PlainError_SizeMismatch_AndAbsoluteDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var attA = FakeImageRef("1a", 32, 10, 10, "a.png");
        var attB = FakeImageRef("2b", 32, 10, 10, "b.png");
        var deletedFiles = new List<string>();
        var staleStep = 0;
        var msgAttempt = 0;
        var uploadCounter = 0;

        var multiStaleHandler = new StubHttpHandler(async (request, reqCt) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/files", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref uploadCounter);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"file_m{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-{{n}}.png"}""", Encoding.UTF8, "application/json"),
                };
            }
            if (path.EndsWith("/messages", StringComparison.Ordinal))
            {
                msgAttempt += 1;
                if (staleStep == 0)
                {
                    staleStep = 1;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("file_m1 expired", Encoding.UTF8, "text/plain") };
                }
                if (staleStep == 1)
                {
                    staleStep = 2;
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                return AttachmentTests.OkSseResponse();
            }
            _ = await Task.FromResult(0);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var multiStore = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        var adapter = CreateTestAdapter(multiStaleHandler, fileStore: multiStore);
        await foreach (var _ in adapter.Stream(new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(attA), new ImageBlock(attB)])],
            Attachments = new Dictionary<string, byte[]> { [attA.AttachmentId] = bytes, [attB.AttachmentId] = bytes },
            Cancellation = ct,
        }, ct)) { }
        Assert.Equal(3, msgAttempt);
        Assert.True(uploadCounter >= 4);

        // Size mismatch deletes remote orphan before throwing InvalidResponse + canceled non-2xx read disposes response
        var disposedOnRead = false;
        var clientHandler = new StubHttpHandler((request, reqCt) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"id":"file_bad_len","type":"file","mime_type":"image/png","size_bytes":12,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-bad.png"}""", Encoding.UTF8, "application/json"),
                });
            }
            if (request.Method == HttpMethod.Delete)
            {
                deletedFiles.Add(request.RequestUri!.AbsolutePath);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new TrackingDisposableContent(() => disposedOnRead = true),
            });
        });
        var mismatchStore = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k", LlmCredentialScheme.ApiKey), HttpClient: new HttpClient(clientHandler));
        var badEx = await Assert.ThrowsAsync<LlmException>(() => mismatchStore.EnsureUploadedAsync(attA, bytes, conn, new ProviderFilePolicy(UploadMaxRetries: 0), ct));
        Assert.Equal(LlmFailureCodes.InvalidResponse, badEx.Failure.Code);
        Assert.Contains(deletedFiles, p => p.EndsWith("/file_bad_len", StringComparison.Ordinal));

        using var apiClient = new ProviderFilesClient(new ProviderFilesClientOptions("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k", LlmCredentialScheme.ApiKey), HttpClient: new HttpClient(clientHandler)));
        using var cancelRead = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancelRead.CancelAfter(30);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apiClient.ListAsync(cancellationToken: cancelRead.Token));
        Assert.True(disposedOnRead);

        // Staggered waiter joining SharedUpload respects original absolute DeadlineMs (120ms) instead of living another 120ms.
        var deadlineHandler = new StubHttpHandler(async (_, reqCt) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var deadlineStore = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        var deadlineConn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k", LlmCredentialScheme.ApiKey), HttpClient: new HttpClient(deadlineHandler));
        var shortPolicy = new ProviderFilePolicy(UploadTimeoutMs: 120, UploadMaxRetries: 0);
        var w1 = deadlineStore.EnsureUploadedAsync(attB, bytes, deadlineConn, shortPolicy, ct);
        await Task.Delay(60, ct);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var w2 = deadlineStore.EnsureUploadedAsync(attB, bytes, deadlineConn, shortPolicy, ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Task.WhenAll(w1, w2));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(500), $"Staggered waiter exceeded absolute deadline: {sw.Elapsed}");
    }

    [Fact]
    public void WindowedRestore_PartialPrefixGapRecovery_AndTailRevert_SynchronizesOffloadsAndTokenMeter()
    {
        var ctx = new Context();
        using var meter = new TokenMeter(ctx);
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create("partial-gap-recovery"),
            CreatedAt = 1_700_000_000_000,
            Cwd = _root,
            IsSeeded = false,
        };
        var img = FakeImageRef("g", 1024, 512, 512, "gap.png");

        // Phase A: Prefix offload loaded before missing gap seq publishes immediately, keeps sync deferred across repeated derive calls, and recovers on explicit SyncPrefixOffloads.
        var sA = Session.Create(header.Id, header: header);
        sA.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("deepseek", "vision")), RequestHeaderReasons.Initial));
        sA.Append(new TurnStartPayload(1));
        var userA = sA.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var offloadA = sA.Append(new ImageOffloadPayload([new ImageOffloadTarget(userA.Seq, [0])]));
        var gapTriggerA = sA.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var allA = sA.SnapshotEvents();
        var missA = true;
        var gapReadsA = 0;
        var windowA = Session.FromWindow(
            header.Id,
            new SessionWindow(allA.Count, allA.Count, [], seq =>
            {
                if (seq == gapTriggerA.Seq)
                {
                    gapReadsA += 1;
                    if (missA)
                        throw new SessionEventUnavailableException(seq);
                }
                return [allA[(int)seq]];
            }),
            header,
            0,
            new SurfaceFoldSnapshot([userA.Seq], allA.Count, allA.Count, 1, OffloadTracked: false),
            sealSeed: false);
        var genBeforeRecovery = windowA.SurfaceManager.ReplaceGeneration;
        var msgsGapA = windowA.DeriveMessages();
        _ = windowA.DeriveMessages();
        _ = windowA.SurfaceManager.OffloadedIndexesFor(userA.Seq);
        Assert.Equal(1, gapReadsA);
        Assert.True(Assert.IsType<ImageBlock>(Assert.Single(msgsGapA).Content[0]).Offloaded);
        var gapTokensA = meter.Measure(windowA).SurfaceTokens;
        Assert.False(windowA.SurfaceManager.IsOffloadSynced);
        missA = false;
        var readsBeforeRecoverA = gapReadsA;
        _ = windowA.DeriveMessages();
        Assert.Equal(readsBeforeRecoverA, gapReadsA);
        Assert.True(windowA.SurfaceManager.SyncPrefixOffloads());
        var msgsRecoveredA = windowA.DeriveMessages();
        Assert.True(windowA.SurfaceManager.IsOffloadSynced);
        Assert.Equal(readsBeforeRecoverA + 1, gapReadsA);
        Assert.True(Assert.IsType<ImageBlock>(Assert.Single(msgsRecoveredA).Content[0]).Offloaded);
        Assert.Equal(gapTokensA, meter.Measure(windowA).SurfaceTokens);
        Assert.True(windowA.SurfaceManager.ReplaceGeneration >= genBeforeRecovery);

        // Phase B: Prefix offload sits on unavailable gap seq while tail holds session/revert covering it; explicit SyncPrefixOffloads syncs after recovery and undoes offload.
        var headerB = header with { Id = SessionId.Create("partial-gap-revert") };
        var sB = Session.Create(headerB.Id, header: headerB);
        sB.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("deepseek", "vision")), RequestHeaderReasons.Initial));
        sB.Append(new TurnStartPayload(1));
        var userB = sB.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var gapStartB = sB.Append(new UserMessagePayload(MessageFactory.CreateUserText("later")), new SurfaceOp.Append());
        var gapOffloadB = sB.Append(new ImageOffloadPayload([new ImageOffloadTarget(userB.Seq, [0])]));
        var prefixEndB = sB.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var tailAssistB = sB.Append(new AssistantMessagePayload(1, 2, MessageFactory.CreateAssistantMessage([new TextBlock("tail")], "deepseek", "vision")), new SurfaceOp.Append());
        _ = sB.Revert(gapStartB.Seq, "revert prefix offload and later nodes");
        var allB = sB.SnapshotEvents();
        var prefixCountB = (int)prefixEndB.Seq + 1;
        var tailEventsB = allB.Skip(prefixCountB).ToList();
        var missB = true;
        var gapReadsB = 0;
        var windowB = Session.FromWindow(
            sB.Id,
            new SessionWindow(prefixCountB, allB.Count, tailEventsB, seq =>
            {
                if (seq == gapOffloadB.Seq)
                {
                    gapReadsB += 1;
                    if (missB)
                        throw new SessionEventUnavailableException(seq);
                }
                return [allB[(int)seq]];
            }),
            headerB,
            0,
            new SurfaceFoldSnapshot([userB.Seq, gapStartB.Seq], prefixCountB, prefixCountB, 1, OffloadTracked: false),
            sealSeed: false);
        Assert.Single(windowB.DeriveMessages());
        Assert.Equal(1, gapReadsB);
        missB = false;
        _ = windowB.DeriveMessages();
        Assert.Equal(1, gapReadsB);
        Assert.True(windowB.SurfaceManager.SyncPrefixOffloads());
        var recoveredMsgsB = windowB.DeriveMessages();
        Assert.True(windowB.SurfaceManager.IsOffloadSynced);
        Assert.Equal(2, gapReadsB);
        Assert.Single(recoveredMsgsB);
        Assert.False(Assert.IsType<ImageBlock>(recoveredMsgsB[0].Content[0]).Offloaded);
        Assert.Null(windowB.SurfaceManager.OffloadedIndexesFor(userB.Seq));
        using var freshMeter = new TokenMeter(new Context());
        Assert.Equal(freshMeter.Measure(windowB).SurfaceTokens, meter.Measure(windowB).SurfaceTokens);

        // Phase C: Permanent unrecovered gap keeps sync deferred across repeated derive calls and never blocks tail offloads/reverts.
        var headerC = header with { Id = SessionId.Create("permanent-gap-tail-ops") };
        var sC = Session.Create(headerC.Id, header: headerC);
        sC.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig("deepseek", "vision")), RequestHeaderReasons.Initial));
        sC.Append(new TurnStartPayload(1));
        var userPreRevoked = sC.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var userPreTailTarget = sC.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var revertAnchorC = sC.Append(new UserMessagePayload(MessageFactory.CreateUserText("revert-from-here")), new SurfaceOp.Append());
        var preOffloadToRevoke = sC.Append(new ImageOffloadPayload([new ImageOffloadTarget(userPreRevoked.Seq, [0])]));
        var permanentGapTrigger = sC.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var tailAssistC = sC.Append(new AssistantMessagePayload(1, 2, MessageFactory.CreateAssistantMessage([new TextBlock("tail")], "deepseek", "vision")), new SurfaceOp.Append());
        _ = sC.Revert(revertAnchorC.Seq, "revoke pre-gap offload while gap stays unreadable");
        var tailOffloadC = sC.Append(new ImageOffloadPayload([new ImageOffloadTarget(userPreTailTarget.Seq, [0])]));
        var allC = sC.SnapshotEvents();
        var prefixCountC = (int)permanentGapTrigger.Seq + 1;
        var tailEventsC = allC.Skip(prefixCountC).ToList();
        var gapReadsC = 0;
        var windowC = Session.FromWindow(
            sC.Id,
            new SessionWindow(prefixCountC, allC.Count, tailEventsC, seq =>
            {
                if (seq == permanentGapTrigger.Seq)
                {
                    gapReadsC += 1;
                    throw new SessionEventUnavailableException(seq);
                }
                return [allC[(int)seq]];
            }),
            headerC,
            0,
            new SurfaceFoldSnapshot([userPreRevoked.Seq, userPreTailTarget.Seq, revertAnchorC.Seq], prefixCountC, prefixCountC, 1, OffloadTracked: false),
            sealSeed: false);

        var msgsC = windowC.DeriveMessages();
        _ = windowC.DeriveMessages();
        _ = windowC.SurfaceManager.OffloadedIndexesFor(userPreRevoked.Seq);
        _ = windowC.SurfaceManager.OffloadedIndexesFor(userPreTailTarget.Seq);
        Assert.Equal(1, gapReadsC);
        _ = meter.Measure(windowC);
        Assert.Equal(1, gapReadsC);
        Assert.False(windowC.SurfaceManager.IsOffloadSynced);
        Assert.Equal(2, msgsC.Count);
        // Partially loaded prefix offload within the reverted range must be undone immediately even while gap remains unreadable.
        Assert.False(Assert.IsType<ImageBlock>(msgsC[0].Content[0]).Offloaded);
        Assert.Null(windowC.SurfaceManager.OffloadedIndexesFor(userPreRevoked.Seq));
        // Tail offload targeting a retained prefix node must take effect immediately even while prefix remains incomplete.
        Assert.True(Assert.IsType<ImageBlock>(msgsC[1].Content[0]).Offloaded);
        Assert.Equal([0], windowC.SurfaceManager.OffloadedIndexesFor(userPreTailTarget.Seq));
        _ = windowC.DeriveMessages();
        Assert.Equal(1, gapReadsC);
    }

    [Fact]
    public async Task ProviderFiles_EmptyErrorsAndReadFailures_DoNotTriggerRunawayReuploads()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var att = FakeImageRef("4a", 32, 10, 10, "empty404.png");

        // 1. Fresh request (no cached ids) receiving empty 404/400 fails immediately without re-uploading.
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.BadRequest })
        {
            var uploads = 0;
            var msgCalls = 0;
            var freshHandler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
                {
                    var n = Interlocked.Increment(ref uploads);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"id":"file_f{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-{{n}}.png"}""", Encoding.UTF8, "application/json"),
                    });
                }
                Interlocked.Increment(ref msgCalls);
                return Task.FromResult(new HttpResponseMessage(status));
            });
            var adapter = CreateTestAdapter(freshHandler, fileStore: new ProviderFileStore(ProviderUploadIndex.CreateInMemory()));
            await Assert.ThrowsAsync<LlmException>(async () =>
            {
                await foreach (var _ in adapter.Stream(new GenerateOptions
                {
                    Provider = "deepseek",
                    Model = "vision",
                    Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
                    Attachments = new Dictionary<string, byte[]> { [att.AttachmentId] = bytes },
                    Cancellation = ct,
                }, ct)) { }
            });
            Assert.Equal((1, 1), (uploads, msgCalls));
        }

        // 2. Cached file_id with repeated empty 404 performs at most 1 fallback re-upload instead of 16 rounds.
        var cachedIndex = ProviderUploadIndex.CreateInMemory();
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("test-key", LlmCredentialScheme.ApiKey));
        var scope = ProviderUploadIndex.ComputeScope(Endpoint.VersionedRoot(conn.BaseUrl), conn.Credential);
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await cachedIndex.CommitAsync(
            new ProviderUploadRecord(scope, ProviderUploadIndex.NormalizeAttachmentDigest(att.AttachmentId), ProviderUploadIndex.ComputeVariantId(conn.Spec, att), "file_stale_cached", att.Bytes, nowMs, nowMs + 100_000_000L),
            nowMs,
            1_000L,
            ct);
        var cachedUploads = 0;
        var cachedMsgCalls = 0;
        var repeat404Handler = new StubHttpHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref cachedUploads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"file_re{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-r{{n}}.png"}""", Encoding.UTF8, "application/json"),
                });
            }
            Interlocked.Increment(ref cachedMsgCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var cachedAdapter = CreateTestAdapter(repeat404Handler, fileStore: new ProviderFileStore(cachedIndex));
        await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in cachedAdapter.Stream(new GenerateOptions
            {
                Provider = "deepseek",
                Model = "vision",
                Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
                Attachments = new Dictionary<string, byte[]> { [att.AttachmentId] = bytes },
                Cancellation = ct,
            }, ct)) { }
        });
        Assert.Equal((1, 2), (cachedUploads, cachedMsgCalls));

        // 3. Cached file_id whose error body throws IOException does not masquerade as empty-body stale signal.
        var ioIndex = ProviderUploadIndex.CreateInMemory();
        await ioIndex.CommitAsync(
            new ProviderUploadRecord(scope, ProviderUploadIndex.NormalizeAttachmentDigest(att.AttachmentId), ProviderUploadIndex.ComputeVariantId(conn.Spec, att), "file_io_cached", att.Bytes, nowMs, nowMs + 100_000_000L),
            nowMs,
            1_000L,
            ct);
        var ioUploads = 0;
        var ioMsgCalls = 0;
        var ioHandler = new StubHttpHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref ioUploads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            Interlocked.Increment(ref ioMsgCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new FaultingReadContent() });
        });
        var ioAdapter = CreateTestAdapter(ioHandler, fileStore: new ProviderFileStore(ioIndex));
        await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in ioAdapter.Stream(new GenerateOptions
            {
                Provider = "deepseek",
                Model = "vision",
                Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
                Attachments = new Dictionary<string, byte[]> { [att.AttachmentId] = bytes },
                Cancellation = ct,
            }, ct)) { }
        });
        Assert.Equal((0, 1), (ioUploads, ioMsgCalls));
    }

    [Fact]
    public async Task ProviderFiles_BackoffStillReusesActiveInflightUpload()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var attInflight = FakeImageRef("a", 32, 10, 10, "inflight.png");
        var attTimeout = FakeImageRef("b", 32, 10, 10, "timeout.png");
        var attFresh = FakeImageRef("c", 32, 10, 10, "fresh.png");
        var inflightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uploadNum = 0;

        var handler = new StubHttpHandler(async (request, reqCt) =>
        {
            var body = await request.Content!.ReadAsStringAsync(reqCt);
            if (body.Contains(attTimeout.AttachmentId[..8], StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), reqCt);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            inflightStarted.TrySetResult();
            await releaseInflight.Task.WaitAsync(reqCt);
            var n = Interlocked.Increment(ref uploadNum);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"file_inf_{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-inf-{{n}}.png"}""", Encoding.UTF8, "application/json"),
            };
        });

        var store = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        using var http = new HttpClient(handler);
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-inf", LlmCredentialScheme.ApiKey), HttpClient: http);
        var sharedPolicy = new ProviderFilePolicy(UploadTimeoutMs: 5_000, UploadMaxRetries: 0);
        var timeoutPolicy = new ProviderFilePolicy(UploadTimeoutMs: 80, UploadMaxRetries: 0);

        var inflightTask = store.EnsureUploadedAsync(attInflight, bytes, conn, sharedPolicy, ct);
        await inflightStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Trigger active timeout backoff on the same scope.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.EnsureUploadedAsync(attTimeout, bytes, conn, timeoutPolicy, ct));

        // Both EnsureUploadedAsync and UploadBatchAsync/ResolveAllAsync must reuse active _inflight despite scope backoff, without consuming the backoff on unrelated fresh keys.
        var joinedSingle = store.EnsureUploadedAsync(attInflight, bytes, conn, sharedPolicy, ct, new FileRequestBackoff());
        var batchCoordinator = new ProviderRequestFiles(store, conn, sharedPolicy, ct);
        var joinedBatch = batchCoordinator.ResolveAllAsync([attInflight], _ => bytes);

        var skippedEx = await Assert.ThrowsAsync<LlmException>(() => store.EnsureUploadedAsync(attFresh, bytes, conn, sharedPolicy, ct, new FileRequestBackoff()));
        Assert.Equal(LlmFailureCodes.FilesApiSkipped, skippedEx.Failure.Code);

        releaseInflight.TrySetResult();
        var singleRec = await joinedSingle;
        var inflightRec = await inflightTask;
        var batchIds = await joinedBatch;
        Assert.Equal("file_inf_1", inflightRec.FileId);
        Assert.Equal("file_inf_1", singleRec.FileId);
        Assert.Equal("file_inf_1", batchIds[attInflight.AttachmentId]);
        Assert.Equal(1, uploadNum);
    }

    [Fact]
    public async Task ProviderFiles_BatchCancelBeforeStaging_CleansRemoteOrphanAndUnblocksWaiters()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var attA = FakeImageRef("d", 32, 10, 10, "a.png");
        var attB = FakeImageRef("e", 32, 10, 10, "b.png");
        var deletedIds = new List<string>();
        var uploadCounter = 0;

        // 1. Batch fails on attB concurrently with attA POST; any remote file_batch_* created must either be committed cleanly in index or deleted as an orphan, and _inflight must drain.
        var returnedRemoteIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var postAStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var orphanHandler = new StubHttpHandler(async (request, reqCt) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                deletedIds.Add(request.RequestUri!.AbsolutePath.Split('/')[^1]);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") };
            }
            var body = await request.Content!.ReadAsStringAsync(reqCt);
            if (body.Contains(attA.AttachmentId[..8], StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref uploadCounter);
                var id = $"file_batch_{n}";
                returnedRemoteIds.Enqueue(id);
                postAStarted.TrySetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"{{id}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-b{{n}}.png"}""", Encoding.UTF8, "application/json"),
                };
            }
            await postAStarted.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"bad image b"}}""", Encoding.UTF8, "application/json"),
            };
        });

        var orphanIndex = ProviderUploadIndex.CreateInMemory();
        var orphanStore = new ProviderFileStore(orphanIndex);
        using var orphanHttp = new HttpClient(orphanHandler);
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-bat", LlmCredentialScheme.ApiKey), HttpClient: orphanHttp);
        var policy = new ProviderFilePolicy(UploadConcurrency: 2, UploadTimeoutMs: 5_000, UploadMaxRetries: 0);
        await Assert.ThrowsAsync<FileResolutionException>(() => new ProviderRequestFiles(orphanStore, conn, policy, ct).ResolveAllAsync([attA, attB], _ => bytes));
        var orphanScope = ProviderUploadIndex.ComputeScope(Endpoint.VersionedRoot(conn.BaseUrl), conn.Credential);
        var cachedAfterAbort = await orphanIndex.GetAsync(orphanScope, ProviderUploadIndex.ComputeVariantId(conn.Spec, attA), 0, 0, ct);
        if (returnedRemoteIds.TryDequeue(out var firstReturned) && cachedAfterAbort is null)
        {
            var waitDeleteDeadline = DateTime.UtcNow.AddSeconds(5);
            while (!deletedIds.Contains(firstReturned) && DateTime.UtcNow < waitDeleteDeadline)
                await Task.Delay(15, ct);
            Assert.Contains(firstReturned, deletedIds);
        }

        // Follow-up EnsureUploadedAsync must NOT hang on any stale _inflight entry.
        var freshAfter = await orphanStore.EnsureUploadedAsync(attA, bytes, conn, policy, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.StartsWith("file_batch_", freshAfter.FileId, StringComparison.Ordinal);

        // 2. Concurrent external EnsureUploadedAsync waiter joins batch upload for attB/attA before batch signal cancels; waiter must resolve without hanging.
        var attJoin = FakeImageRef("7c", 32, 10, 10, "join.png");
        var uploadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinHandler = new StubHttpHandler(async (request, reqCt) =>
        {
            if (request.Method == HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") };
            uploadStarted.TrySetResult();
            await releaseUpload.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"file_shared_waiter","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-join.png"}""", Encoding.UTF8, "application/json"),
            };
        });
        var joinStore = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        using var joinHttp = new HttpClient(joinHandler);
        var joinConn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-join", LlmCredentialScheme.ApiKey), HttpClient: joinHttp);
        using var batchCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var batchTask = new ProviderRequestFiles(joinStore, joinConn, policy, batchCancel.Token).ResolveAllAsync([attJoin], _ => bytes);
        await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var externalWaiter = joinStore.EnsureUploadedAsync(attJoin, bytes, joinConn, policy, ct);
        batchCancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batchTask);
        releaseUpload.TrySetResult();
        var waiterResult = await externalWaiter.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_shared_waiter", waiterResult.FileId);
    }

    [Fact]
    public async Task ProviderFiles_ConcurrentBatches_ShareSingleDeferredUpload_AndDoNotDeleteLiveFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var att = FakeImageRef("ba", 32, 10, 10, "shared-batch.png");

        // 1. Two concurrent ResolveAllAsync batches requesting the same uncached image upload once and neither deletes the committed live FileId.
        var uploads = 0;
        var deletes = 0;
        var uploadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (request, reqCt) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                Interlocked.Increment(ref deletes);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") };
            }
            var n = Interlocked.Increment(ref uploads);
            uploadEntered.TrySetResult();
            await allowUpload.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"file_shared_{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-shared.png"}""", Encoding.UTF8, "application/json"),
            };
        });
        var index = ProviderUploadIndex.CreateInMemory();
        var store = new ProviderFileStore(index);
        using var http = new HttpClient(handler);
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-conc", LlmCredentialScheme.ApiKey), HttpClient: http);
        var policy = new ProviderFilePolicy(UploadConcurrency: 2, UploadTimeoutMs: 5_000, UploadMaxRetries: 0);

        var batch1 = new ProviderRequestFiles(store, conn, policy, ct).ResolveAllAsync([att], _ => bytes);
        await uploadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var batch2 = new ProviderRequestFiles(store, conn, policy, ct).ResolveAllAsync([att], _ => bytes);
        allowUpload.TrySetResult();
        var res = await Task.WhenAll(batch1, batch2).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_shared_1", res[0][att.AttachmentId]);
        Assert.Equal("file_shared_1", res[1][att.AttachmentId]);
        Assert.Equal(1, Volatile.Read(ref uploads));
        Assert.Equal(0, Volatile.Read(ref deletes));

        // 2. When batch creator cancels before staging while a second concurrent batch already joined the shared upload, the second batch receives the live committed FileId cleanly.
        var attJoin = FakeImageRef("bb", 32, 10, 10, "batch-join-cancel.png");
        var joinEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowJoinUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joinDeletes = 0;
        var joinHandler = new StubHttpHandler(async (request, reqCt) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                Interlocked.Increment(ref joinDeletes);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") };
            }
            joinEntered.TrySetResult();
            await allowJoinUpload.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"file_batch2_live","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-join2.png"}""", Encoding.UTF8, "application/json"),
            };
        });
        var joinIndex = ProviderUploadIndex.CreateInMemory();
        var joinStore = new ProviderFileStore(joinIndex);
        using var joinHttp = new HttpClient(joinHandler);
        var joinConn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-conc2", LlmCredentialScheme.ApiKey), HttpClient: joinHttp);
        using var cancelBatch1 = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ownerBatch = new ProviderRequestFiles(joinStore, joinConn, policy, cancelBatch1.Token).ResolveAllAsync([attJoin], _ => bytes);
        await joinEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var joinedBatch = new ProviderRequestFiles(joinStore, joinConn, policy, ct).ResolveAllAsync([attJoin], _ => bytes);
        cancelBatch1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ownerBatch);
        allowJoinUpload.TrySetResult();
        var joinedResult = await joinedBatch.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_batch2_live", joinedResult[attJoin.AttachmentId]);
        Assert.Equal(0, Volatile.Read(ref joinDeletes));
    }

    [Fact]
    public async Task ProviderFiles_AbandonRaceBeforeCandidatePublish_CleansOrphanAndDrainsWaiters()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var att = FakeImageRef("bc", 32, 10, 10, "abandon-race.png");

        // 1. Cancel batch immediately as HTTP upload response finishes (before candidate handoff/staging settles); orphan must still be deleted and _inflight drained.
        var deletedIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var uploadNum = 0;
        using var batchCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var handler = new StubHttpHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                deletedIds.Enqueue(request.RequestUri!.AbsolutePath.Split('/')[^1]);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") });
            }
            var n = Interlocked.Increment(ref uploadNum);
            if (n == 1)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new CancelOnDisposeStringContent(
                        """{"id":"file_race_orphan","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-race.png"}""",
                        () => batchCancel.Cancel()),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"file_followup_{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-race{{n}}.png"}""", Encoding.UTF8, "application/json"),
            });
        });
        var index = ProviderUploadIndex.CreateInMemory();
        var store = new ProviderFileStore(index);
        using var http = new HttpClient(handler);
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-race", LlmCredentialScheme.ApiKey), HttpClient: http);
        var policy = new ProviderFilePolicy(UploadConcurrency: 1, UploadTimeoutMs: 5_000, UploadMaxRetries: 0);
        var batchTask = new ProviderRequestFiles(store, conn, policy, batchCancel.Token).ResolveAllAsync([att], _ => bytes);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batchTask);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!deletedIds.Contains("file_race_orphan") && DateTime.UtcNow < deadline)
            await Task.Delay(15, ct);
        Assert.Contains("file_race_orphan", deletedIds);
        var scope = ProviderUploadIndex.ComputeScope(Endpoint.VersionedRoot(conn.BaseUrl), conn.Credential);
        Assert.Null(await index.GetAsync(scope, ProviderUploadIndex.ComputeVariantId(conn.Spec, att), 0, 0, ct));
        var followUp = await store.EnsureUploadedAsync(att, bytes, conn, policy, ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_followup_2", followUp.FileId);

        // 2. Abandon before HTTP finishes while an external EnsureUploadedAsync waiter is joined must commit once without deleting when HTTP completes.
        var attWait = FakeImageRef("bf", 32, 10, 10, "abandon-with-waiter.png");
        var waitStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowWaitUpload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waitDeletes = 0;
        var waitHandler = new StubHttpHandler(async (request, reqCt) =>
        {
            if (request.Method == HttpMethod.Delete)
            {
                Interlocked.Increment(ref waitDeletes);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"deleted":true}""", Encoding.UTF8, "application/json") };
            }
            waitStarted.TrySetResult();
            await allowWaitUpload.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":"file_abandoned_waiter","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-waiter.png"}""", Encoding.UTF8, "application/json"),
            };
        });
        var waitIndex = ProviderUploadIndex.CreateInMemory();
        var waitStore = new ProviderFileStore(waitIndex);
        using var waitHttp = new HttpClient(waitHandler);
        var waitConn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-wait", LlmCredentialScheme.ApiKey), HttpClient: waitHttp);
        using var waitBatchCancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var abandoningBatch = new ProviderRequestFiles(waitStore, waitConn, policy, waitBatchCancel.Token).ResolveAllAsync([attWait], _ => bytes);
        await waitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var externalWaiter = waitStore.EnsureUploadedAsync(attWait, bytes, waitConn, policy, ct);
        waitBatchCancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoningBatch);
        allowWaitUpload.TrySetResult();
        var committedForWaiter = await externalWaiter.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_abandoned_waiter", committedForWaiter.FileId);
        Assert.Equal(0, Volatile.Read(ref waitDeletes));

        // 2. Repeated stale detail errors on newly uploaded IDs terminate per-variant without arbitrary round loop.
        var freshStaleUploads = 0;
        var staleLoopHandler = new StubHttpHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref freshStaleUploads);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{"id":"file_loop_{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-loop{{n}}.png"}""", Encoding.UTF8, "application/json"),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent($$$"""{"error":{"message":"file_loop_{{{freshStaleUploads}}} expired"}}""", Encoding.UTF8, "application/json"),
            });
        });
        var loopAdapter = CreateTestAdapter(staleLoopHandler, fileStore: new ProviderFileStore(ProviderUploadIndex.CreateInMemory()));
        await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in loopAdapter.Stream(new GenerateOptions
            {
                Provider = "deepseek",
                Model = "vision",
                Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
                Attachments = new Dictionary<string, byte[]> { [att.AttachmentId] = bytes },
                Cancellation = ct,
            }, ct)) { }
        });
        Assert.Equal(2, freshStaleUploads);
    }

    [Fact]
    public async Task TryReadOnlyAttachmentStore_WorksWithDeepSeekPrepareAndMissingImages_WithoutOverridingExists()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var store = new TryReadOnlyAttachmentStore();
        var att = store.Put(bytes, "image/png", 10, 10, "mem.png");
        var missingAtt = FakeImageRef("bd", 32, 10, 10, "gone.png");

        // 1. Existing item passes DeepSeekImages.Prepare via Stream and is preserved by MissingImages.Project without Exists/TryResolveReadPath overrides.
        var handler = new StubHttpHandler((_, _) => Task.FromResult(AttachmentTests.OkSseResponse()));
        var adapter = CreateTestAdapter(handler, fileStore: new ProviderFileStore(ProviderUploadIndex.CreateInMemory()));
        await foreach (var _ in adapter.Stream(new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
            AttachmentStore = store,
            Cancellation = ct,
        }, ct)) { }

        var presentOptions = new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
            AttachmentStore = store,
        };
        Assert.Same(presentOptions, MissingImages.Project(presentOptions, null));

        // 2. Removed item triggers ATTACHMENT_MISSING in DeepSeekImages.Prepare and placeholder replacement in MissingImages.Project.
        store.Remove(att.AttachmentId);
        var missingEx = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in adapter.Stream(new GenerateOptions
            {
                Provider = "deepseek",
                Model = "vision",
                Messages = [MessageFactory.CreateUserMessage([new ImageBlock(att)])],
                AttachmentStore = store,
                Cancellation = ct,
            }, ct)) { }
        });
        Assert.Equal("ATTACHMENT_MISSING", missingEx.Failure.Code);

        var projected = MissingImages.Project(new GenerateOptions
        {
            Provider = "deepseek",
            Model = "vision",
            Messages = [MessageFactory.CreateUserMessage([new ToolResultBlock(ToolCallId.Create("c1"), [new ImageBlock(missingAtt)], false)])],
            AttachmentStore = store,
        }, null);
        var toolResult = Assert.IsType<ToolResultBlock>(Assert.Single(Assert.Single(projected.Messages).Content));
        var text = Assert.IsType<TextBlock>(Assert.Single(toolResult.Content));
        Assert.Equal(MissingImages.OmittedText(missingAtt), text.Text);
    }

    [Fact]
    public async Task ProviderFiles_ReentrantResolveBytes_DoesNotDeadlockOrThrowNullTask()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var att = FakeImageRef("re", 32, 10, 10, "reentrant.png");
        var uploads = 0;
        var uploadReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (request, reqCt) =>
        {
            var n = Interlocked.Increment(ref uploads);
            await uploadReady.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"file_reentrant_{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-re.png"}""", Encoding.UTF8, "application/json"),
            };
        });
        var store = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        using var http = new HttpClient(handler);
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-reentrant", LlmCredentialScheme.ApiKey), HttpClient: http);
        var policy = new ProviderFilePolicy(UploadConcurrency: 1, UploadTimeoutMs: 5_000, UploadMaxRetries: 0);

        var entered = 0;
        Task<ProviderUploadRecord>? reentrantTask = null;
        var outerTask = store.EnsureUploadedAsync(
            att,
            () =>
            {
                if (Interlocked.Exchange(ref entered, 1) == 0)
                {
                    // Same-thread re-entrant caller hits published SharedUpload outside created.Gate and observes initialized Task instead of NullReferenceException.
                    reentrantTask = store.EnsureUploadedAsync(att, () => bytes, conn, policy, ct);
                }
                return bytes;
            },
            conn,
            policy,
            ct);

        Assert.NotNull(reentrantTask);
        Assert.False(reentrantTask!.IsFaulted);
        uploadReady.TrySetResult();
        var results = await Task.WhenAll(outerTask, reentrantTask).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_reentrant_1", results[0].FileId);
        Assert.Equal("file_reentrant_1", results[1].FileId);
        Assert.Equal(1, Volatile.Read(ref uploads));
    }

    [Fact]
    public async Task ProviderFiles_ReentrantResolveBytes_InDeferredOrBatchPath_DoesNotDeadlockOrThrowNullTask()
    {
        var ct = TestContext.Current.CancellationToken;
        var bytes = AttachmentTests.PngBytes(32);
        var att = FakeImageRef("rb", 32, 10, 10, "batch-reentrant.png");
        var uploads = 0;
        var uploadReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpHandler(async (_, reqCt) =>
        {
            var n = Interlocked.Increment(ref uploads);
            await uploadReady.Task.WaitAsync(reqCt);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""{"id":"file_batch_reentrant_{{n}}","type":"file","mime_type":"image/png","size_bytes":32,"created_at":"2026-01-01T00:00:00Z","filename":"dsh-rb.png"}""", Encoding.UTF8, "application/json"),
            };
        });
        var store = new ProviderFileStore(ProviderUploadIndex.CreateInMemory());
        using var http = new HttpClient(handler);
        var conn = new ProviderFileConnection("https://example.invalid/anthropic", FilesApiSpec.Anthropic, new LlmCredential("k-batch-reentrant", LlmCredentialScheme.ApiKey), HttpClient: http);
        var policy = new ProviderFilePolicy(UploadConcurrency: 1, UploadTimeoutMs: 5_000, UploadMaxRetries: 0);

        var entered = 0;
        var reentrantReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ProviderUploadRecord>? reentrantEnsureTask = null;
        Task<Dictionary<string, string>>? reentrantBatchTask = null;
        var batchCoordinator = new ProviderRequestFiles(store, conn, policy, ct);
        var batchTask = batchCoordinator.ResolveAllAsync(
            [att],
            _ =>
            {
                if (Interlocked.Exchange(ref entered, 1) == 0)
                {
                    reentrantEnsureTask = store.EnsureUploadedAsync(att, () => bytes, conn, policy, ct);
                    reentrantBatchTask = new ProviderRequestFiles(store, conn, policy, ct).ResolveAllAsync([att], _ => bytes);
                    reentrantReady.TrySetResult();
                }
                return bytes;
            });

        await reentrantReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(reentrantEnsureTask);
        Assert.NotNull(reentrantBatchTask);
        Assert.False(reentrantEnsureTask!.IsFaulted);
        Assert.False(reentrantBatchTask!.IsFaulted);

        uploadReady.TrySetResult();
        var batchIds = await batchTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var ensuredRecord = await reentrantEnsureTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var reentrantBatchIds = await reentrantBatchTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("file_batch_reentrant_1", batchIds[att.AttachmentId]);
        Assert.Equal("file_batch_reentrant_1", ensuredRecord.FileId);
        Assert.Equal("file_batch_reentrant_1", reentrantBatchIds[att.AttachmentId]);
        Assert.Equal(1, Volatile.Read(ref uploads));
    }

    [Fact]
    public async Task Surface_SyncPrefixOffloads_CoalescesConcurrentCallers_AndKeepsSyncDeferredOnGap()
    {
        var ct = TestContext.Current.CancellationToken;
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create("sync-coalesce-gap"),
            CreatedAt = 1_700_000_000_000,
            Cwd = _root,
            IsSeeded = false,
        };
        var img = FakeImageRef("sc", 512, 10, 10, "sync.png");
        var source = Session.Create(header.Id, header: header);
        source.Append(new TurnStartPayload(1));
        var user = source.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var offload = source.Append(new ImageOffloadPayload([new ImageOffloadTarget(user.Seq, [0])]));
        var tailTrigger = source.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var all = source.SnapshotEvents();

        // 1. Concurrent SyncPrefixOffloads callers coalesce into a single prefix read pass and share completion.
        var offloadReads = 0;
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var singleFlightWindow = Session.FromWindow(
            header.Id,
            new SessionWindow(all.Count, all.Count, [], seq =>
            {
                if (seq == offload.Seq)
                {
                    Interlocked.Increment(ref offloadReads);
                    scanStarted.TrySetResult();
                    releaseScan.Task.GetAwaiter().GetResult();
                }
                return [all[(int)seq]];
            }),
            header,
            0,
            new SurfaceFoldSnapshot([user.Seq], all.Count, all.Count, 1, OffloadTracked: false),
            sealSeed: false,
            deferOffloadSync: true);

        var firstSync = Task.Run(() => singleFlightWindow.SurfaceManager.SyncPrefixOffloads(), ct);
        await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var secondSync = Task.Run(() => singleFlightWindow.SurfaceManager.SyncPrefixOffloads(), ct);
        await Task.Delay(30, ct);
        Assert.Equal(1, Volatile.Read(ref offloadReads));
        releaseScan.TrySetResult();
        var synced = await Task.WhenAll(firstSync, secondSync).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal([true, true], synced);
        Assert.Equal(1, Volatile.Read(ref offloadReads));
        Assert.True(singleFlightWindow.SurfaceManager.IsOffloadSynced);
        Assert.Equal([0], singleFlightWindow.SurfaceManager.OffloadedIndexesFor(user.Seq));

        // 2. Gap failure keeps sync deferred for DeriveMessages while allowing immediate explicit SyncPrefixOffloads retry after page recovery.
        var gapMiss = true;
        var gapReads = 0;
        var gapWindow = Session.FromWindow(
            header.Id,
            new SessionWindow(all.Count, all.Count, [], seq =>
            {
                if (seq == tailTrigger.Seq)
                {
                    Interlocked.Increment(ref gapReads);
                    if (Volatile.Read(ref gapMiss))
                        throw new SessionEventUnavailableException(seq);
                }
                return [all[(int)seq]];
            }),
            header,
            0,
            new SurfaceFoldSnapshot([user.Seq], all.Count, all.Count, 1, OffloadTracked: false),
            sealSeed: false);

        Assert.False(gapWindow.SurfaceManager.SyncPrefixOffloads());
        Assert.Equal(1, Volatile.Read(ref gapReads));
        Assert.False(gapWindow.SurfaceManager.IsOffloadSynced);

        // Ordinary derive/index lookups do not re-scan the prefix while deferred after a gap failure.
        _ = gapWindow.DeriveMessages();
        _ = gapWindow.SurfaceManager.OffloadedIndexesFor(user.Seq);
        Assert.Equal(1, Volatile.Read(ref gapReads));

        Volatile.Write(ref gapMiss, false);
        _ = gapWindow.DeriveMessages();
        Assert.Equal(1, Volatile.Read(ref gapReads));
        Assert.True(gapWindow.SurfaceManager.SyncPrefixOffloads());
        Assert.Equal(2, Volatile.Read(ref gapReads));
        Assert.True(gapWindow.SurfaceManager.IsOffloadSynced);
        Assert.Equal([0], gapWindow.SurfaceManager.OffloadedIndexesFor(user.Seq));
    }

    [Fact]
    public async Task Surface_WaitActiveOffloadSync_DegradesForegroundOnSyncException_AndCleansUpPreparationFailures()
    {
        var ct = TestContext.Current.CancellationToken;
        var header = new SessionHeader
        {
            Version = SessionHeader.SessionFormatVersion,
            Id = SessionId.Create("sync-exception-degrade"),
            CreatedAt = 1_700_000_000_000,
            Cwd = _root,
            IsSeeded = false,
        };
        var img = FakeImageRef("se", 512, 10, 10, "err.png");
        var source = Session.Create(header.Id, header: header);
        source.Append(new TurnStartPayload(1));
        var user = source.Append(new UserMessagePayload(MessageFactory.CreateUserMessage([new ImageBlock(img)])), new SurfaceOp.Append());
        var offload = source.Append(new ImageOffloadPayload([new ImageOffloadTarget(user.Seq, [0])]));
        source.Append(new TurnEndPayload(1, new TurnEndReason.Completed()));
        var all = source.SnapshotEvents();

        // 1. Non-SessionEventUnavailableException thrown by the single-flight owner propagates to explicit SyncPrefixOffloads callers while foreground derivation degrades safely.
        var throwOnScan = true;
        var scanReads = 0;
        var scanStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = Session.FromWindow(
            header.Id,
            new SessionWindow(all.Count, all.Count, [], seq =>
            {
                if (seq == offload.Seq)
                {
                    Interlocked.Increment(ref scanReads);
                    if (Volatile.Read(ref throwOnScan))
                    {
                        scanStarted.TrySetResult();
                        releaseScan.Task.GetAwaiter().GetResult();
                        throw new TimeoutException("simulated prefix read timeout");
                    }
                }
                return [all[(int)seq]];
            }),
            header,
            0,
            new SurfaceFoldSnapshot([user.Seq], all.Count, all.Count, 1, OffloadTracked: false),
            sealSeed: false,
            deferOffloadSync: false);

        var ownerTask = Task.Run(() => window.SurfaceManager.SyncPrefixOffloads(), ct);
        await scanStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var coalescedTask = Task.Run(() => window.SurfaceManager.SyncPrefixOffloads(), ct);
        var deriveTask = Task.Run(() => window.DeriveMessages(), ct);
        var indexTask = Task.Run(() => window.SurfaceManager.OffloadedIndexesFor(user.Seq), ct);
        await Task.Delay(30, ct);
        Assert.Equal(1, Volatile.Read(ref scanReads));

        releaseScan.TrySetResult();
        await Assert.ThrowsAsync<TimeoutException>(async () => await ownerTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        await Assert.ThrowsAsync<TimeoutException>(async () => await coalescedTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        var derived = await deriveTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var indexes = await indexTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Single(derived);
        Assert.False(Assert.IsType<ImageBlock>(derived[0].Content[0]).Offloaded);
        Assert.Null(indexes);
        Assert.False(window.SurfaceManager.IsOffloadSynced);
        Assert.NotEmpty(window.SurfaceManager.Damage);

        Volatile.Write(ref throwOnScan, false);
        Assert.True(window.SurfaceManager.SyncPrefixOffloads());
        Assert.True(window.SurfaceManager.IsOffloadSynced);
        Assert.Equal([0], window.SurfaceManager.OffloadedIndexesFor(user.Seq));
        Assert.True(Assert.IsType<ImageBlock>(window.DeriveMessages()[0].Content[0]).Offloaded);

        // 2. Exception during explicit sync preparation never leaks _activeOffloadSync to hang subsequent callers.
        var throwOnLog = true;
        var manager = new Surface.Manager(
            () => Volatile.Read(ref throwOnLog) ? throw new InvalidOperationException("log unavailable") : all,
            0,
            seq => all[(int)seq],
            all.Count,
            new SurfaceFoldSnapshot([user.Seq], all.Count, all.Count, 1, OffloadTracked: false),
            deferOffloadSync: false);
        Assert.Throws<InvalidOperationException>(() => manager.SyncPrefixOffloads());

        Volatile.Write(ref throwOnLog, false);
        var recoverySync = Task.Run(() => manager.SyncPrefixOffloads(), ct);
        Assert.True(await recoverySync.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.True(manager.IsOffloadSynced);
        Assert.Equal([0], manager.OffloadedIndexesFor(user.Seq));
    }

    private sealed class TryReadOnlyAttachmentStore : IAttachmentStore
    {
        private readonly Dictionary<string, byte[]> _entries = new(StringComparer.Ordinal);

        public ImageAttachmentRef Put(byte[] bytes, string mediaType, int width, int height, string? name = null)
        {
            var stored = PutBytes(bytes);
            return new ImageAttachmentRef(stored.AttachmentId, mediaType, bytes.Length, width, height, name);
        }

        public StoredAttachment PutBytes(byte[] bytes)
        {
            var id = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            _entries[id] = [.. bytes];
            return new StoredAttachment(id, string.Empty);
        }

        public bool TryRead(string attachmentId, out byte[] bytes)
        {
            if (_entries.TryGetValue(attachmentId, out var stored))
            {
                bytes = [.. stored];
                return true;
            }
            bytes = [];
            return false;
        }

        public void Remove(string attachmentId) => _entries.Remove(attachmentId);
    }

    private sealed class CountingAttachmentStore(IAttachmentStore inner) : IAttachmentStore
    {
        public int ReadCount { get; private set; }
        public int ExistsCount { get; private set; }
        public void ResetCounts()
        {
            ReadCount = 0;
            ExistsCount = 0;
        }

        public ImageAttachmentRef Put(byte[] bytes, string mediaType, int width, int height, string? name = null) => inner.Put(bytes, mediaType, width, height, name);
        public StoredAttachment PutBytes(byte[] bytes) => inner.PutBytes(bytes);
        public string? TryResolveReadPath(string attachmentId) => inner.TryResolveReadPath(attachmentId);
        public bool Exists(string attachmentId)
        {
            ExistsCount += 1;
            return inner.Exists(attachmentId);
        }
        public bool TryRead(string attachmentId, out byte[] bytes)
        {
            ReadCount += 1;
            return inner.TryRead(attachmentId, out bytes);
        }
    }

    private sealed class CancelOnDisposeStringContent(string content, Action onDispose)
        : StringContent(content, Encoding.UTF8, "application/json")
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                onDispose();
            base.Dispose(disposing);
        }
    }

    private sealed class PathOnlyAttachmentStore(IAttachmentStore inner, string fallbackMissingRoot) : IAttachmentStore
    {
        public int ReadCount { get; private set; }
        public ImageAttachmentRef Put(byte[] bytes, string mediaType, int width, int height, string? name = null) => inner.Put(bytes, mediaType, width, height, name);
        public StoredAttachment PutBytes(byte[] bytes) => inner.PutBytes(bytes);
        public string? TryResolveReadPath(string attachmentId) => inner.TryResolveReadPath(attachmentId) ?? Path.Combine(fallbackMissingRoot, "absent", attachmentId);
        public bool TryRead(string attachmentId, out byte[] bytes)
        {
            ReadCount += 1;
            return inner.TryRead(attachmentId, out bytes);
        }
    }

    private sealed class FaultingReadContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => Task.FromException(new IOException("simulated body stream disconnect"));
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => Task.FromException(new IOException("simulated body stream disconnect"));
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.FromException<Stream>(new IOException("simulated body stream disconnect"));
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }

    private sealed class TrackingDisposableContent(Action onDispose) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) => await Task.CompletedTask;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
            => Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ContinueWith<Stream>(_ => Stream.Null, cancellationToken);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing)
        {
            onDispose();
            base.Dispose(disposing);
        }
    }

    private static DeepSeekAdapter CreateTestAdapter(
        HttpMessageHandler handler,
        DeepSeekImageBudgetOptions? imageBudgets = null,
        ProviderFileStore? fileStore = null,
        int uploadTimeoutMs = 5_000,
        long streamIdleTimeoutMs = DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
        int uploadConcurrency = ProviderFilePolicy.DefaultUploadConcurrency,
        string modelId = "vision",
        IReadOnlyList<string>? modalities = null)
    {
        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid/anthropic",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec(modelId)],
            new DeepSeekModelListing([new DeepSeekListedModel(modelId, InputModalities: modalities ?? ["text", "image"])]),
            streamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"),
            ImageBudgetsOverride: imageBudgets,
            FilePolicyOverride: new ProviderFilePolicy(UploadConcurrency: uploadConcurrency, UploadTimeoutMs: uploadTimeoutMs, UploadRetryDelayMs: 5));
        return new DeepSeekAdapter("deepseek", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("test-key", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "test-user",
            HttpClient = new HttpClient(handler),
            FileStore = fileStore,
        });
    }
}
