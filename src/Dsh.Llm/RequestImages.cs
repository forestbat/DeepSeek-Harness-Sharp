using System.Text;

namespace Dsh.Llm;

public enum ImageBudgetRepresentation
{
    Raw,
    Base64,
}

public sealed record ImageRequestBudget(
    ImageBudgetRepresentation Representation,
    long? MaxBytes = null,
    int? MaxImages = null,
    long ByteQuantum = 1,
    int CountQuantum = 1);

/** Shared depth-first image traversal and offload placeholders for request projections and budgets. */
public static class OffloadedImages
{
    private const int DigestPrefixLength = 8;

    public static bool HasAnyImage(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ImageBlock)
                return true;
            if (block is ToolResultBlock result && HasAnyImage(result.Content))
                return true;
        }
        return false;
    }

    public static IEnumerable<ImageBlock> EnumerateImages(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ImageBlock image)
                yield return image;
            else if (block is ToolResultBlock result)
            {
                foreach (var nested in EnumerateImages(result.Content))
                    yield return nested;
            }
        }
    }

    public static IEnumerable<ImageBlock> EnumerateRetainedImages(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var image in EnumerateImages(blocks))
        {
            if (!image.Offloaded)
                yield return image;
        }
    }

    public static string OmittedText(ImageAttachmentRef attachment, string? readOnlyPath = null)
    {
        var digest = DigestPrefix(attachment.AttachmentId);
        var label = string.IsNullOrWhiteSpace(attachment.Name) ? $"image {digest}" : $"image \"{attachment.Name}\"";
        var identity = $"image omitted to fit request image limits; {label} ({attachment.MediaType}, {attachment.Bytes} bytes, {attachment.Width}x{attachment.Height}px, sha256:{digest}).";
        if (string.IsNullOrWhiteSpace(readOnlyPath))
            return $"[{identity} No local image path is available; ask the user to attach it again if needed.]";
        return $"[{identity} Read-only copy saved at \"{readOnlyPath}\". Copy to a writable path before editing.]";
    }

    public static GenerateOptions Project(GenerateOptions options, Func<ImageAttachmentRef, string?>? resolveReadPath = null)
    {
        List<Message>? projected = null;
        for (var i = 0; i < options.Messages.Count; i++)
        {
            var message = options.Messages[i];
            if (!ContainsOffloadedImage(message.Content))
            {
                projected?.Add(message);
                continue;
            }
            if (projected is null)
            {
                projected = new List<Message>(options.Messages.Count);
                for (var j = 0; j < i; j++)
                    projected.Add(options.Messages[j]);
            }
            projected.Add(message with { Content = ReplaceOffloaded(message.Content, resolveReadPath) });
        }
        return projected is null ? options : options.WithMessages(projected);
    }

    private static bool ContainsOffloadedImage(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            if (block is ImageBlock { Offloaded: true })
                return true;
            if (block is ToolResultBlock result && ContainsOffloadedImage(result.Content))
                return true;
        }
        return false;
    }

    private static IReadOnlyList<ContentBlock> ReplaceOffloaded(
        IReadOnlyList<ContentBlock> blocks,
        Func<ImageAttachmentRef, string?>? resolveReadPath)
        =>
        [
            .. blocks.Select(block => block switch
            {
                ImageBlock { Offloaded: true } image => new TextBlock(OmittedText(image.Attachment, resolveReadPath?.Invoke(image.Attachment))),
                ToolResultBlock result when EnumerateImages(result.Content).Any(image => image.Offloaded)
                    => result with { Content = ReplaceOffloaded(result.Content, resolveReadPath) },
                _ => block,
            }),
        ];

    internal static string DigestPrefix(string attachmentId)
    {
        var raw = attachmentId.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? attachmentId["sha256:".Length..]
            : attachmentId;
        return raw[..Math.Min(DigestPrefixLength, raw.Length)];
    }
}

/** Deterministic per-request image collection and budget-overflow calculation. */
public static class RequestImageBudgets
{
    public static long Base64Length(long rawBytes)
        => rawBytes <= 0 ? 0 : ((rawBytes + 2) / 3) * 4;

    public static IReadOnlyList<ImageAttachmentRef> CollectUniqueRefs(IReadOnlyList<Message> messages)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var refs = new List<ImageAttachmentRef>();
        foreach (var message in messages)
        {
            foreach (var image in OffloadedImages.EnumerateRetainedImages(message.Content))
            {
                if (seen.Add(image.Attachment.AttachmentId))
                    refs.Add(image.Attachment);
            }
        }
        return refs;
    }

    public static int RequiredOffloadCount(
        IReadOnlyList<Message> messages,
        ImageRequestBudget budget,
        Func<ImageAttachmentRef, long> bytesOf)
    {
        var lengths = new List<long>();
        foreach (var message in messages)
        {
            foreach (var image in OffloadedImages.EnumerateRetainedImages(message.Content))
            {
                var raw = bytesOf(image.Attachment);
                lengths.Add(budget.Representation == ImageBudgetRepresentation.Base64 ? Base64Length(raw) : raw);
            }
        }
        return OffloadedPrefixCount(lengths, budget);
    }

    public static LlmFailure? CheckBudget(
        IReadOnlyList<Message> messages,
        ImageRequestBudget budget,
        Func<ImageAttachmentRef, long> bytesOf,
        string overflowMessage)
    {
        var count = RequiredOffloadCount(messages, budget, bytesOf);
        if (count == 0)
            return null;
        return new LlmFailure(
            $"{overflowMessage}; {count} more oldest occurrence(s) must be offloaded.",
            LlmFailureCodes.ImageOffloadRequired,
            OffloadImages: count);
    }

    private static int OffloadedPrefixCount(IReadOnlyList<long> lengths, ImageRequestBudget budget)
    {
        var total = 0L;
        foreach (var length in lengths)
            total += length;
        var excessCount = budget.MaxImages is { } maxImages ? Math.Max(0, lengths.Count - maxImages) : 0;
        var excessBytes = budget.MaxBytes is { } maxBytes ? Math.Max(0L, total - maxBytes) : 0L;
        if (excessCount == 0 && excessBytes == 0)
            return 0;

        var countQuantum = Math.Max(1, budget.CountQuantum);
        var byteQuantum = Math.Max(1L, budget.ByteQuantum);
        var removeCount = excessCount == 0 ? 0 : ((excessCount + countQuantum - 1) / countQuantum) * countQuantum;
        var removeBytes = excessBytes == 0 ? 0L : ((excessBytes + byteQuantum - 1) / byteQuantum) * byteQuantum;

        var count = 0;
        var removedBytes = 0L;
        foreach (var imageBytes in lengths)
        {
            var byteTargetMet = removeBytes == 0 || removedBytes >= removeBytes;
            if (count >= removeCount && byteTargetMet)
                break;
            removedBytes += imageBytes;
            count += 1;
        }
        return count;
    }
}
