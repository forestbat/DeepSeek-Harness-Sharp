using Dsh.Runtime;
using Dsh.Boot;
using Dsh.Plugins;
using Dsh.Workspace;

[assembly: DshPlugin("@deepseek-ai/dsh-tui")]

namespace Dsh.Tui;

[DshEntrypoint("tui")]
public sealed class Plugin : IDshPlugin, IDshEntrypoint
{
    public string[] Inject => [];

    public IDisposable Apply(Context ctx, object? config) => new CallbackDisposable();

    public Task<int> RunAsync(HarnessApp app, PluginEntrypointOptions options, CancellationToken cancellationToken)
    {
        // 宿主由组合根拉起并连上(`RunEntrypointAsync` → `ConnectLocalHostAsync` → `HostAutostart`),
        // 这里只读它: TUI 与 GUI 一样, 没有"自己当 harness"的形态。
        var localHost = app.Ctx.GetProp(WorkspaceHostProp.Name) as IWorkspaceHost;
        app.Ctx.LoggerFor("tui").Info("session source: %s", localHost is null ? "missing host" : "host");
        return TuiRunner.Run(app, options.Cwd, options.Gpu, options.Shell, options.GpuScreenshotPath, options.GpuCard, options.GpuCapturePlanPath, options.ResumeSessionId, localHost);
    }

    private sealed class CallbackDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}



