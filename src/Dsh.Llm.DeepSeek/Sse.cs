using System.Runtime.CompilerServices;
using System.Text;

namespace Dsh.Llm.DeepSeek;

public sealed record SseFrame(string Event, string Data);

/**
 * Parses Server-Sent Events into named frames and detects truncated Messages streams.
 */
public static class SseParser
{
    public const string MessageStopEvent = "message_stop";

    public static async IAsyncEnumerable<SseFrame> Parse(
        Stream stream,
        Action<string>? onComment = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var eventName = "";
        var dataLines = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                throw new LlmException(new LlmFailure(
                    $"DeepSeek Messages SSE stream ended before {MessageStopEvent}",
                    LlmFailureCodes.StreamClosed));
            }
            if (line.Length == 0)
            {
                if (dataLines.Length == 0 && eventName.Length == 0)
                    continue;
                var frame = new SseFrame(eventName, dataLines.ToString());
                eventName = "";
                dataLines.Clear();
                yield return frame;
                continue;
            }
            if (line[0] == ':')
            {
                onComment?.Invoke(line[1..].TrimStart());
                continue;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = StripFieldValue(line, "event:");
                continue;
            }
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = StripFieldValue(line, "data:");
                if (dataLines.Length > 0)
                    dataLines.Append('\n');
                dataLines.Append(value);
            }
        }
    }

    private static string StripFieldValue(string line, string prefix)
    {
        var value = line[prefix.Length..];
        return value.StartsWith(' ') ? value[1..] : value;
    }
}
