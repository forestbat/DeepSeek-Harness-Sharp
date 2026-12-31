using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin(Dsh.Lsp.LspCapability.PackageName)]

namespace Dsh.Lsp;

/**
 * LSP 是能力, 不是入口: 提供 LSP 服务与工具面。
 *
 * 工具面不再注册进 agent 的工具运行时, 而是以 MCP 的 streamable-http 端点对外提供
 * (`plugins."@deepseek-ai/dsh-lsp"` 的 mcp_host / mcp_port / mcp_enabled 决定地址与开关,
 * max_live_workspaces / max_live_sessions 决定常驻语言服务器副本的容量上限),
 * 用户按 settings.yaml 的 mcp 段接入, 与其它 MCP server 地位相同。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [];

    public IDisposable Apply(Context ctx, object? config)
    {
        var capability = LspCapability.Create(ctx, config);
        if (!LspMcpServer.EnabledOf(config))
            return capability;

        // 端点跟着会话归属进程(宿主)常驻: UI 进程组合插件但不跑会话, 抢到端口后一关闭就把还在跑的宿主断掉(连接被拒)。
        if (!SessionOwnership.Owns(ctx))
        {
            ctx.LoggerFor().Info("LSP MCP endpoint stays on the host: this process composes without owning sessions");
            return capability;
        }

        // 端点建在装配给出的注册表上: 各 adapter 插件稍后注册的也是这一个实例。
        var host = LspMcpServer.HostOf(config);
        var port = LspMcpServer.PortOf(config);
        return new Registration(
            capability,
            LspMcpServer.Start(capability.Providers, host, port, Environment.CurrentDirectory, LspLimits.From(config), ctx.LoggerFor()));
    }

    private sealed class Registration(IDisposable capability, IDisposable endpoint) : IDisposable
    {
        public void Dispose()
        {
            endpoint.Dispose();
            capability.Dispose();
        }
    }
}
