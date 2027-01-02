using Dsh.Core;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.Llm.PiAi.Plugin.Package)]

namespace Dsh.Llm.PiAi;

/** Registers PiAi OAuth subscription providers, Coding Plan presets, and the `pi-ai` adapter factory. */
public sealed class Plugin : IDshPlugin
{
    public const string Package = "@deepseek-ai/dsh-llm-piai";

    private const string ReasoningEffortsCacheFileName = "reasoning-efforts.json";

    public string[] Inject =>
    [
        LlmAdapterFactoryRegistry.ServiceName,
        LlmRuntime.ServiceName,
        IAuthFlowService.ServiceName,
        OAuthCredentialStore.ServiceName,
    ];

    public IDisposable Apply(Context ctx, object? config)
    {
        var factories = ctx.Get<LlmAdapterFactoryRegistry>(LlmAdapterFactoryRegistry.ServiceName)
            ?? throw new InvalidOperationException("llmAdapterFactories is required for the PiAi plugin.");
        var llm = ctx.Get<LlmRuntime>(LlmRuntime.ServiceName)
            ?? throw new InvalidOperationException("llm runtime is required for the PiAi plugin.");
        var authFlows = ctx.Get<IAuthFlowService>(IAuthFlowService.ServiceName)
            ?? throw new InvalidOperationException("authFlows service is required for the PiAi plugin.");
        var store = ctx.Get<OAuthCredentialStore>(OAuthCredentialStore.ServiceName)
            ?? throw new InvalidOperationException("oauthCredentials service is required for the PiAi plugin.");

        var proxy = OutboundProxy.FromContext(ctx);
        Func<HttpMessageHandler> handlerFactory = () => proxy.CreateHandler();
        var catalog = new PiAiCatalog();
        ctx.Provide(ILlmProviderPresetCatalog.ServiceName, catalog);

        var effortsCache = new ReasoningEffortsCache(CacheFile(DshPaths.FromContext(ctx)));
        var factory = new PiAiAdapterFactory(ctx, proxy, catalog, effortsCache, handlerFactory);

        List<IDisposable> registrations =
        [
            factories.Register(Package, factory),
            authFlows.RegisterProvider(new OpenAiCodexOAuthProvider(handlerFactory)),
            authFlows.RegisterProvider(new OpenAiChatGptOAuthProvider(store, handlerFactory)),
            authFlows.RegisterProvider(new AnthropicOAuthProvider(handlerFactory)),
            authFlows.RegisterProvider(new GitHubCopilotOAuthProvider(handlerFactory, logWarn: message => ctx.LoggerFor("llm-piai").Warn("%s", message))),
            authFlows.RegisterProvider(new OpenRouterOAuthProvider(handlerFactory)),
            authFlows.RegisterProvider(CreateKimiCodingProvider(handlerFactory)),
            authFlows.RegisterProvider(CreateXaiProvider(handlerFactory)),
            authFlows.RegisterProvider(new MetaOAuthProvider(handlerFactory)),
            authFlows.RegisterProvider(new RadiusOAuthProvider(handlerFactory)),
            authFlows.RegisterProvider(new GoogleAiUltraOAuthProvider(handlerFactory)),
            authFlows.RegisterProvider(new GoogleCloudCodeAssistOAuthProvider(GoogleCloudCodeAssistOAuthProvider.AntigravityDefaults, handlerFactory)),
            authFlows.RegisterProvider(new GoogleCloudCodeAssistOAuthProvider(GoogleCloudCodeAssistOAuthProvider.GeminiCliDefaults, handlerFactory)),
        ];
        registrations.Add(new PiAiOAuthRouteSync(ctx, llm, authFlows, catalog, factory));
        return new CompositeDisposable(registrations);
    }

    public static IOAuthFlowProvider CreateKimiCodingProvider(
        Func<HttpMessageHandler>? handlerFactory = null,
        TimeProvider? timeProvider = null,
        bool allowLoopbackHttp = false)
        => new StandardDeviceOAuthProvider(
            new OAuthProviderDescriptor(
                PiAiCatalog.KimiCodingId,
                "Kimi Code (Subscription)",
                OAuthFlowKind.DeviceCode,
                SupportsMultiAccount: true,
                BuiltInClientCredentials: true,
                DefaultBaseUrl: "https://api.kimi.com/coding/v1"),
            clientId: "17e5f671-d194-4dfb-9706-5516cb48c098",
            deviceCodeUrl: "https://auth.kimi.com/api/oauth/device_authorization",
            tokenUrl: "https://auth.kimi.com/api/oauth/token",
            maxRefreshRetries: 3,
            handlerFactory: handlerFactory,
            timeProvider: timeProvider,
            allowLoopbackHttp: allowLoopbackHttp);

    public static IOAuthFlowProvider CreateXaiProvider(
        Func<HttpMessageHandler>? handlerFactory = null,
        TimeProvider? timeProvider = null,
        bool allowLoopbackHttp = false)
        => new StandardDeviceOAuthProvider(
            new OAuthProviderDescriptor(
                PiAiCatalog.XaiId,
                "xAI (Grok / X Subscription)",
                OAuthFlowKind.DeviceCode,
                SupportsMultiAccount: true,
                BuiltInClientCredentials: true,
                DefaultBaseUrl: "https://api.x.ai/v1"),
            clientId: "b1a00492-073a-47ea-816f-4c329264a828",
            deviceCodeUrl: "https://auth.x.ai/oauth2/device/code",
            tokenUrl: "https://auth.x.ai/oauth2/token",
            scope: "openid profile email offline_access grok-cli:access api:access",
            referrer: "pi",
            preservePreviousRefreshToken: true,
            expirySkew: TimeSpan.FromMinutes(5),
            handlerFactory: handlerFactory,
            timeProvider: timeProvider,
            allowLoopbackHttp: allowLoopbackHttp);

    private static string? CacheFile(DshPaths? paths)
        => paths is null ? null : Path.Combine(paths.CachePath, ReasoningEffortsCacheFileName);

    private sealed class CompositeDisposable(IReadOnlyList<IDisposable> items) : IDisposable
    {
        public void Dispose()
        {
            for (var index = items.Count - 1; index >= 0; index--)
                items[index].Dispose();
        }
    }
}
