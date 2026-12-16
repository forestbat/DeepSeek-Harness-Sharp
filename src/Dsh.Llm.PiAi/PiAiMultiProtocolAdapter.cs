using System.Runtime.CompilerServices;

namespace Dsh.Llm.PiAi;

/** Routes requests across protocol-specific child adapters (e.g. Copilot Claude vs GPT vs Gemini models). */
internal sealed class PiAiMultiProtocolAdapter(
    string providerId,
    string displayName,
    Func<string, LlmAdapter> selectAdapter,
    Action<GenerateOptions>? beforeStream = null,
    params LlmAdapter[] allChildren) : LlmAdapter
{
    public override LlmProviderInfo ProviderInfo { get; } = new(providerId, displayName);

    public override ResolvedRetryPolicy ProviderRetryPolicy { get; } = ResolvedRetryPolicy.Resolve(null, "openai-compatible");

    public override IReadOnlyList<LlmModelInfo> ListModels()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<LlmModelInfo>();
        foreach (var child in allChildren)
        {
            foreach (var model in child.ListModels())
            {
                if (seen.Add(model.Id))
                    merged.Add(model);
            }
        }
        return merged;
    }

    public override LlmResolvedModelInfo? ResolveModel(string model)
        => selectAdapter(model).ResolveModel(model);

    public override Task<int?> ProbeContextWindowAsync(string model, CancellationToken cancellationToken)
        => selectAdapter(model).ProbeContextWindowAsync(model, cancellationToken);

    public override async IAsyncEnumerable<StreamChunk> Stream(
        GenerateOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        beforeStream?.Invoke(options);
        var child = selectAdapter(options.Model);
        await foreach (var chunk in child.Stream(options, cancellationToken).ConfigureAwait(false))
            yield return chunk;
    }
}
