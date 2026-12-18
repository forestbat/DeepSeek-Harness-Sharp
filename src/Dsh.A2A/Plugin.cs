using Dsh.Runtime;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Plugins;
using Dsh.Agent;

[assembly: DshPlugin("@deepseek-ai/dsh-a2a")]

namespace Dsh.A2A;

public sealed class Plugin : IDshPlugin
{
    private const string EndpointKey = "a2aEndpoint";

    public string[] Inject => [AgentRegistry.ServiceName, SessionStore.ServiceName, ToolRuntime.ServiceName, SystemPrompt.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var home = (ctx.GetProp("harnessOptions") as HarnessOptions)?.Home ?? HarnessHome.Resolve();
        var settings = TryLoadSettings(ctx, home);
        if (settings?.A2a is not { } a2a)
            return new CallbackDisposable();
        var disposables = new List<IDisposable>();
        try
        {
            if (a2a.Enabled || a2a.Remotes.Count > 0)
            {
                var clientTools = new A2aClientTools(a2a.Remotes, OutboundProxy.FromContext(ctx));
                disposables.Add(clientTools.Client);
                disposables.Add(clientTools.Register(ctx));
                if (ctx.Get<IAgentExecutionRouter>(IAgentExecutionRouter.ServiceName, false) is { } router)
                    disposables.Add(router.RegisterBackend(new A2aAgentExecutionBackend(a2a.Remotes, clientTools.Client)));
            }
            if (a2a.Enabled)
            {
                // A2A 服务端每来一个任务就建一个会话: 只有会话归属进程(宿主)才能做这件事, UI 进程组合进来也不该监听端口。
                if (!SessionOwnership.Owns(ctx))
                {
                    ctx.LoggerFor("a2a").Info("a2a endpoint stays on the host: this process composes without owning sessions");
                    return new DisposableBundle([.. disposables]);
                }
                var (provider, model) = ResolveDefaults(ctx, settings);
                var handler = new DshAgentHandler(ctx, provider, model);
                var options = new A2aHostOptions(a2a.Host ?? "127.0.0.1", a2a.Port, a2a.PublicUrl, a2a.AuthToken)
                {
                    Skill = new A2aSkillOptions(
                        a2a.SkillId ?? "coding",
                        a2a.SkillName ?? "Coding",
                        a2a.SkillDescription ?? "General software engineering assistance",
                        a2a.SkillTags.Count > 0 ? a2a.SkillTags : null),
                };
                var host = new A2aHost(handler, options);
                disposables.Add(new CallbackDisposable(() =>
                {
                    host.Dispose();
                    handler.Dispose();
                }));
                host.Start();
                ctx.Root.SetOwn(EndpointKey, host.Endpoint);
                ctx.LoggerFor("a2a").Info($"a2a server listening on {host.Endpoint}");
            }
            return new DisposableBundle([.. disposables]);
        }
        catch
        {
            new DisposableBundle([.. disposables]).Dispose();
            throw;
        }
    }

    private static HarnessSettings? TryLoadSettings(Context ctx, HarnessHome home)
    {
        try
        {
            return HarnessSettings.Load(home);
        }
        catch (Exception error)
        {
            ctx.LoggerFor("a2a").Warn($"failed to read a2a settings: {error.Message}");
            return null;
        }
    }

    private static (string? Provider, string? Model) ResolveDefaults(Context ctx, HarnessSettings settings)
    {
        if (ctx.GetProp("harnessOptions") is not HarnessOptions options)
            return (null, null);
        var fallback = settings.ResolveDefaultModel();
        return (options.Provider ?? fallback?.Provider, options.Model ?? fallback?.Model);
    }

    private sealed class CallbackDisposable(Action? dispose = null) : IDisposable
    {
        public void Dispose() => dispose?.Invoke();
    }

    private sealed class DisposableBundle(params IDisposable[] disposables) : IDisposable
    {
        public void Dispose()
        {
            for (var index = disposables.Length - 1; index >= 0; index--)
                disposables[index].Dispose();
        }
    }
}
