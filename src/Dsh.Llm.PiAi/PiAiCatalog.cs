namespace Dsh.Llm.PiAi;

/** Built-in OAuth subscription and Coding Plan provider catalog ported from @earendil-works/pi-ai. */
public sealed class PiAiCatalog : ILlmProviderPresetCatalog
{
    public const string OpenAiCodexId = "openai-codex";
    public const string OpenAiId = "openai";
    public const string AnthropicId = "anthropic";
    public const string GitHubCopilotId = "github-copilot";
    public const string OpenRouterId = "openrouter";
    public const string KimiCodingId = "kimi-coding";
    public const string XaiId = "xai";
    public const string MetaId = "meta";
    public const string RadiusId = "radius";
    public const string ZaiId = "zai";
    public const string ZaiCodingCnId = "zai-coding-cn";
    public const string MiniMaxId = "minimax";
    public const string MiniMaxCnId = "minimax-cn";
    public const string QwenTokenPlanId = "qwen-token-plan";
    public const string QwenTokenPlanCnId = "qwen-token-plan-cn";
    public const string QwenTokenPlanIndividualId = "qwen-token-plan-individual";
    public const string QwenTokenPlanIndividualCnId = "qwen-token-plan-individual-cn";
    public const string XiaomiTokenPlanCnId = "xiaomi-token-plan-cn";
    public const string XiaomiTokenPlanSgpId = "xiaomi-token-plan-sgp";
    public const string XiaomiTokenPlanAmsId = "xiaomi-token-plan-ams";
    public const string OpenCodeGoId = "opencode-go";
    public const string GoogleAiUltraId = "google-ai-ultra";
    public const string GoogleAntigravityId = "google-antigravity";
    public const string GoogleGeminiCliId = "google-gemini-cli";

    private static readonly IReadOnlyList<ProviderModelSpec> QwenTokenPlanModels =
    [
        Model("qwen3.8-max", "Qwen 3.8 Max"),
        Model("qwen3.7-plus", "Qwen 3.7 Plus"),
        Model("qwen3-coder-plus", "Qwen 3 Coder Plus"),
        Model("deepseek-v4.1-flash", "DeepSeek V4.1 Flash"),
        Model("deepseek-v4-pro", "DeepSeek V4 Pro"),
        Model("glm-5.3", "GLM 5.3"),
    ];

    private static readonly IReadOnlyList<ProviderModelSpec> XiaomiTokenPlanModels =
    [
        Model("mimo-v2.6-pro", "MiMo V2.6 Pro"),
        Model("mimo-v2.6-flash", "MiMo V2.6 Flash"),
        Model("mimo-v2.6-pro-ultraspeed", "MiMo V2.6 Pro UltraSpeed"),
    ];

    private static readonly IReadOnlyList<ProviderModelSpec> MiniMaxModels =
    [
        Model("MiniMax-M4", "MiniMax M4"),
        Model("MiniMax-M3.1-Flash", "MiniMax M3.1 Flash"),
        Model("MiniMax-M3", "MiniMax M3"),
        Model("MiniMax-M2.7", "MiniMax M2.7"),
        Model("MiniMax-M2.7-highspeed", "MiniMax M2.7 Highspeed"),
    ];

    private static readonly IReadOnlyList<LlmProviderPreset> AllPresets =
    [
        new(
            OpenAiCodexId,
            "OpenAI Codex",
            ProviderTypes.PiAi,
            "https://chatgpt.com/backend-api",
            "OPENAI_CODEX_TOKEN",
            [
                Model("gpt-6.3-astra", "GPT-6.3 Astra"),
                Model("gpt-6.2-sol", "GPT-6.2 Sol"),
                Model("gpt-6.2-astra", "GPT-6.2 Astra"),
                Model("gpt-6.1-sol", "GPT-6.1 Sol"),
                Model("gpt-6.1-terra", "GPT-6.1 Terra"),
                Model("gpt-6-sol", "GPT-6 Sol"),
                Model("gpt-6-luna", "GPT-6 Luna"),
                Model("gpt-5.6-sol", "GPT-5.6 Sol"),
                Model("gpt-5.6-terra", "GPT-5.6 Terra"),
                Model("gpt-5.6-luna", "GPT-5.6 Luna"),
            ],
            ProviderApiStyles.Responses),
        new(
            OpenAiId,
            "OpenAI",
            ProviderTypes.OpenAiCompatible,
            "https://api.openai.com/v1",
            "OPENAI_API_KEY",
            [
                Model("gpt-4.1", "GPT-4.1"),
                Model("gpt-4.1-mini", "GPT-4.1 Mini"),
                Model("gpt-4o", "GPT-4o"),
                Model("o3", "o3"),
                Model("o4-mini", "o4-mini"),
            ],
            ProviderApiStyles.Responses),
        new(
            AnthropicId,
            "Anthropic",
            ProviderTypes.AnthropicMessages,
            "https://api.anthropic.com",
            "ANTHROPIC_API_KEY",
            [
                Model("claude-sonnet-4-6", "Claude Sonnet 4.6"),
                Model("claude-opus-4-6", "Claude Opus 4.6"),
                Model("claude-haiku-4-5", "Claude Haiku 4.5"),
            ]),
        new(
            GitHubCopilotId,
            "GitHub Copilot",
            ProviderTypes.PiAi,
            "https://api.individual.githubcopilot.com",
            "COPILOT_GITHUB_TOKEN",
            [
                Model("gpt-5.3-codex", "GPT-5.3 Codex"),
                Model("gpt-6-luna", "GPT-6 Luna"),
                Model("claude-opus-4.8", "Claude Opus 4.8"),
                Model("claude-haiku-4.5", "Claude Haiku 4.5"),
                Model("gemini-4-hydrogen", "Gemini 4 Hydrogen"),
            ]),
        new(
            OpenRouterId,
            "OpenRouter",
            ProviderTypes.OpenAiCompatible,
            "https://openrouter.ai/api/v1",
            "OPENROUTER_API_KEY",
            [
                Model("anthropic/claude-sonnet-4.6", "Claude Sonnet 4.6"),
                Model("openai/gpt-5", "OpenAI GPT-5"),
                Model("deepseek/deepseek-chat", "DeepSeek Chat"),
            ]),
        new(
            KimiCodingId,
            "Kimi For Coding",
            ProviderTypes.OpenAiCompatible,
            "https://api.kimi.com/coding/v1",
            "KIMI_API_KEY",
            [
                Model("k3.1-pro", "Kimi K3.1 Pro"),
                Model("k3.1-pro-highspeed", "Kimi K3.1 Pro Highspeed"),
                Model("k3", "Kimi K3"),
                Model("kimi-for-coding", "Kimi For Coding"),
            ]),
        new(
            XaiId,
            "xAI",
            ProviderTypes.OpenAiCompatible,
            "https://api.x.ai/v1",
            "XAI_API_KEY",
            [
                Model("grok-4.7", "Grok 4.7"),
                Model("grok-4.6", "Grok 4.6"),
                Model("grok-4.5", "Grok 4.5"),
            ],
            ProviderApiStyles.Responses),
        new(
            MetaId,
            "Meta",
            ProviderTypes.OpenAiCompatible,
            "https://api.meta.ai/v1",
            "META_API_KEY",
            [
                Model("muse-wonder-1.0", "Muse Wonder"),
                Model("muse-spark-1.3", "Muse Spark 1.3"),
                Model("muse-ember-1.1", "Muse Ember 1.1"),
            ],
            ProviderApiStyles.Responses),
        new(
            RadiusId,
            "Radius",
            ProviderTypes.PiAi,
            "https://api.radius.example/v1",
            "RADIUS_API_KEY",
            []),
        new(
            ZaiId,
            "Z.AI",
            ProviderTypes.OpenAiCompatible,
            "https://api.z.ai/api/coding/paas/v4",
            "ZAI_API_KEY",
            [
                Model("glm-5.4", "GLM 5.4"),
                Model("glm-5.3", "GLM 5.3"),
                Model("glm-5.3-flash", "GLM 5.3 Flash"),
                Model("glm-5.2", "GLM 5.2"),
            ]),
        new(
            ZaiCodingCnId,
            "Z.AI Coding CN",
            ProviderTypes.OpenAiCompatible,
            "https://open.bigmodel.cn/api/coding/paas/v4",
            "ZAI_CODING_CN_API_KEY",
            [
                Model("glm-5.4", "GLM 5.4"),
                Model("glm-5.3", "GLM 5.3"),
                Model("glm-5.3-flash", "GLM 5.3 Flash"),
            ]),
        new(
            MiniMaxId,
            "MiniMax",
            ProviderTypes.AnthropicMessages,
            "https://api.minimax.io/anthropic",
            "MINIMAX_API_KEY",
            MiniMaxModels),
        new(
            MiniMaxCnId,
            "MiniMax CN",
            ProviderTypes.AnthropicMessages,
            "https://api.minimaxi.com/anthropic",
            "MINIMAX_CN_API_KEY",
            MiniMaxModels),
        new(
            QwenTokenPlanId,
            "Qwen Token Plan Team",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan.maas.qwencloudapi.com/compatible-mode/v1",
            "QWEN_TOKEN_PLAN_TEAM_API_KEY",
            QwenTokenPlanModels,
            AlternateApiKeyEnv: "QWEN_TOKEN_PLAN_API_KEY"),
        new(
            QwenTokenPlanCnId,
            "Qwen Token Plan Team CN",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan.maas.qianwenaiapi.com/compatible-mode/v1",
            "QWEN_TOKEN_PLAN_TEAM_CN_API_KEY",
            QwenTokenPlanModels,
            AlternateApiKeyEnv: "QWEN_TOKEN_PLAN_CN_API_KEY"),
        new(
            QwenTokenPlanIndividualId,
            "Qwen Token Plan Individual",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan.maas.qwencloudapi.com/compatible-mode/v1",
            "QWEN_TOKEN_PLAN_INDIVIDUAL_API_KEY",
            QwenTokenPlanModels,
            AlternateApiKeyEnv: "QWEN_TOKEN_PLAN_API_KEY"),
        new(
            QwenTokenPlanIndividualCnId,
            "Qwen Token Plan Individual CN",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan.maas.qianwenaiapi.com/compatible-mode/v1",
            "QWEN_TOKEN_PLAN_INDIVIDUAL_CN_API_KEY",
            QwenTokenPlanModels,
            AlternateApiKeyEnv: "QWEN_TOKEN_PLAN_CN_API_KEY"),
        new(
            XiaomiTokenPlanCnId,
            "Xiaomi Token Plan CN",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan-cn.xiaomimimo.com/v1",
            "XIAOMI_TOKEN_PLAN_CN_API_KEY",
            XiaomiTokenPlanModels),
        new(
            XiaomiTokenPlanSgpId,
            "Xiaomi Token Plan SGP",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan-sgp.xiaomimimo.com/v1",
            "XIAOMI_TOKEN_PLAN_SGP_API_KEY",
            XiaomiTokenPlanModels),
        new(
            XiaomiTokenPlanAmsId,
            "Xiaomi Token Plan AMS",
            ProviderTypes.OpenAiCompatible,
            "https://token-plan-ams.xiaomimimo.com/v1",
            "XIAOMI_TOKEN_PLAN_AMS_API_KEY",
            XiaomiTokenPlanModels),
        new(
            OpenCodeGoId,
            "OpenCode Go",
            ProviderTypes.OpenAiCompatible,
            "https://opencode.ai/inference/go/openai/v1",
            "OPENCODE_API_KEY",
            [
                Model("deepseek-v4-pro", "DeepSeek V4 Pro"),
                Model("deepseek-v4.1-flash", "DeepSeek V4.1 Flash"),
                Model("glm-5.4", "GLM 5.4"),
            ]),
        new(
            GoogleAiUltraId,
            "Google AI Ultra",
            ProviderTypes.PiAi,
            PiAiGoogleInteractionsAdapter.DefaultBaseUrl,
            "GOOGLE_AI_ULTRA_TOKEN",
            [
                Model("gemini-4-neon", "Gemini 4 Neon"),
                Model("gemini-4-hydrogen", "Gemini 4 Hydrogen"),
                Model("gemini-4-carbon", "Gemini 4 Carbon"),
                Model("gemini-3.5-flash-lite", "Gemini 3.5 Flash Lite"),
            ]),
        new(
            GoogleAntigravityId,
            "Google Antigravity",
            ProviderTypes.PiAi,
            GoogleCloudCodeAssistOAuthProvider.AntigravitySandboxEndpoint,
            "GOOGLE_ANTIGRAVITY_TOKEN",
            [
                Model("gemini-3.1-pro", "Gemini 3.1 Pro"),
                Model("gemini-3-flash", "Gemini 3 Flash"),
                Model("claude-sonnet-4-6", "Claude Sonnet 4.6"),
                Model("claude-opus-4-6", "Claude Opus 4.6"),
            ]),
        new(
            GoogleGeminiCliId,
            "Google Gemini CLI",
            ProviderTypes.PiAi,
            GoogleCloudCodeAssistOAuthProvider.DefaultLoadEndpoint,
            "GOOGLE_GEMINI_CLI_TOKEN",
            [
                Model("gemini-3.1-pro-preview", "Gemini 3.1 Pro Preview"),
                Model("gemini-3-flash-preview", "Gemini 3 Flash Preview"),
                Model("gemini-2.5-pro", "Gemini 2.5 Pro"),
                Model("gemini-2.5-flash", "Gemini 2.5 Flash"),
            ]),
    ];

    private static readonly Dictionary<string, LlmProviderPreset> ById = AllPresets
        .ToDictionary(preset => preset.ProviderId, StringComparer.OrdinalIgnoreCase);

    public LlmProviderPreset? Find(string providerId)
        => string.IsNullOrWhiteSpace(providerId) ? null : ById.GetValueOrDefault(providerId.Trim());

    public IReadOnlyList<LlmProviderPreset> ListAll() => AllPresets;

    private static ProviderModelSpec Model(string id, string name) => new(id, name);
}
