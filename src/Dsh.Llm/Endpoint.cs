namespace Dsh.Llm;

public static class Endpoint
{
    public static string NormalizeBaseUrl(string? value)
    {
        var url = value?.Trim() ?? "";
        if (url.Length == 0)
            return url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && !Uri.TryCreate($"https://{url}", UriKind.Absolute, out uri))
        {
            throw new LlmException(new LlmFailure($"invalid base URL: {url}", "INVALID_BASE_URL"));
        }
        if (uri.Scheme is not ("http" or "https"))
        {
            throw new LlmException(new LlmFailure($"base URL must use http or https: {url}", "INVALID_BASE_URL"));
        }
        var builder = new UriBuilder(uri);
        builder.Path = builder.Path.TrimEnd('/');
        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    /** 端点是否 OpenRouter 的 API: 依附 provider 的联网搜索等能力按这个识别。 */
    public static bool IsOpenRouter(string? baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            && (uri.Host.Equals("openrouter.ai", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".openrouter.ai", StringComparison.OrdinalIgnoreCase));

    /** Messages 风格端点的根路径: 配置的路径没有显式版本段 /v1 时补上。 */
    public static string VersionedRoot(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.Ordinal))
        {
            return trimmed;
        }
        return $"{trimmed}/v1";
    }
}
