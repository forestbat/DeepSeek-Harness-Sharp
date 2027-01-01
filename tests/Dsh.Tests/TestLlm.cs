using System.Runtime.CompilerServices;
using Dsh.Llm;

namespace Dsh.Tests;

/** 脚本化的 LlmAdapter: 按顺序吐出预置的响应流, 记下收到的请求, 首个请求到达时置位 FirstRequest。 */
internal sealed class ScriptedLlmAdapter : LlmAdapter
{
    private readonly Queue<Func<GenerateOptions, Task<IReadOnlyList<StreamChunk>>>> _script = new();
    private readonly IReadOnlyList<string> _models;
    private readonly LlmModelReasoningInfo? _reasoning;
    private readonly int? _contextWindow;
    private readonly Func<GenerateOptions, IReadOnlyList<StreamChunk>>? _respond;

    public ScriptedLlmAdapter(
        string provider,
        IEnumerable<Func<GenerateOptions, IReadOnlyList<StreamChunk>>>? script = null,
        IReadOnlyList<string>? models = null,
        LlmModelReasoningInfo? reasoning = null,
        int? contextWindow = null,
        Func<GenerateOptions, IReadOnlyList<StreamChunk>>? respond = null)
    {
        ProviderInfo = new LlmProviderInfo(provider, provider);
        _models = models ?? [];
        _reasoning = reasoning;
        _contextWindow = contextWindow;
        _respond = respond;
        foreach (var response in script ?? [])
            _script.Enqueue(options => Task.FromResult(response(options)));
    }

    public List<GenerateOptions> Requests { get; } = [];
    public TaskCompletionSource FirstRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public override LlmProviderInfo ProviderInfo { get; }
    public override ResolvedRetryPolicy ProviderRetryPolicy => ResolvedRetryPolicy.Resolve(null, "test");

    public void Then(IReadOnlyList<StreamChunk> response) => _script.Enqueue(_ => Task.FromResult(response));

    public void Then(Func<Task<IReadOnlyList<StreamChunk>>> response) => _script.Enqueue(_ => response());

    public void Then(Func<GenerateOptions, IReadOnlyList<StreamChunk>> response)
        => _script.Enqueue(options => Task.FromResult(response(options)));

    public override IReadOnlyList<LlmModelInfo> ListModels()
        => [.. _models.Select(model => new LlmModelInfo(ProviderInfo.Id, model, model))];

    public override LlmResolvedModelInfo ResolveModel(string model)
        => new(ProviderInfo.Id, model, model, ContextWindow: _contextWindow, Reasoning: _reasoning);

    public override IAsyncEnumerable<StreamChunk> Stream(GenerateOptions options, CancellationToken cancellationToken)
    {
        Requests.Add(options);
        FirstRequest.TrySetResult();
        if (_script.Count > 0)
            return Yield(options, _script.Dequeue(), cancellationToken);
        if (_respond is not null)
            return Yield(options, current => Task.FromResult(_respond(current)), cancellationToken);
        throw new InvalidOperationException("scripted adapter: no scripted response left");
    }

    private static async IAsyncEnumerable<StreamChunk> Yield(GenerateOptions options,
        Func<GenerateOptions, Task<IReadOnlyList<StreamChunk>>> response,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var chunk in await response(options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return chunk;
            await Task.Yield();
        }
    }
}

/** 脚本化 adapter 常用的响应流: 一段纯文本回答、一次工具调用。 */
internal static class TestLlm
{
    internal static IReadOnlyList<StreamChunk> TextAnswer(string text) =>
    [
        new StreamChunk.BlockStart(0, "text"),
        new StreamChunk.TextDelta(0, text),
        new StreamChunk.BlockEnd(0, new TextBlock(text)),
        new StreamChunk.Finish(new FinishReason.Stop()),
    ];

    internal static IReadOnlyList<StreamChunk> ToolCallAnswer(string callId, string name, string arguments) =>
    [
        new StreamChunk.ToolCallDelta(0, ToolCallId.Create(callId), name, arguments),
        new StreamChunk.Finish(new FinishReason.ToolCalls()),
    ];
}
