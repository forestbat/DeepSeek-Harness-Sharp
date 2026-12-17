using Dsh.Agent;
using Dsh.Interaction;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.Channels.Plugin.Package)]

namespace Dsh.Channels;

public sealed class Plugin(string packageName) : IDshPlugin
{
    internal const string Package = "@deepseek-ai/dsh-channels";

    public string[] Inject => packageName switch
    {
        Package => [ToolRuntime.ServiceName, CommandsService.ServiceName],
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    public Type ConfigType => typeof(ChannelsPluginConfig);

    public async Task<IDisposable?> ApplyAsync(Context ctx, object? config, CancellationToken cancellationToken = default)
        => packageName switch
        {
            Package => await ApplyChannelsAsync(ctx, config, cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
        };

    public IDisposable Apply(Context ctx, object? config)
        => ApplyAsync(ctx, config).GetAwaiter().GetResult()!;

    private static async Task<IDisposable> ApplyChannelsAsync(Context ctx, object? config, CancellationToken cancellationToken)
    {
        var resolved = ChannelsPluginConfig.Resolve(config);
        var target = ResolveListenerEndpoint(resolved);
        var logger = ctx.LoggerFor("channels");
        var router = new ExternalChannelRouter(ctx, channelsDirectory: resolved.ChannelsDir);
        HttpMessageHandler? sharedHandler = null;
        List<IDisposable> adapterRegistrations = [];
        ChannelWebhookListener? listener = null;
        IDisposable? tools = null;
        IDisposable? commands = null;
        try
        {
            ApplyConfigSecrets(router, resolved, logger);
            sharedHandler = OutboundProxy.FromContext(ctx).CreateHandler();
            (listener, adapterRegistrations) = CreateListenerAndAdapters(router, sharedHandler, resolved, logger);
            if (target is { } endpoint)
                await listener.StartListenerAsync(endpoint.Port, endpoint.Host, cancellationToken).ConfigureAwait(false);

            ctx.Provide("channelWebhookListener", listener);
            tools = ChannelTools.Apply(ctx, router);
            commands = ChannelCommands.Apply(ctx, router, listener);
            return BuildPluginDisposeBag(listener, commands, tools, adapterRegistrations, router, sharedHandler);
        }
        catch
        {
            await BuildPluginDisposeBag(listener, commands, tools, adapterRegistrations, router, sharedHandler)
                .DisposeAsync()
                .ConfigureAwait(false);
            throw;
        }
    }

    private static (ChannelWebhookListener Listener, List<IDisposable> Registrations) CreateListenerAndAdapters(
        ExternalChannelRouter router,
        HttpMessageHandler sharedHandler,
        ChannelsPluginConfig resolved,
        Logger logger)
    {
        HttpClient CreateHttpClient() => new(sharedHandler, disposeHandler: false);
        var github = new WebhookChannelAdapter(router, CreateHttpClient);
        var slack = new SlackChannelAdapter(router, CreateHttpClient);
        var discord = new DiscordChannelAdapter(router, CreateHttpClient);
        var feishu = new FeishuChannelAdapter(router, CreateHttpClient);
        var dingtalk = new DingTalkChannelAdapter(router, CreateHttpClient);
        var wecom = new WeComChannelAdapter(router, CreateHttpClient);
        IWebhookInboundAdapter[] inboundAdapters = [github, slack, discord, feishu, dingtalk, wecom];
        List<IDisposable> registrations =
        [
            router.RegisterAdapter(github),
            router.RegisterAdapter(slack),
            router.RegisterAdapter(discord),
            router.RegisterAdapter(feishu),
            router.RegisterAdapter(dingtalk),
            router.RegisterAdapter(wecom),
        ];
        var listener = new ChannelWebhookListener(
            inboundAdapters,
            resolved.AuthToken,
            resolved.AllowedCidrs,
            logger: logger);
        return (listener, registrations);
    }

    private static DisposeBag BuildPluginDisposeBag(
        ChannelWebhookListener? listener,
        IDisposable? commands,
        IDisposable? tools,
        List<IDisposable> adapterRegistrations,
        ExternalChannelRouter router,
        HttpMessageHandler? sharedHandler)
    {
        var bag = new DisposeBag();
        if (listener is not null)
            bag.Add((IAsyncDisposable)listener);
        if (commands is not null)
            bag.Add(commands);
        if (tools is not null)
            bag.Add(tools);
        foreach (var registration in adapterRegistrations)
            bag.Add(registration);
        bag.Add((IAsyncDisposable)router);
        if (sharedHandler is not null)
            bag.Add(sharedHandler);
        return bag;
    }

    private static void ApplyConfigSecrets(ExternalChannelRouter router, ChannelsPluginConfig config, Logger logger)
    {
        foreach (var (key, value) in config.Secrets)
        {
            if (value is string secretValue)
                router.SetSecret(key, secretValue);
            else
                logger.Warn(
                    $"channels config secrets['{key}'] ignored: expected a string value; nested mappings are not supported (use flat keys like '{key}:encryptKey', '{key}:signSecret', '{key}:botToken', or '<adapterKind>:botToken').");
        }
        SetIfPresent(router, "slack:botToken", config.SlackBotToken);
        SetIfPresent(router, "discord:botToken", config.DiscordBotToken);
        SetIfPresent(router, "wecom:webhookKey", config.WeComWebhookKey);
    }

    private static void SetIfPresent(ExternalChannelRouter router, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            router.SetSecret(key, value);
    }

    private static (string Host, int Port)? ResolveListenerEndpoint(ChannelsPluginConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ListenPrefix))
        {
            if (!Uri.TryCreate(config.ListenPrefix.Trim(), UriKind.Absolute, out var uri)
                || !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Invalid channels listenPrefix '{config.ListenPrefix}': only plain http:// URLs are supported (terminate TLS in a reverse proxy).");
            }
            if ((uri.AbsolutePath is not ("" or "/")) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            {
                throw new InvalidOperationException(
                    $"Invalid channels listenPrefix '{config.ListenPrefix}': omit paths, queries, and fragments (only host and port are bound; routes live under /webhooks/<adapter>).");
            }
            if (uri.Port is <= 0 or > 65535)
                throw new InvalidOperationException($"Invalid channels listenPrefix '{config.ListenPrefix}': specify a valid port.");
            return (uri.Host, uri.Port);
        }
        var host = string.IsNullOrWhiteSpace(config.ListenHost) ? "127.0.0.1" : config.ListenHost;
        return config.ListenPort > 0 ? (host, config.ListenPort) : null;
    }
}
