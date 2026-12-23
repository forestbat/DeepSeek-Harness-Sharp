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

    private static byte[] ValidPngBytes(int totalBytes = 64)
    {
        var bytes = new byte[Math.Max(16, totalBytes)];
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        return bytes;
    }

    private static ImageAttachmentRef FakeImageRef(string seed, long bytes, int width = 100, int height = 100, string? name = null)
        => new(new string(seed[0], 64), "image/png", bytes, width, height, name);

    [Fact]
    public void AttachmentStore_AllowsImagesUpTo32MiB_AndRejectsLarger()
    {
        Assert.Equal(32 * 1024 * 1024, ImageAttachments.MaxBytes);

        var ctx = new Context();
        var store = new FileAttachmentStore(ctx, Path.Combine(_root, "attachments"));
        var over5MiB = ValidPngBytes(6 * 1024 * 1024);
        var stored = store.Put(over5MiB, "image/png", 800, 600, "large.png");
        Assert.Equal(over5MiB.Length, stored.Bytes);
        Assert.True(File.Exists(store.TryResolveReadPath(stored.AttachmentId)));

        var over32MiB = ValidPngBytes(32 * 1024 * 1024 + 1);
        Assert.Throws<ArgumentException>(() => store.Put(over32MiB, "image/png", 800, 600, "huge.png"));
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
            .Select(i => new ImageAttachmentRef($"{i:x64}"[^64..].PadLeft(64, 'a'), "image/png", miB, 10, 10))
            .ToList();
        // Ensure distinct attachment ids
        refs = [.. Enumerable.Range(0, 129).Select(i => new ImageAttachmentRef($"{i:D64}", "image/png", miB, 10, 10))];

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
        var png = ValidPngBytes(16);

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
        var bytes = ValidPngBytes(32);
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
        var deleted = await store2.ReclaimOldestOwnedAsync(connection, policy, 10, TestContext.Current.CancellationToken);
        Assert.True(deleted > 0);
        Assert.DoesNotContain("old_dsh", File.ReadAllText(indexPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeepSeekAdapter_UploadsFiles_RecoversStaleFileIdOnce_AndFallsBackInline()
    {
        var bytes = ValidPngBytes(32);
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
                return OkSseResponse();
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
            return OkSseResponse();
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
            return OkSseResponse();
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
            return OkSseResponse();
        });

        using var reg = llm.RegisterAdapter(["deepseek"], CreateTestAdapter(handler, smallBudget));
        var sessionId = SessionId.Create("offload-agent-test");
        var handle = await agents.Create(
            new CreateAgentOptions(sessionId, null, new AgentOptions("deepseek", "vision")),
            TestContext.Current.CancellationToken);
        var agent = (AgentLoopAgent)handle.Agent;
        var session = agent.Session;

        var img1 = store.Put(ValidPngBytes(30), "image/png", 10, 10, "first.png");
        var img2 = store.Put(ValidPngBytes(30), "image/png", 10, 10, "second.png");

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

        // Corrupt fold_meta (negative seq/index and duplicate out-of-order entries) must sanitize rather than crash DeriveEventMessage
        var corruptSnapshot = new SurfaceFoldSnapshot(
            [3],
            LogLength: 5,
            TotalEvents: 5,
            ReplaceGeneration: 2,
            OffloadedImages: [new ImageOffloadTarget(-1, [0]), new ImageOffloadTarget(3, [0, -2, 0])]);
        var manager = new Surface.Manager(() => stored, adopted: corruptSnapshot);
        Assert.Equal([0], manager.OffloadedIndexesFor(3));
        Assert.Null(manager.OffloadedIndexesFor(99));
    }

    private static DeepSeekAdapter CreateTestAdapter(
        HttpMessageHandler handler,
        DeepSeekImageBudgetOptions? imageBudgets = null,
        ProviderFileStore? fileStore = null,
        int uploadTimeoutMs = 5_000)
    {
        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid/anthropic",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec("vision")],
            new DeepSeekModelListing([new DeepSeekListedModel("vision", InputModalities: ["text", "image"])]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"),
            ImageBudgetsOverride: imageBudgets,
            FilePolicyOverride: new ProviderFilePolicy(UploadTimeoutMs: uploadTimeoutMs, UploadRetryDelayMs: 5));
        return new DeepSeekAdapter("deepseek", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("test-key", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "test-user",
            HttpClient = new HttpClient(handler),
            FileStore = fileStore,
        });
    }

    private static HttpResponseMessage OkSseResponse()
    {
        const string sse = """
            event: message_start
            data: {"type":"message_start","message":{"usage":{"input_tokens":1,"output_tokens":0}}}

            event: content_block_start
            data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":"ok"}}

            event: content_block_stop
            data: {"type":"content_block_stop","index":0}

            event: message_delta
            data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}

            event: message_stop
            data: {"type":"message_stop"}

            """;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{sse}\n", Encoding.UTF8, "text/event-stream"),
        };
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => respond(request, cancellationToken);
    }
}
