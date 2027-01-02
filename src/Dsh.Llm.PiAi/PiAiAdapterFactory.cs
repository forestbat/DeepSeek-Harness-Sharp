using Dsh.Core;
using Dsh.Llm.Anthropic;
using Dsh.Llm.OpenAi;
using Dsh.Runtime;

namespace Dsh.Llm.PiAi;

/**
 * Adapter factory for the `pi-ai` wire.
 * Reuses AnthropicAdapter and OpenAiCompatibleAdapter underneath an OAuthHttpDelegatingHandler
 * for automatic token refresh and multi-account cooldown rotation.
 */
public sealed class PiAiAdapterFactory(
    Context ctx,
    OutboundProxy proxy,
    PiAiCatalog catalog,
    ReasoningEffortsCache reasoningEfforts,
    Func<HttpMessageHandler>? handlerFactory = null) : ILlmAdapterFactory
{
    private sealed record CopilotRequestHints(string Initiator, bool HasVision);

    private static readonly AsyncLocal<CopilotRequestHints?> ActiveCopilotHints = new();

    public IReadOnlyList<LlmWireDefinition> Wires { get; } =
    [
        new(ProviderTypes.PiAi, AcceptsAccountCredential: true),
    ];

    public LlmAdapter Create(ResolvedLlmProvider provider)
    {
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName, false)
            ?? throw new InvalidOperationException("IAuthFlowService is required for the PiAi adapter factory.");
        var preset = catalog.Find(provider.ProviderId);
        var baseUrl = string.IsNullOrWhiteSpace(provider.BaseUrl)
            ? preset?.BaseUrl ?? "https://api.openai.com/v1"
            : Endpoint.NormalizeBaseUrl(provider.BaseUrl);
        var models = provider.Models.Count > 0 ? provider.Models : preset?.Models ?? [];
        var modelIds = models.Select(spec => spec.Id).ToList();

        Func<CancellationToken, Task<LlmCredential>> resolveCredential = ct => ResolveCredentialAsync(authFlows, provider.ProviderId, ct);

        if (string.Equals(provider.ProviderId, PiAiCatalog.OpenAiCodexId, StringComparison.OrdinalIgnoreCase))
        {
            var http = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl, ConfigureCodexRequest);
            return new PiAiCodexResponsesAdapter(provider.ProviderId, baseUrl, models, http);
        }

        if (string.Equals(provider.ProviderId, PiAiCatalog.GitHubCopilotId, StringComparison.OrdinalIgnoreCase))
            return CreateCopilotAdapter(provider, authFlows, baseUrl, models, modelIds, resolveCredential);

        if (string.Equals(provider.ProviderId, PiAiCatalog.GoogleAiUltraId, StringComparison.OrdinalIgnoreCase))
        {
            var http = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl);
            return new PiAiGoogleInteractionsAdapter(provider.ProviderId, baseUrl, models, http);
        }

        if (string.Equals(provider.ProviderId, PiAiCatalog.GoogleAntigravityId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider.ProviderId, PiAiCatalog.GoogleGeminiCliId, StringComparison.OrdinalIgnoreCase))
        {
            var isAntigravity = string.Equals(provider.ProviderId, PiAiCatalog.GoogleAntigravityId, StringComparison.OrdinalIgnoreCase);
            var http = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl, rewriteBody: RewriteCloudCodeProject);
            return new PiAiCloudCodeAssistAdapter(
                provider.ProviderId,
                preset?.Name ?? provider.ProviderId,
                baseUrl,
                isAntigravity ? "antigravity" : "gemini-cli",
                models,
                http,
                async ct => await authFlows.ResolveValidCredentialAsync(provider.ProviderId, cancellationToken: ct).ConfigureAwait(false)
                    ?? throw new LlmException(new LlmFailure(
                        $"No active OAuth credential is available for '{provider.ProviderId}'.",
                        LlmFailureCodes.AccountSignInRequired)));
        }

        if (string.Equals(provider.ProviderId, PiAiCatalog.AnthropicId, StringComparison.OrdinalIgnoreCase))
        {
            var http = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl);
            return new AnthropicAdapter(provider.ProviderId, baseUrl, null, modelIds, http, reasoningEfforts: reasoningEfforts, resolveCredential: resolveCredential, warn: Warn);
        }

        // 显式 ApiStyle 优先: 用户写了 chat-completions 就不被预设改成 Responses;
        // 只有没写风格时才用预设兜底。
        var useResponses = provider.ApiStyle is { Length: > 0 } explicitStyle
            ? string.Equals(explicitStyle, ProviderApiStyles.Responses, StringComparison.OrdinalIgnoreCase)
            : string.Equals(preset?.ApiStyle, ProviderApiStyles.Responses, StringComparison.OrdinalIgnoreCase);

        if (string.Equals(preset?.Wire, ProviderTypes.AnthropicMessages, StringComparison.OrdinalIgnoreCase))
        {
            var anthropicHttp = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl);
            return new AnthropicAdapter(provider.ProviderId, baseUrl, provider.ApiKey, modelIds, anthropicHttp, reasoningEfforts: reasoningEfforts, resolveCredential: resolveCredential, warn: Warn);
        }

        var openAiHttp = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl);
        return new OpenAiCompatibleAdapter(
            provider.ProviderId,
            baseUrl,
            provider.ApiKey,
            models,
            openAiHttp,
            useResponses: useResponses,
            reasoningEfforts: reasoningEfforts,
            resolveCredential: resolveCredential);
    }

    private PiAiMultiProtocolAdapter CreateCopilotAdapter(
        ResolvedLlmProvider provider,
        IAuthFlowService authFlows,
        string baseUrl,
        IReadOnlyList<ProviderModelSpec> models,
        IReadOnlyList<string> modelIds,
        Func<CancellationToken, Task<LlmCredential>> resolveCredential)
    {
        var anthropicHttp = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl, ConfigureCopilotRequest);
        var claudeAdapter = new AnthropicAdapter(
            provider.ProviderId,
            baseUrl,
            null,
            [.. modelIds.Where(id => id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))],
            anthropicHttp,
            reasoningEfforts: reasoningEfforts,
            resolveCredential: resolveCredential,
            warn: Warn);

        var chatHttp = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl, ConfigureCopilotRequest, finishNormalizing: true);
        var chatAdapter = new OpenAiCompatibleAdapter(
            provider.ProviderId,
            baseUrl,
            null,
            [.. models.Where(m => !m.Id.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) && !UsesCopilotResponses(m.Id))],
            chatHttp,
            useResponses: false,
            reasoningEfforts: reasoningEfforts,
            resolveCredential: resolveCredential);

        var responsesHttp = CreateOAuthHttpClient(provider.ProviderId, authFlows, baseUrl, ConfigureCopilotRequest);
        var responsesAdapter = new OpenAiCompatibleAdapter(
            provider.ProviderId,
            baseUrl,
            null,
            [.. models.Where(m => UsesCopilotResponses(m.Id))],
            responsesHttp,
            useResponses: true,
            reasoningEfforts: reasoningEfforts,
            resolveCredential: resolveCredential);

        return new PiAiMultiProtocolAdapter(
            provider.ProviderId,
            "GitHub Copilot",
            model =>
            {
                if (model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
                    return claudeAdapter;
                return UsesCopilotResponses(model) ? responsesAdapter : chatAdapter;
            },
            options => CaptureCopilotHints(options),
            claudeAdapter,
            responsesAdapter,
            chatAdapter);
    }

    private HttpClient CreateOAuthHttpClient(
        string providerId,
        IAuthFlowService authFlows,
        string defaultBaseUrl,
        Action<HttpRequestMessage, OAuthAccountSlot>? configureRequest = null,
        bool finishNormalizing = false,
        Func<byte[], OAuthAccountSlot, byte[]?>? rewriteBody = null)
    {
        HttpMessageHandler inner = handlerFactory?.Invoke() ?? proxy.CreateHandler();
        if (finishNormalizing)
            inner = new FinishReasonNormalizingHandler(inner);
        var oauthHandler = new OAuthHttpDelegatingHandler(
            providerId,
            authFlows,
            inner,
            defaultBaseUrl,
            configureRequest,
            rewriteBody: rewriteBody,
            logWarn: Warn);
        return new HttpClient(oauthHandler);
    }

    private static byte[]? RewriteCloudCodeProject(byte[] body, OAuthAccountSlot slot)
    {
        if (string.IsNullOrWhiteSpace(slot.ProjectId))
            return null;
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(body) is not System.Text.Json.Nodes.JsonObject root)
                return null;
            if (string.Equals(root["project"]?.GetValue<string>(), slot.ProjectId, StringComparison.Ordinal))
                return null;
            root["project"] = slot.ProjectId;
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<LlmCredential> ResolveCredentialAsync(
        IAuthFlowService authFlows,
        string providerId,
        CancellationToken cancellationToken)
    {
        var slot = await authFlows.ResolveValidCredentialAsync(providerId, cancellationToken: cancellationToken)
            .ConfigureAwait(false)
            ?? throw new LlmException(new LlmFailure(
                $"No active OAuth credential is available for '{providerId}'.",
                LlmFailureCodes.AccountSignInRequired));
        return new LlmCredential(slot.AccessToken, LlmCredentialScheme.Bearer)
        {
            BaseUrl = slot.BaseUrl,
            AccountId = slot.AccountId,
            AccountKey = slot.AccountKey,
            // Anthropic 订阅令牌需要 Claude Code 客户端身份头; 用显式标志表达,
            // 不再往 ExtraHeaders 塞 x-app 让适配器靠嗅探头部判定。
            IsOAuthSubscription = string.Equals(providerId, PiAiCatalog.AnthropicId, StringComparison.OrdinalIgnoreCase),
        };
    }

    private void Warn(string message) => ctx.LoggerFor("llm-piai").Warn("%s", message);

    private static void CaptureCopilotHints(GenerateOptions options)
    {
        var lastRole = options.Messages.LastOrDefault()?.Role;
        var initiator = lastRole is not null && lastRole != MessageRole.User ? "agent" : "user";
        var hasVision = options.Messages.Any(message =>
            (message.Role == MessageRole.User && message.Content.OfType<ImageBlock>().Any())
            || message.Content.OfType<ToolResultBlock>().Any(tr => tr.Content.OfType<ImageBlock>().Any()));
        ActiveCopilotHints.Value = new CopilotRequestHints(initiator, hasVision);
    }

    private static void ConfigureCodexRequest(HttpRequestMessage request, OAuthAccountSlot slot)
    {
        request.Headers.TryAddWithoutValidation("OpenAI-Beta", "responses=experimental");
        request.Headers.TryAddWithoutValidation("originator", "pi");
        if (slot.AccountId is { Length: > 0 })
            request.Headers.TryAddWithoutValidation("chatgpt-account-id", slot.AccountId);
    }

    private static void ConfigureCopilotRequest(HttpRequestMessage request, OAuthAccountSlot slot)
    {
        foreach (var header in GitHubCopilotOAuthProvider.CopilotHeaders)
        {
            if (!request.Headers.Contains(header.Key))
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        var hints = ActiveCopilotHints.Value;
        request.Headers.Remove("X-Initiator");
        request.Headers.TryAddWithoutValidation("X-Initiator", hints?.Initiator ?? "user");
        if (!request.Headers.Contains("Openai-Intent"))
            request.Headers.TryAddWithoutValidation("Openai-Intent", "conversation-edits");
        if (hints?.HasVision is true && !request.Headers.Contains("Copilot-Vision-Request"))
            request.Headers.TryAddWithoutValidation("Copilot-Vision-Request", "true");
    }

    private static bool UsesCopilotResponses(string modelId)
        => modelId.StartsWith("gpt-5", StringComparison.OrdinalIgnoreCase)
            || modelId.StartsWith("gpt-6", StringComparison.OrdinalIgnoreCase)
            || modelId.StartsWith("o", StringComparison.OrdinalIgnoreCase);
}
