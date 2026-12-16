using System.Runtime.CompilerServices;
using System.Text;

namespace Dsh.Llm.DeepSeek;

public sealed record SseFrame(string Event, string Data);

/**
 * Parses Server-Sent Events into named frames and pulses activity on incoming lines.
 */
public static class SseParser
{
    public static async IAsyncEnumerable<SseFrame> Parse(
        Stream stream,
        Action? onActivity = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var eventName = "";
        var dataLines = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                yield break;
            onActivity?.Invoke();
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
                continue;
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
