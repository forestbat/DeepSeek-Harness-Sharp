using Dsh.Runtime;
using Dsh.Core;
using Dsh.Plugins;
using Dsh.Subprocess;
using Dsh.Agent;

[assembly: DshPlugin(Dsh.Tools.Plugin.ToolBash)]
[assembly: DshPlugin(Dsh.Tools.Plugin.Subprocess)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolPwsh)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolFs)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolFsSearch)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolTodo)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolStrReplaceEditor)]
[assembly: DshPlugin(Dsh.Tools.Plugin.FsLocal)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolPowershell)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolWsl)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolWorkingDirectory)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolWorktree)]
[assembly: DshPlugin(Dsh.Tools.Plugin.ToolExternalEditor)]

namespace Dsh.Tools;

public sealed class Plugin(string packageName) : IDshPlugin
{
    internal const string ToolBash = "@deepseek-ai/dsh-tool-bash";
    internal const string Subprocess = "@deepseek-ai/dsh-subprocess";
    internal const string ToolPwsh = "@deepseek-ai/dsh-tool-pwsh";
    internal const string ToolFs = "@deepseek-ai/dsh-tool-fs";
    internal const string ToolFsSearch = "@deepseek-ai/dsh-tool-fs-search";
    internal const string ToolTodo = "@deepseek-ai/dsh-tool-todo";
    internal const string ToolStrReplaceEditor = "@deepseek-ai/dsh-tool-str-replace-editor";
    internal const string FsLocal = "@deepseek-ai/dsh-fs-local";
    internal const string ToolPowershell = "@deepseek-ai/dsh-tool-powershell";
    internal const string ToolWsl = "@deepseek-ai/dsh-tool-wsl";
    internal const string ToolWorkingDirectory = "@deepseek-ai/dsh-tool-working-directory";
    internal const string ToolWorktree = "@deepseek-ai/dsh-tool-worktree";
    internal const string ToolExternalEditor = "@deepseek-ai/dsh-tool-external-editor";

    public string[] Inject => packageName switch
    {
        Subprocess => [],
        ToolBash => [ToolRuntime.ServiceName, SystemPrompt.ServiceName, SubprocessService.ServiceName],
        ToolPwsh => [ToolRuntime.ServiceName, SystemPrompt.ServiceName, SubprocessService.ServiceName],
        ToolPowershell => [ToolRuntime.ServiceName, SystemPrompt.ServiceName, SubprocessService.ServiceName],
        ToolWsl => [ToolRuntime.ServiceName, SystemPrompt.ServiceName, SubprocessService.ServiceName],
        ToolFs => [ToolRuntime.ServiceName, SystemPrompt.ServiceName],
        ToolFsSearch => [ToolRuntime.ServiceName, SystemPrompt.ServiceName],
        ToolTodo => [ToolRuntime.ServiceName],
        ToolStrReplaceEditor => [ToolRuntime.ServiceName],
        FsLocal => [],
        ToolWorkingDirectory => [ToolRuntime.ServiceName, SystemPrompt.ServiceName],
        ToolWorktree => [ToolRuntime.ServiceName, SystemPrompt.ServiceName, SubprocessService.ServiceName],
        ToolExternalEditor => [ToolRuntime.ServiceName],
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    public IDisposable Apply(Context ctx, object? config) => packageName switch
    {
        Subprocess => RegisterSubprocess(ctx),
        ToolBash => BashTool.Register(ctx),
        ToolPwsh => PwshTool.Register(ctx),
        ToolPowershell => WindowsPowerShellTool.Register(ctx),
        ToolWsl => WslTool.Register(ctx),
        ToolFs => new CompositeDisposable(ReadTool.Register(ctx), ReadImageTool.Register(ctx), WriteTool.Register(ctx), EditTool.Register(ctx), ApplyPatchTool.Register(ctx)),
        ToolFsSearch => new CompositeDisposable(GlobTool.Register(ctx), GrepTool.Register(ctx)),
        ToolTodo => TodoWriteTool.Register(ctx, ConfigOf(config)?.GetValueOrDefault("allowParallelInProgress") as bool? ?? true),
        ToolStrReplaceEditor => StrReplaceEditorTool.Register(ctx, StrReplaceEditorConfigFrom(config)),
        FsLocal => LocalFsService.Register(ctx, ConfigOf(config)?.GetValueOrDefault("cwd") as string),
        ToolWorkingDirectory => WorkingDirectoryTool.Register(ctx),
        ToolWorktree => WorktreeTool.Register(ctx),
        ToolExternalEditor => ExternalEditorTool.Register(ctx),
        _ => throw new InvalidOperationException($"Unknown DSH package '{packageName}'."),
    };

    private static IReadOnlyDictionary<string, object?>? ConfigOf(object? config)
        => config as IReadOnlyDictionary<string, object?>;

    private static IDisposable RegisterSubprocess(Context ctx)
    {
        _ = new SubprocessService(ctx);
        return new NoopDisposable();
    }

    private static StrReplaceEditorConfig StrReplaceEditorConfigFrom(object? config)
    {
        var dict = ConfigOf(config);
        return new StrReplaceEditorConfig
        {
            MaxOutputChars = dict?.GetValueOrDefault("maxOutputChars") is long maxOutputChars
                ? (int)maxOutputChars
                : new StrReplaceEditorConfig().MaxOutputChars,
            Description = dict?.GetValueOrDefault("description") as string,
        };
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}