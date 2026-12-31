using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Llm.OpenAi;

/** 把 provider 配置的 requestBody 深合并进 JSON 请求体, 供 OpenRouter 等需要顶层扩展字段的端点使用。 */
internal sealed class JsonRequestBodyHandler(HttpMessageHandler inner, JsonObject overrides) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.Content is not null)
            await MergeIntoRequestAsync(request, cancellationToken).ConfigureAwait(false);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task MergeIntoRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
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
        if (body is null)
            return;
        RequestBodyOverrides.Merge(body, overrides);
        JsonRequestContent.Replace(request, body);
    }
}

/** 请求体 JSON 改写后的统一收尾: 重建正文并保留原 Content-* 头(去掉会过期的 Content-Length)。 */
internal static class JsonRequestContent
{
    public static void Replace(HttpRequestMessage request, JsonNode body)
    {
        var replacement = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString()));
        foreach (var header in request.Content!.Headers)
        {
            if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        request.Content = replacement;
    }
}
