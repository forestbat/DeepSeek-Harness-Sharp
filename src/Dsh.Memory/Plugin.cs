using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Plugins;
using Dsh.Runtime;
using Dsh.Agent;

[assembly: DshPlugin("@deepseek-ai/dsh-memory")]

namespace Dsh.Memory;

/** 项目记忆插件:按 settings.yaml 提供 IMemoryStore 与 ProjectMemory,注册 memory_save 工具与回合末自动捕获。 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [ToolRuntime.ServiceName, SystemPrompt.ServiceName, LlmRuntime.ServiceName, SessionStore.ServiceName];

    public Type ConfigType => typeof(MemoryPluginConfig);

    public IDisposable Apply(Context ctx, object? config)
    {
        var harnessOptions = ctx.GetProp("harnessOptions") as HarnessOptions
            ?? throw new InvalidOperationException("harnessOptions is required for the memory plugin");
        var pluginConfig = config as MemoryPluginConfig ?? MemoryPluginConfig.Resolve(config);
        var workspace = new MemoryWorkspace(pluginConfig);
        ctx.Provide(MemoryServices.Provider, workspace);
        var saveTool = MemorySaveTool.Register(ctx, workspace.For);
        var readTool = MemoryReadTool.Register(ctx, workspace.For);
        var capture = new MemoryCapture(ctx, session => workspace.For(session.Header.Cwd), harnessOptions, pluginConfig.ToLimits());
        return new Bundle(workspace, capture, saveTool, readTool);
    }

    private sealed class Bundle(IDisposable? store, params IDisposable[] parts) : IDisposable
    {
        public void Dispose()
        {
            foreach (var part in parts)
                part.Dispose();
            store?.Dispose();
        }
    }
}
