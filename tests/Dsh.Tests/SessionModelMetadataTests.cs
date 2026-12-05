using System.Runtime.CompilerServices;
using System.Text.Json;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 远端宿主可能没有客户端的模型目录快照: 这时适配器认不出推理档位, `max` 这类选择会被拒。
 * 客户端随请求带来的元数据必须补上这个空缺, 而且只作用于带它的那个会话。
 */
public sealed class SessionModelMetadataTests
{
    private const string Relay = "relay";
    private const string Model = "deepseek-v4.1-flash-1017";

    [Fact]
    public async Task SessionMetadata_SuppliesReasoningTheAdapterDoesNotKnow()
    {
        var llm = new LlmRuntime(new Context());
        llm.RegisterAdapter([Relay], new RelayAdapter());
        var max = ReasoningEffortId.Create("max");

        var rejected = Assert.Throws<LlmException>(() =>
        {
            _ = llm.PrepareCall(new LlmCallConfig(Relay, Model, max), TestContext.Current.CancellationToken);
        });
        Assert.Equal("UNSUPPORTED_REASONING_EFFORT", rejected.Failure.Code);

        llm.RegisterSessionModelInfo("session-a", new LlmResolvedModelInfo(
            Relay, Model, Model, ContextWindow: 200_000, Reasoning: LlmModelReasoningInfo.FromIds(["low", "medium", "high", "max"])));

        var prepared = await llm.PrepareCall(
            new LlmCallConfig(Relay, Model, max),
            TestContext.Current.CancellationToken,
            sessionId: "session-a");
        Assert.Equal(max, prepared.Config.ReasoningEffort);
        Assert.Equal(200_000, prepared.ContextWindow);
        Assert.Equal(4, llm.ResolveModelInfo(Relay, Model, "session-a").Reasoning!.Efforts.Count);

        // 别的会话不受影响: 客户端带来的端点与档位不能泄漏给同一宿主上的其他会话。
        Assert.Throws<LlmException>(() =>
        {
            _ = llm.PrepareCall(
                new LlmCallConfig(Relay, Model, max),
                TestContext.Current.CancellationToken,
                sessionId: "session-b");
        });
        Assert.Null(llm.ResolveModelInfo(Relay, Model, "session-b").Reasoning);
    }

    [Fact]
    public void AdapterKnowledge_WinsOverSessionMetadata()
    {
        var llm = new LlmRuntime(new Context());
        llm.RegisterAdapter([Relay], new DeclaredAdapter());
        llm.RegisterSessionModelInfo("session-a", new LlmResolvedModelInfo(
            Relay, Model, Model, ContextWindow: 1, Reasoning: LlmModelReasoningInfo.FromIds(["low"])));

        var info = llm.ResolveModelInfo(Relay, Model, "session-a");
        Assert.Equal(100_000, info.ContextWindow);
        Assert.Single(info.Reasoning!.Efforts);
        Assert.Equal("high", info.Reasoning.Efforts[0].Id.Value);
    }

    [Fact]
    public void Route_RoundTripsModelMetadataThroughTheWireJson()
    {
        var request = new RemoteSessionRef("session-a", new RemoteModelRoute(
            Relay, Model, "max", new RemoteModelMetadata(["low", "max"], "max", 200_000, 8_192)));
        var json = JsonSerializer.Serialize(request, HostProtocolJsonContext.Default.RemoteSessionRef);
        var back = JsonSerializer.Deserialize(json, HostProtocolJsonContext.Default.RemoteSessionRef)!;
        Assert.Equal("max", back.Route!.ReasoningEffort);
        Assert.Equal(["low", "max"], back.Route.Metadata!.ReasoningEfforts);
        Assert.Equal("max", back.Route.Metadata.DefaultReasoningEffort);
        Assert.Equal(200_000, back.Route.Metadata.ContextWindow);
        Assert.Equal(8_192, back.Route.Metadata.MaxOutputTokens);
    }

    private sealed class RelayAdapter : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new(Relay, Relay);

        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        /** 目录里没有这个模型: 适配器不知道它支持哪些推理档位。 */
        public override LlmResolvedModelInfo ResolveModel(string model) => new(Relay, model, model);

        public override async IAsyncEnumerable<StreamChunk> Stream(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new StreamChunk.Finish(new FinishReason.Stop());
            await Task.CompletedTask;
        }
    }

    private sealed class DeclaredAdapter : LlmAdapter
    {
        public override LlmProviderInfo ProviderInfo { get; } = new(Relay, Relay);

        public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

        public override LlmResolvedModelInfo ResolveModel(string model)
            => new(Relay, model, model, ContextWindow: 100_000, Reasoning: LlmModelReasoningInfo.FromIds(["high"]));

        public override async IAsyncEnumerable<StreamChunk> Stream(
            GenerateOptions options,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return new StreamChunk.Finish(new FinishReason.Stop());
            await Task.CompletedTask;
        }
    }
}
