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
        var router = new ExternalChannelRouter(ctx, channelsDirectory: resolved.ChannelsDir);
        ApplyConfigSecrets(router, resolved);

        var sharedHandler = OutboundProxy.FromContext(ctx).CreateHandler();
        HttpClient CreateHttpClient() => new(sharedHandler, disposeHandler: false);
        var github = new WebhookChannelAdapter(router, CreateHttpClient);
        var slack = new SlackChannelAdapter(router, CreateHttpClient);
        var discord = new DiscordChannelAdapter(router, CreateHttpClient);
        var feishu = new FeishuChannelAdapter(router, CreateHttpClient);
        var dingtalk = new DingTalkChannelAdapter(router, CreateHttpClient);
        var wecom = new WeComChannelAdapter(router, CreateHttpClient);

        List<IDisposable> adapterRegistrations =
        [
            router.RegisterAdapter(github),
            router.RegisterAdapter(slack),
            router.RegisterAdapter(discord),
            router.RegisterAdapter(feishu),
            router.RegisterAdapter(dingtalk),
            router.RegisterAdapter(wecom),
        ];

        var listener = new ChannelWebhookListener(
            github,
            slack,
            discord,
            resolved.AuthToken,
            feishu: feishu,
            dingtalk: dingtalk,
            wecom: wecom);
        ctx.Provide("channelWebhookListener", listener);

        if (ResolveListenerEndpoint(resolved) is { } target)
            await listener.StartListenerAsync(target.Port, target.Host, cancellationToken).ConfigureAwait(false);

        var tools = ChannelTools.Apply(ctx, router);
        var commands = ChannelCommands.Apply(ctx, router, listener);
        return new DisposeBag([listener, commands, tools, ..adapterRegistrations, router, sharedHandler]);
    }

    private static void ApplyConfigSecrets(ExternalChannelRouter router, ChannelsPluginConfig config)
    {
        foreach (var (key, value) in config.Secrets)
        {
            if (value is string secretValue)
                router.SetSecret(key, secretValue);
        }
        SetIfPresent(router, "slack:botToken", config.SlackBotToken);
        SetIfPresent(router, "discord:botToken", config.DiscordBotToken);
        SetIfPresent(router, "feishu:botToken", config.FeishuBotToken);
        SetIfPresent(router, "dingtalk:botToken", config.DingTalkBotToken);
        SetIfPresent(router, "wecom:webhookKey", config.WeComWebhookKey);
    }

    private static void SetIfPresent(ExternalChannelRouter router, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            router.SetSecret(key, value);
    }

    private static (string Host, int Port)? ResolveListenerEndpoint(ChannelsPluginConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.ListenPrefix)
            && Uri.TryCreate(config.ListenPrefix, UriKind.Absolute, out var uri))
        {
            return (uri.Host, uri.Port);
        }
        var host = string.IsNullOrWhiteSpace(config.ListenHost) ? "127.0.0.1" : config.ListenHost;
        return config.ListenPort > 0 ? (host, config.ListenPort) : null;
    }
}
