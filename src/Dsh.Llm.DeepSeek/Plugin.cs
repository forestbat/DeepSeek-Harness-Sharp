using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.Llm.DeepSeek.Plugin.Package)]

namespace Dsh.Llm.DeepSeek;

/** Registers the DeepSeek Messages adapter factory and applies optional plugin defaults. */
public sealed class Plugin : IDshPlugin
{
    internal const string Package = "@deepseek-ai/dsh-llm-deepseek";

    public string[] Inject => [LlmAdapterFactoryRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var factories = ctx.Get<LlmAdapterFactoryRegistry>(LlmAdapterFactoryRegistry.ServiceName)
            ?? throw new InvalidOperationException("llmAdapterFactories is required for the DeepSeek adapter plugin");
        var homeRoot = ctx.GetProp("dshHomePath") as string ?? "";
        var settings = DeepSeekPluginOptions.From(config);
        return factories.Register(Package, new DeepSeekAdapterFactory(homeRoot, ctx, settings));
    }
}

internal sealed record DeepSeekPluginOptions(
    RequestDefaults Defaults,
    int MaxTokens,
    int DefaultContextWindow,
    long StreamIdleTimeoutMs,
    AppIdentity Identity)
{
    public static DeepSeekPluginOptions From(object? config)
    {
        var dict = config as IReadOnlyDictionary<string, object?>;
        var thinking = dict?.GetValueOrDefault("thinking") as string;
        var effort = dict?.GetValueOrDefault("reasoningEffort") as string;
        var maxTokens = PositiveInt(dict, "maxTokens") ?? DeepSeekConnectionOptions.DefaultMaxTokens;
        var contextWindow = PositiveInt(dict, "defaultContextWindow") ?? DeepSeekConnectionOptions.DefaultContextWindowValue;
        var idleTimeoutMs = PositiveLong(dict, "streamIdleTimeoutMs") ?? DeepSeekConnectionOptions.DefaultStreamIdleTimeoutMs;
        var suffix = dict?.GetValueOrDefault("userAgentSuffix") as string;
        return new DeepSeekPluginOptions(
            new RequestDefaults(thinking, effort),
            maxTokens,
            contextWindow,
            idleTimeoutMs,
            AppIdentity.Default.WithSuffix(suffix));
    }

    private static int? PositiveInt(IReadOnlyDictionary<string, object?>? dict, string key)
        => dict?.GetValueOrDefault(key) switch
        {
            int n when n > 0 => n,
            long n when n > 0 && n <= int.MaxValue => (int)n,
            _ => null,
        };

    private static long? PositiveLong(IReadOnlyDictionary<string, object?>? dict, string key)
        => dict?.GetValueOrDefault(key) switch
        {
            int n when n > 0 => n,
            long n when n > 0 => n,
            _ => null,
        };
}

internal sealed class DeepSeekAdapterFactory(string homeRoot, Context ctx, DeepSeekPluginOptions settings) : ILlmAdapterFactory
{
    public IReadOnlyList<LlmWireDefinition> Wires { get; } =
    [
        new("deepseek",
            DefaultBaseUrl: MessagesApi.PublicBaseUrl,
            DefaultApiKeyEnv: "DEEPSEEK_API_KEY",
            SelfDescribing: true,
            AcceptsAccountCredential: true),
    ];

    public LlmAdapter Create(ResolvedLlmProvider provider)
    {
        var baseUrl = MessagesApi.NormalizeBaseUrl(provider.BaseUrl);
        var http = new HttpClient(OutboundProxy.FromContext(ctx).CreateHandler(allowAutoRedirect: false));
        var credential = CredentialResolver(provider, baseUrl);
        var extensions = ctx.Get<DeepSeekRequestExtensionRegistry>(DeepSeekRequestExtensionRegistry.ServiceName, false);
        var logger = ctx.LoggerFor("llm-deepseek");
        var connection = new DeepSeekConnectionOptions(
            baseUrl,
            provider.ApiKeyEnv,
            settings.Defaults,
            settings.MaxTokens,
            settings.DefaultContextWindow,
            provider.Models,
            new DeepSeekModelListing(baseUrl, credential, http, settings.Identity.UserAgent),
            settings.StreamIdleTimeoutMs,
            ResolvedRetryPolicy.Resolve(null, "llm-deepseek"),
            settings.Identity,
            provider.RequestBody,
            provider.ModelsOnly);
        return new DeepSeekAdapter(provider.ProviderId, new DeepSeekAdapterOptions
        {
            Options = () => connection,
            ResolveCredential = (_, cancellationToken) => credential(cancellationToken),
            RejectCredential = rejected => InferenceCredentials.Reject(ctx, rejected),
            ResolveUserId = () => AnonymousUserId.Resolve(homeRoot),
            Extensions = extensions,
            LogWarning = message => logger.Warn("%s", message),
            HttpClient = http,
        });
    }

    private Func<CancellationToken, Task<LlmCredential>> CredentialResolver(ResolvedLlmProvider provider, string baseUrl)
        => cancellationToken =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (provider.ApiKey is not null && ApiKey.Normalize(provider.ApiKey, out var key, out _))
                return Task.FromResult(new LlmCredential(key, LlmCredentialScheme.ApiKey));
            if (provider.AuthToken is { Length: > 0 } forwarded)
                return Task.FromResult(new LlmCredential(forwarded, LlmCredentialScheme.DshAuthToken));
            var (accountCredential, covered) = InferenceCredentials.Resolve(ctx, baseUrl);
            if (accountCredential is not null)
                return Task.FromResult(accountCredential);
            var reason = covered
                ? $"provider \"{provider.ProviderId}\" has no API key and the DeepSeek account is not signed in"
                : $"provider \"{provider.ProviderId}\" credential \"{provider.ApiKeyEnv}\" is unusable";
            throw new LlmException(new LlmFailure(
                reason,
                covered ? LlmFailureCodes.AccountSignInRequired : LlmFailureCodes.InvalidCredential));
        };
}
