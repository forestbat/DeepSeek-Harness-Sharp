using System.Runtime.CompilerServices;
using System.Text;

namespace Dsh.Llm;

/** Single decoded Server-Sent Events frame carrying event type and concatenated data lines. */
public readonly record struct SseEventFrame(string EventName, string Data);

/** Shared async SSE line/frame decoder shared across Anthropic, Codex Responses, and Google streams. */
public static class SseFrameReader
{
    public static async IAsyncEnumerable<SseEventFrame> ReadAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var eventName = "";
        var data = new StringBuilder();
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                if (data.Length > 0)
                    yield return new SseEventFrame(eventName, data.ToString());
                yield break;
            }
            if (line.Length == 0)
            {
                if (data.Length == 0)
                    continue;
                var frame = new SseEventFrame(eventName, data.ToString());
                eventName = "";
                data.Clear();
                yield return frame;
                continue;
            }
            if (line[0] == ':')
                continue;
            if (line.StartsWith("event:", StringComparison.Ordinal))
                eventName = line["event:".Length..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line["data:".Length..];
                if (value.StartsWith(' '))
                    value = value[1..];
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(value);
            }
        }
    }
}
