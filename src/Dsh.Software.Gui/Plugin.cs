using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using Dsh.Gui;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-software-gui")]

namespace Dsh.Software.Gui;

public sealed class Plugin : IDshPlugin
{
    private const string PageIconPath = "M12,3 L20,7.5 L20,16.5 L12,21 L4,16.5 L4,7.5 Z M12,12 L20,7.5 M12,12 L4,7.5 M12,12 L12,21";

    public string[] Inject => [GuiWorkbench.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var workbench = ctx.Get<GuiWorkbench>(GuiWorkbench.ServiceName)!;
        var templateHandle = workbench.RegisterDataTemplate(new SoftwarePageDataTemplate());
        var pageHandle = workbench.RegisterPage(
            "software",
            "软件管理",
            context => new SoftwarePageViewModel(workbench.Fleet, context.Machine),
            () => StreamGeometry.Parse(PageIconPath));

        return new CallbackDisposable(() =>
        {
            pageHandle.Dispose();
            templateHandle.Dispose();
        });
    }

    private sealed class SoftwarePageDataTemplate : IDataTemplate
    {
        public Control? Build(object? param) => param is SoftwarePageViewModel ? new SoftwarePageView() : null;

        public bool Match(object? data) => data is SoftwarePageViewModel;
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                onDispose();
        }
    }
}
