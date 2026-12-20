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

        // 端点建在装配给出的注册表上: 各 adapter 插件稍后注册的也是这一个实例。
        var host = LspMcpServer.HostOf(config);
        var port = LspMcpServer.PortOf(config);
        try
        {
            return new Registration(
                capability,
                LspMcpServer.Start(capability.Providers, host, port, Environment.CurrentDirectory, LspLimits.From(config)));
        }
        catch (Exception error) when (error is System.Net.HttpListenerException or System.Net.Sockets.SocketException)
        {
            // 端口已被占用通常是"本机已有一个 harness 在提供服务": 能力照常装配, 只是本进程不再监听。
            ctx.LoggerFor().Warn($"LSP MCP endpoint {LspMcpServer.Url(host, port)} is unavailable: {error.Message}");
            return capability;
        }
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
