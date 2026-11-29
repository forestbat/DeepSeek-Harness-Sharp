using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Runtime;

namespace Dsh.Lsp.Tools;

/**
 * 按信息类型注册工具: 每个工具只答一类问题, 输出形状固定。
 *
 * lsp_refactor 是唯一的写路径, 默认预览; 其余工具只读。
 */
public static class LspToolSet
{
    public static IDisposable Register(Context context, LspProviderRegistry? providers = null)
    {
        var tools = context.Get<ToolRuntime>(ToolRuntime.ServiceName, false);
        if (tools is null)
            return new NoopDisposable();

        var session = new LspToolSession(providers);
        var registrations = new List<IDisposable>
        {
            tools.Register(LspCapabilitiesTool.Definition(session)),
            tools.Register(LspOutlineTool.Definition(session)),
            tools.Register(LspNodeTool.Definition(session)),
            tools.Register(LspSyntaxTool.Definition(session)),
            tools.Register(LspSymbolTool.Definition(session)),
            tools.Register(LspTypesTool.Definition(session)),
            tools.Register(LspReferencesTool.Definition(session)),
            tools.Register(LspHierarchyTool.Definition(session)),
            tools.Register(LspDiagnosticsTool.Definition(session)),
            tools.Register(LspSearchTool.Definition(session)),
            tools.Register(LspRefactorTool.Definition(session)),
        };
        // Rust 的语义只存在于活动会话里 (rust-analyzer 的自定义请求), 所以这两件由会话自己注册。
        if (RustToolchain.Available())
        {
            foreach (var definition in RustToolchain.Create(session))
                registrations.Add(tools.Register(definition));
        }

        // 语言专属工具族由 adapter 注册: 没装 adapter 就没有这些工具。
        foreach (var definition in providers?.LanguageTools ?? [])
            registrations.Add(tools.Register(definition));
        return new Registration(registrations, session);
    }

    private sealed class Registration(IReadOnlyList<IDisposable> registrations, LspToolSession session) : IDisposable
    {
        public void Dispose()
        {
            foreach (var registration in registrations)
                registration.Dispose();
            session.Dispose();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
