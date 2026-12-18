namespace Dsh.Llm.DeepSeek;

internal sealed record DeepSeekPreparedImages(
    GenerateOptions Options,
    IReadOnlyList<ImageAttachmentRef> RetainedRefs,
    IReadOnlyDictionary<string, byte[]> BytesByAttachmentId);

/** DeepSeek Messages image budgets, offload validation, and inline base64 budget enforcement. */
public static class DeepSeekImageLimits
{
    public const long DefaultMaxRequestFilesBytes = 128L * 1024 * 1024;
    public const long DefaultMaxInlineRequestImageBytes = 20L * 1024 * 1024;
    public const int DefaultMaxImagesPerRequest = 600;
    public const long DefaultImageOffloadByteQuantum = 64L * 1024 * 1024;
    public const long DefaultInlineImageOffloadByteQuantum = 10L * 1024 * 1024;
    public const int DefaultImageOffloadCountQuantum = 20;
}

public sealed record DeepSeekImageBudgetOptions(
    long MaxRequestFilesBytes = DeepSeekImageLimits.DefaultMaxRequestFilesBytes,
    long MaxInlineRequestImageBytes = DeepSeekImageLimits.DefaultMaxInlineRequestImageBytes,
    int MaxImagesPerRequest = DeepSeekImageLimits.DefaultMaxImagesPerRequest,
    long ImageOffloadByteQuantum = DeepSeekImageLimits.DefaultImageOffloadByteQuantum,
    long InlineImageOffloadByteQuantum = DeepSeekImageLimits.DefaultInlineImageOffloadByteQuantum,
    int ImageOffloadCountQuantum = DeepSeekImageLimits.DefaultImageOffloadCountQuantum);

internal static class DeepSeekImages
{
    private const string UnsupportedContentCode = "UNSUPPORTED_CONTENT";
    private const string ImageModality = "image";

    public static DeepSeekPreparedImages Prepare(
        GenerateOptions options,
        DeepSeekConnectionOptions connection,
        IReadOnlyList<string> inputModalities,
        Func<ImageAttachmentRef, string?>? resolveReadPath = null)
    {
        var projected = OffloadedImages.Project(options, resolveReadPath);
        var refs = RequestImageBudgets.CollectUniqueRefs(projected.Messages);
        if (refs.Count == 0)
            return new DeepSeekPreparedImages(projected, [], new Dictionary<string, byte[]>(StringComparer.Ordinal));

        if (!inputModalities.Contains(ImageModality, StringComparer.Ordinal))
        {
            throw new LlmException(new LlmFailure(
                $"DeepSeek model \"{options.Model}\" does not accept image input.",
                UnsupportedContentCode));
        }
        if (projected.Messages.Any(message => message.Role != MessageRole.User && OffloadedImages.HasAnyImage(message.Content)))
        {
            throw new LlmException(new LlmFailure(
                "DeepSeek Messages supports images only in user messages and tool results.",
                UnsupportedContentCode));
        }

        var resolved = new Dictionary<string, byte[]>(refs.Count, StringComparer.Ordinal);
        foreach (var attachment in refs)
        {
            var data = AttachmentResolution.Resolve(projected, attachment);
            if (data.Length > ImageAttachments.MaxBytes)
            {
                throw new LlmException(new LlmFailure(
                    $"Image \"{attachment.Name ?? attachment.AttachmentId}\" exceeds the {ImageAttachments.MaxBytes / (1024 * 1024)} MiB per-image limit.",
                    LlmFailureCodes.InvalidRequest));
            }
            resolved[attachment.AttachmentId] = data.ToArray();
        }

        var rawBudget = new ImageRequestBudget(
            ImageBudgetRepresentation.Raw,
            connection.ImageBudgets.MaxRequestFilesBytes,
            connection.ImageBudgets.MaxImagesPerRequest,
            connection.ImageBudgets.ImageOffloadByteQuantum,
            connection.ImageBudgets.ImageOffloadCountQuantum);
        var failure = RequestImageBudgets.CheckBudget(
            projected.Messages,
            rawBudget,
            attachment => resolved[attachment.AttachmentId].Length,
            "DeepSeek Messages raw request images exceed the route budget");
        if (failure is not null)
            throw new LlmException(failure);

        return new DeepSeekPreparedImages(projected, refs, resolved);
    }

    public static void EnsureInlineBudget(
        GenerateOptions options,
        DeepSeekConnectionOptions connection,
        IReadOnlyDictionary<string, byte[]> bytesByAttachmentId)
    {
        var inlineBudget = new ImageRequestBudget(
            ImageBudgetRepresentation.Base64,
            connection.ImageBudgets.MaxInlineRequestImageBytes,
            connection.ImageBudgets.MaxImagesPerRequest,
            connection.ImageBudgets.InlineImageOffloadByteQuantum,
            connection.ImageBudgets.ImageOffloadCountQuantum);
        var failure = RequestImageBudgets.CheckBudget(
            options.Messages,
            inlineBudget,
            attachment => bytesByAttachmentId[attachment.AttachmentId].Length,
            "DeepSeek Messages base64 request images exceed the route budget");
        if (failure is not null)
            throw new LlmException(failure);
    }
}
