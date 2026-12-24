using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Llm.DeepSeek;
using Dsh.Runtime;
using Message = Dsh.Llm.Message;

namespace Dsh.Tests;

public sealed class AttachmentTests : IDisposable
{
    private const string VisionModel = "vision-model";
    private const string TextOnlyModel = "text-model";

    private readonly Context _ctx = new();
    private readonly string _home = Path.Combine(Path.GetTempPath(), $"dsh-attachments-{Guid.NewGuid():N}");
    private readonly FileAttachmentStore _store;

    public AttachmentTests()
    {
        Directory.CreateDirectory(_home);
        _store = new FileAttachmentStore(_ctx, Path.Combine(_home, "attachments"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_home, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    internal static byte[] PngBytes(int totalBytes = 12)
    {
        var bytes = new byte[Math.Max(12, totalBytes)];
        bytes[0] = 0x89;
        bytes[1] = 0x50;
        bytes[2] = 0x4E;
        bytes[3] = 0x47;
        bytes[4] = 0x0D;
        bytes[5] = 0x0A;
        bytes[6] = 0x1A;
        bytes[7] = 0x0A;
        bytes[9] = 0x01;
        bytes[10] = 0x02;
        bytes[11] = 0x03;
        return bytes;
    }

    [Fact]
    public void Put_IsContentAddressedAndRoundTrips()
    {
        var bytes = PngBytes();
        var first = _store.Put(bytes, "image/png", 4, 2, "shot.png");
        var second = _store.Put(bytes, "image/png", 4, 2, "shot.png");

        Assert.Equal(first.AttachmentId, second.AttachmentId);
        Assert.Equal(bytes.Length, first.Bytes);
        Assert.Equal("image/png", first.MediaType);
        Assert.True(_store.TryRead(first.AttachmentId, out var read));
        Assert.Equal(bytes, read);
    }

    [Fact]
    public void Put_RejectsNonImageBytes()
        => Assert.Throws<ArgumentException>(() => _store.Put([0x00, 0x01, 0x02, 0x03], "image/png", 1, 1));

    [Fact]
    public void TryRead_RejectsMalformedIds()
    {
        Assert.False(_store.TryRead($"{new string('a', 60)}..", out _));
        Assert.False(_store.TryRead("../../etc/passwd", out _));
        Assert.False(_store.TryRead(new string('a', 64), out _));
    }

    [Fact]
    public void Sniff_DetectsPngAndRejectsUnknown()
    {
        Assert.Equal("image/png", ImageAttachments.Sniff(PngBytes()));
        Assert.Null(ImageAttachments.Sniff([0, 1, 2, 3]));
    }

    [Fact]
    public void DeepSeek_ResolvesLazyAttachmentStore_ThroughRequestPath()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1);
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-v4-flash",
            Messages =
            [
                new Message
                {
                    Id = MessageFactory.NewId(),
                    Role = MessageRole.User,
                    Content = [new ImageBlock(reference)],
                },
            ],
            AttachmentStore = _store,
        };

        var wire = WireSerialize.SerializeMessages(options);
        var node = JsonNode.Parse(JsonSerializer.Serialize(wire[0], DeepSeekWireJsonContext.Default.WireMessage))!;
        var content = node["content"]!.AsArray();

        Assert.Equal("image", content[0]!["type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(bytes), content[0]!["source"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public void DeepSeek_SerializesImageAsDataUrlPart()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1);
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-v4-flash",
            Messages =
            [
                new Message
                {
                    Id = MessageFactory.NewId(),
                    Role = MessageRole.User,
                    Content = [new TextBlock("what is this"), new ImageBlock(reference)],
                },
            ],
            Attachments = new Dictionary<string, byte[]> { [reference.AttachmentId] = bytes },
        };

        var wire = WireSerialize.SerializeMessages(options);
        var node = JsonNode.Parse(JsonSerializer.Serialize(wire[0], DeepSeekWireJsonContext.Default.WireMessage))!;
        var content = node["content"]!.AsArray();

        Assert.Equal("text", content[0]!["type"]!.GetValue<string>());
        Assert.Equal("image", content[1]!["type"]!.GetValue<string>());
        Assert.Equal("base64", content[1]!["source"]!["type"]!.GetValue<string>());
        Assert.Equal("image/png", content[1]!["source"]!["media_type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(bytes), content[1]!["source"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public void DeepSeek_SerializesToolResultImagesInline()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1);
        var options = ToolResultImageOptions("deepseek-flash", reference, bytes);

        var wire = WireSerialize.SerializeMessages(options)
            .Select(message => JsonNode.Parse(JsonSerializer.Serialize(message, DeepSeekWireJsonContext.Default.WireMessage))!)
            .ToList();

        Assert.Equal(["user", "assistant", "user"], wire.Select(message => message["role"]!.GetValue<string>()));
        var results = wire[2]["content"]!.AsArray();
        Assert.Equal("tool_result", results[0]!["type"]!.GetValue<string>());
        Assert.Equal("call_1", results[0]!["tool_use_id"]!.GetValue<string>());
        var inner = results[0]!["content"]!.AsArray();
        Assert.Equal("envelope", inner[0]!["text"]!.GetValue<string>());
        Assert.Equal("image", inner[1]!["type"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(bytes), inner[1]!["source"]!["data"]!.GetValue<string>());
    }

    [Fact]
    public async Task DeepSeek_VisionModelSendsToolResultImages()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1);
        var handler = new DeepSeekCapture();

        await foreach (var _ in DeepSeekAdapterFor(handler).Stream(ToolResultImageOptions(VisionModel, reference, bytes), CancellationToken.None))
        {
        }

        Assert.Contains("\"base64\"", handler.Body);
    }

    [Fact]
    public async Task DeepSeek_TextOnlyModelRejectsImagesNestedInToolResults()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1);
        var handler = new DeepSeekCapture();

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in DeepSeekAdapterFor(handler).Stream(ToolResultImageOptions(TextOnlyModel, reference, bytes), CancellationToken.None))
            {
            }
        });

        Assert.Equal("UNSUPPORTED_CONTENT", error.Failure.Code);
        Assert.Null(handler.Body);
    }

    [Fact]
    public async Task Runtime_SendsPastedImagesToTextOnlyModelAsOmittedText()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1, "shot.png");
        var handler = new DeepSeekCapture();
        var llm = new LlmRuntime(_ctx);
        using var registration = llm.RegisterAdapter(["deepseek-official"], DeepSeekAdapterFor(handler));
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = TextOnlyModel,
            Messages = [MessageFactory.CreateUserMessage([new TextBlock("what is this"), new ImageBlock(reference)])],
            Purpose = GeneratePurpose.Compaction,
            Attachments = new Dictionary<string, byte[]> { [reference.AttachmentId] = bytes },
        };

        var chunks = new List<StreamChunk>();
        await foreach (var chunk in llm.Stream(options))
            chunks.Add(chunk);

        Assert.DoesNotContain(chunks, chunk => chunk is StreamChunk.Finish { Reason: FinishReason.Error });
        Assert.DoesNotContain("\"base64\"", handler.Body);
        Assert.Contains(TextOnlyImages.OmittedText(reference), handler.Body);
        Assert.IsType<ImageBlock>(options.Messages[0].Content[1]);
    }

    /**
     * 模型目录(内置 Catalog)没写输入模态时, 以 models.dev 快照为准:
     * deepseek-v4-flash 在快照里是多模态的, 漏查会把用户贴的图换成 "无法看图" 的说明文字。
     */
    [Fact]
    public void ResolvedModalities_ComeFromTheCatalogSnapshot_WhenTheModelDoesNotDeclareThem()
    {
        var adapter = DeepSeekAdapterFor(new DeepSeekCapture());

        Assert.Contains("image", adapter.ResolveModel("deepseek-v4-flash").InputModalities!);

        // 快照里明确只有文本的模型必须保持纯文本。
        Assert.DoesNotContain("image", adapter.ResolveModel("deepseek-v4-pro").InputModalities!);
    }

    /** 目录里声明为多模态的 DeepSeek 模型, 粘贴的图片必须真的发到线上, 而不是被替换成说明文字。 */
    [Fact]
    public async Task Runtime_SendsPastedImagesToAModelTheSnapshotDeclaresMultimodal()
    {
        var bytes = PngBytes();
        var reference = _store.Put(bytes, "image/png", 1, 1, "shot.png");
        var handler = new DeepSeekCapture();
        var llm = new LlmRuntime(_ctx);
        using var registration = llm.RegisterAdapter(["deepseek-official"], DeepSeekAdapterFor(handler));
        var options = new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = "deepseek-v4-flash",
            Messages = [MessageFactory.CreateUserMessage([new TextBlock("what is this"), new ImageBlock(reference)])],
            Purpose = GeneratePurpose.Compaction,
            Attachments = new Dictionary<string, byte[]> { [reference.AttachmentId] = bytes },
        };

        await foreach (var _ in llm.Stream(options))
        {
        }

        Assert.Contains("\"base64\"", handler.Body);
        Assert.DoesNotContain(TextOnlyImages.OmittedText(reference), handler.Body);
    }

    private static GenerateOptions ToolResultImageOptions(string model, ImageAttachmentRef reference, byte[] bytes)
    {
        var callId = ToolCallId.Create("call_1");
        var parallelId = ToolCallId.Create("call_2");
        return new GenerateOptions
        {
            Provider = "deepseek-official",
            Model = model,
            Messages =
            [
                MessageFactory.CreateUserText("look"),
                MessageFactory.CreateAssistantMessage(
                    [new ToolCallBlock(callId, "read_image", """{"file_path":"a.png"}"""), new ToolCallBlock(parallelId, "bash", """{"command":"ls"}""")],
                    "deepseek-official",
                    model),
                MessageFactory.CreateToolResultMessage(callId, [new TextBlock("envelope"), new ImageBlock(reference)], false),
                MessageFactory.CreateToolResultMessage(parallelId, [new TextBlock("a.png")], false),
            ],
            Attachments = new Dictionary<string, byte[]> { [reference.AttachmentId] = bytes },
        };
    }

    private static DeepSeekAdapter DeepSeekAdapterFor(HttpMessageHandler handler)
    {
        var connection = new DeepSeekConnectionOptions(
            "https://example.invalid",
            "TEST_KEY",
            new RequestDefaults(),
            DeepSeekConnectionOptions.DefaultMaxTokens,
            DeepSeekConnectionOptions.DefaultContextWindowValue,
            [new ProviderModelSpec(VisionModel), new ProviderModelSpec(TextOnlyModel)],
            new DeepSeekModelListing(
            [
                new DeepSeekListedModel(VisionModel, InputModalities: ["text", "image"]),
                new DeepSeekListedModel(TextOnlyModel),
            ]),
            DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "test"));
        return new DeepSeekAdapter("deepseek-official", new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, _) => Task.FromResult(new LlmCredential("sk-test", LlmCredentialScheme.ApiKey)),
            ResolveUserId = () => "test-user",
            HttpClient = new HttpClient(handler),
        });
    }

    internal static HttpResponseMessage OkSseResponse()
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

    private sealed class DeepSeekCapture : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return OkSseResponse();
        }
    }

    [Fact]
    public void AttachmentResolution_ThrowsWhenBytesMissing()
    {
        var reference = new ImageAttachmentRef(new string('f', 64), "image/png", 10, 1, 1);
        var options = new GenerateOptions { Provider = "p", Model = "m", Messages = [] };

        Assert.Throws<LlmException>(() => AttachmentResolution.DataUrl(options, reference));
    }

    /**
     * 引用了、盘上却没有字节的图片: 请求期换成文本占位, 会话本身一个字都不改。
     * 以前这里是整条请求失败(ATTACHMENT_MISSING), 结果是这些会话再也发不出消息。
     */
    [Fact]
    public void MissingImagesAreReplacedWithTextInsteadOfFailingTheRequest()
    {
        var stored = new ImageAttachmentRef(new string('a', 64), "image/png", 10, 3, 2);
        var gone = new ImageAttachmentRef(new string('b', 64), "image/png", 10, 4, 5);
        var inToolResult = new ImageAttachmentRef(new string('c', 64), "image/jpeg", 12, 6, 7);
        var options = new GenerateOptions
        {
            Provider = "p",
            Model = "m",
            Messages =
            [
                MessageFactory.CreateUserMessage([new TextBlock("看图"), new ImageBlock(gone), new ImageBlock(stored)]),
                MessageFactory.CreateToolResultMessage(
                    ToolCallId.Create("call-1"), [new ImageBlock(inToolResult)], false),
            ],
            Attachments = new Dictionary<string, byte[]> { [stored.AttachmentId] = [1, 2, 3] },
        };
        var warnings = new List<string>();

        var projected = MissingImages.Project(options, warnings.Add);

        var texts = projected.Messages[0].Content.OfType<TextBlock>().Select(block => block.Text).ToList();
        Assert.Contains(texts, text => text.Contains("bytes are no longer stored", StringComparison.Ordinal)
            && text.Contains(gone.AttachmentId[..8], StringComparison.Ordinal));
        // 拿得到字节的那张仍然是图。
        Assert.Single(projected.Messages[0].Content.OfType<ImageBlock>());
        // 工具结果里的图同样处理。
        Assert.Empty(projected.Messages[1].Content.OfType<ToolResultBlock>()
            .SelectMany(result => result.Content).OfType<ImageBlock>());
        // 只告警一次, 且两条缺失都点名。
        var warning = Assert.Single(warnings);
        Assert.Contains(gone.AttachmentId, warning, StringComparison.Ordinal);
        Assert.Contains(inToolResult.AttachmentId, warning, StringComparison.Ordinal);
        // 原请求不被改写。
        Assert.Equal(3, options.Messages[0].Content.Count);
    }

    [Fact]
    public void MissingImagesLeavesACompleteRequestUntouched()
    {
        var stored = new ImageAttachmentRef(new string('a', 64), "image/png", 10, 3, 2);
        var options = new GenerateOptions
        {
            Provider = "p",
            Model = "m",
            Messages = [MessageFactory.CreateUserMessage([new ImageBlock(stored)])],
            Attachments = new Dictionary<string, byte[]> { [stored.AttachmentId] = [1, 2, 3] },
        };
        var warnings = new List<string>();

        Assert.Same(options, MissingImages.Project(options, warnings.Add));
        Assert.Empty(warnings);
    }
}
