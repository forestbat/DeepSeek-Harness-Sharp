using Dsh.Runtime;
using Dsh.Boot;
using Dsh.Plugins;
using Dsh.Workspace;

[assembly: DshPlugin("@deepseek-ai/dsh-gui")]

namespace Dsh.Gui;

[DshEntrypoint("gui")]
public sealed class Plugin : IDshPlugin, IDshEntrypoint
{
    public string[] Inject => [IWorkspaceProvider.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var workbench = new GuiWorkbench();
        var provided = ctx.Provide(GuiWorkbench.ServiceName, workbench);
        var flush = ctx.Provide(Dsh.Boot.HarnessPluginManager.UiFlushServiceName, (Func<CancellationToken, Task>)workbench.FlushAsync);
        return new PluginScope(workbench, provided, flush);
    }

    public Task<int> RunAsync(HarnessApp app, PluginEntrypointOptions options, CancellationToken cancellationToken)
        => GuiRunner.Run(app, options.Cwd, options.ResumeSessionId, options.StartLocalHost, options.RestartLocalHost);

    private sealed class PluginScope(GuiWorkbench workbench, EffectHandle provided, EffectHandle flush) : IDisposable
    {
        public void Dispose()
        {
            flush.Dispose();
            provided.Dispose();
            workbench.Dispose();
        }
    }
}
