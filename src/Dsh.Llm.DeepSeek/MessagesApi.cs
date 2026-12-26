namespace Dsh.Llm.DeepSeek;

/**
 * Shared DeepSeek Messages API endpoint and header constants.
 */
public static class MessagesApi
{
    public const string PublicBaseUrl = "https://api.deepseek.com/anthropic";
    public const string AnthropicVersion = "2023-06-01";
    public const string ToolChangesBeta = "mid-conversation-tool-changes-2026-07-01";
    public const string FilesBeta = "files-api-2025-04-14";

    private const string OfficialHost = "api.deepseek.com";

    /** Rewrite bare https://api.deepseek.com to /anthropic as a repository compatibility rule for legacy C# configurations while keeping explicit paths and custom endpoints verbatim. */
    public static string NormalizeBaseUrl(string raw)
    {
        var normalized = Endpoint.NormalizeBaseUrl(raw);
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
            return normalized;
        if (!string.Equals(uri.Host, OfficialHost, StringComparison.OrdinalIgnoreCase))
            return normalized;
        if (uri.AbsolutePath is not ("" or "/"))
            return normalized;
        return new UriBuilder(uri) { Path = "/anthropic" }.Uri.AbsoluteUri.TrimEnd('/');
    }

    /** Append /v1 unless the configured root already ends with an explicit version path. */
    public static string Root(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.AbsolutePath.TrimEnd('/').EndsWith("/v1", StringComparison.Ordinal))
        {
            return trimmed;
        }
        return $"{trimmed}/v1";
    }

    public static string MessagesUrl(string baseUrl) => $"{Root(baseUrl)}/messages";

    public static string ListingUrl(string baseUrl)
        => Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            ? $"{uri.GetLeftPart(UriPartial.Authority)}/models"
            : $"{baseUrl.TrimEnd('/')}/models";
}
