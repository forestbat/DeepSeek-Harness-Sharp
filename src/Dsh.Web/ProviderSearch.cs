using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Llm;

namespace Dsh.Web;

/** 跟随会话模型 provider 的服务端联网搜索: 端点和凭据都来自那个 provider 的连接, 费用记在用户实际选的那家。 */
internal sealed class ProviderSearch(LlmRuntime llm, HttpClient http)
{
    private const string MessagesProtocol = "messages";
    private const string OpenRouterProtocol = "openrouter";
    private const string WebSearchToolType = "openrouter:web_search";

    /** 该路由的 provider 是否提供可跟随的服务端搜索(不检查凭据当前是否可用)。 */
    public bool Supports(WebSearchRoute route)
        => ProtocolOf(llm.ConnectionOf(route.Provider, route.SessionId)) is not null;

    /** 用 route 的 provider 自己的端点与凭据搜索; provider 没有服务端搜索时返回 null。 */
    public async Task<WebSearchResult?> SearchAsync(WebSearchRoute route, WebSearchRequest request, CancellationToken signal)
    {
        if (llm.ConnectionOf(route.Provider, route.SessionId) is not { } connection)
            return null;
        return ProtocolOf(connection) switch
        {
            MessagesProtocol => await MessagesSearchAsync(route, connection, request, signal).ConfigureAwait(false),
            OpenRouterProtocol => await OpenRouterSearchAsync(route, connection, request, signal).ConfigureAwait(false),
            _ => null,
        };
    }

    private static string? ProtocolOf(LlmProviderConnection? connection) => connection switch
    {
        null => null,
        { Wire: ProviderTypes.DeepSeek or ProviderTypes.AnthropicMessages } => MessagesProtocol,
        { Wire: ProviderTypes.OpenAiCompatible } when Endpoint.IsOpenRouter(connection.BaseUrl) => OpenRouterProtocol,
        _ => null,
    };

    private async Task<WebSearchResult> MessagesSearchAsync(
        WebSearchRoute route, LlmProviderConnection connection, WebSearchRequest request, CancellationToken signal)
    {
        var options = new DeepSeekSearchProviderOptions
        {
            BaseUrl = Endpoint.VersionedRoot(connection.BaseUrl),
            Model = route.Model,
            Label = $"provider \"{route.Provider}\" web search",
            ResolveCredential = async () => await connection.ResolveCredential(signal).ConfigureAwait(false),
        };
        var provider = new DeepSeekSearchProvider(() => options, http);
        var result = await provider.Search(request, signal).ConfigureAwait(false);
        return result with
        {
            Engine = route.Provider,
            Limitations = $"Server-side web search through provider \"{route.Provider}\" (model {route.Model}); results are billed to that provider as model token usage.",
        };
    }

    private async Task<WebSearchResult> OpenRouterSearchAsync(
        WebSearchRoute route, LlmProviderConnection connection, WebSearchRequest request, CancellationToken signal)
    {
        var credential = await ResolveCredentialAsync(connection, signal).ConfigureAwait(false);
        var call = new SiteSearchCall(route.Provider, new Uri($"{connection.BaseUrl}/responses"))
        {
            JsonBody = OpenRouterBody(connection, route.Model, request).ToJsonString(),
            Headers = [credential.Header()],
        };
        using var document = await SiteSearchHttp.GetJsonAsync(http, call, signal).ConfigureAwait(false);
        return MapOpenRouterResponse(document.RootElement, route, request.MaxResults);
    }

    private static async Task<LlmCredential> ResolveCredentialAsync(LlmProviderConnection connection, CancellationToken signal)
    {
        try
        {
            return await connection.ResolveCredential(signal).ConfigureAwait(false);
        }
        catch (LlmException error)
        {
            throw new WebError(
                $"web search credential for the selected provider is unavailable: {error.Message}",
                WebErrorCodes.CredentialMissing,
                error);
        }
    }

    /** OpenRouter Responses API 请求体: 用 openrouter:web_search server tool, 并沿用 provider 的请求体覆写(如 provider 路由)。 */
    private static JsonObject OpenRouterBody(LlmProviderConnection connection, string model, WebSearchRequest request)
    {
        var body = new JsonObject();
        if (connection.RequestBody is { } extra)
        {
            foreach (var (key, value) in extra)
                body[key] = value?.DeepClone();
        }
        body["model"] = model;
        body["input"] = $"Perform a web search for the query: {request.Query}";
        body["tools"] = new JsonArray(new JsonObject
        {
            ["type"] = WebSearchToolType,
            ["parameters"] = new JsonObject
            {
                ["max_results"] = request.MaxResults is > 0 ? request.MaxResults.Value : WebSearchTool.DefaultMaxResults,
            },
        });
        return body;
    }

    /** Responses API 的 output 里 message.content[].output_text 给总结与 url_citation 标注。 */
    internal static WebSearchResult MapOpenRouterResponse(JsonElement root, WebSearchRoute route, int? maxResults)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("output", out var output)
            || output.ValueKind != JsonValueKind.Array)
        {
            throw new WebError("OpenRouter web search returned no output items.", WebErrorCodes.ProviderError);
        }
        var texts = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sources = new List<WebSearchSource>();
        var truncated = false;
        foreach (var item in output.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || SiteSearchHttp.OptionalString(item, "type") != "message"
                || !item.TryGetProperty("content", out var parts)
                || parts.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var part in parts.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object
                    || SiteSearchHttp.OptionalString(part, "type") != "output_text")
                {
                    continue;
                }
                if (SiteSearchHttp.OptionalString(part, "text") is { Length: > 0 } text)
                    texts.Add(text);
                if (!part.TryGetProperty("annotations", out var annotations) || annotations.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var annotation in annotations.EnumerateArray())
                {
                    if (CitationOf(annotation) is not { } citation)
                        continue;
                    if (SiteSearchHttp.OptionalString(citation, "url") is not { Length: > 0 } url
                        || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
                        || uri.Scheme is not ("https" or "http")
                        || !seen.Add(uri.AbsoluteUri))
                    {
                        continue;
                    }
                    if (maxResults is > 0 && sources.Count >= maxResults.Value)
                    {
                        truncated = true;
                        continue;
                    }
                    var snippet = SiteSearchHttp.OptionalString(citation, "content");
                    sources.Add(new WebSearchSource(
                        uri.AbsoluteUri,
                        SiteSearchHttp.OptionalString(citation, "title"),
                        snippet is { Length: > 0 } ? SiteSearchHttp.Excerpt(snippet) : null));
                }
            }
        }
        var content = texts.Count > 0 ? string.Join("\n\n", texts) : null;
        if (sources.Count == 0 && string.IsNullOrWhiteSpace(content))
            throw new WebError("OpenRouter web search returned neither text nor cited sources.", WebErrorCodes.ProviderError);
        return new WebSearchResult(
            content,
            sources,
            truncated,
            route.Provider,
            $"OpenRouter web search server tool for provider \"{route.Provider}\" (model {route.Model}); search fees and model tokens are billed to that OpenRouter key.");
    }

    /** url_citation 标注: Chat Completions 把字段放在 url_citation 对象里, 也兼容平铺的字段。 */
    private static JsonElement? CitationOf(JsonElement annotation)
    {
        if (annotation.ValueKind != JsonValueKind.Object
            || SiteSearchHttp.OptionalString(annotation, "type") != "url_citation")
        {
            return null;
        }
        return annotation.TryGetProperty("url_citation", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : annotation;
    }
}
