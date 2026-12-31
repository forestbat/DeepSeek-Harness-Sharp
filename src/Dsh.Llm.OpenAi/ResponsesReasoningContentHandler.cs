using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.OpenAi;

/**
 * OpenRouter Responses API 的明文思维链回放补齐: OpenRouter 返回 reasoning item 时把文本放在 content[].reasoning_text,
 * summary 为空且没有 encrypted_content; MEAI 回放时只写 summary[].summary_text, OpenRouter 会忽略它。
 * 对没有加密凭据的 reasoning item, 把 summary 文本补进 content[].reasoning_text, 让上游重新拿到历史思维链。
 * 其它 Responses 端点(如 deepseek-ly 的 new-api)保持原样, 避免重复携带同一段思维链。
 */
internal sealed class ResponsesReasoningContentHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.Content is not null)
            await AddReasoningContentAsync(request, cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AddReasoningContentAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var original = await request.Content!.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        if (original.Length == 0)
            return;
        JsonObject? body;
        try
        {
            body = JsonNode.Parse(original) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }
        if (body?["input"] is not JsonArray input)
            return;
        var changed = false;
        foreach (var item in input.OfType<JsonObject>())
        {
            if (!string.Equals(item["type"]?.GetValue<string>(), "reasoning", StringComparison.Ordinal)
                || item.ContainsKey("encrypted_content")
                || item["content"] is JsonArray { Count: > 0 }
                || item["summary"] is not JsonArray summary)
                continue;
            var text = string.Concat(summary
                .OfType<JsonObject>()
                .Where(part => part["type"]?.GetValue<string>() == "summary_text")
                .Select(part => part["text"]?.GetValue<string>() ?? ""));
            if (text.Length == 0)
                continue;
            item["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "reasoning_text",
                ["text"] = text,
            });
            changed = true;
        }
        if (changed)
            JsonRequestContent.Replace(request, body);
    }
}
