using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-csharp")]

namespace Dsh.Lsp.CSharp;

/**
 * C# 的编译期 adapter: Roslyn 给出真实绑定、类型与引用。
 *
 * 与其它 adapter 一样由插件调度器排在 lspProviders 之后激活, 不靠宿主内联加载;
 * 找不到版本合得上的 Roslyn 时只报工具链缺失, 不注册 provider 与工具族。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the C# LSP adapter");
        var toolchain = RoslynToolchain.Resolve();
        var descriptor = registry.Describe(new ToolchainDescriptor(
            "csharp-roslyn",
            ["csharp", "c#"],
            toolchain.RoslynDirectory,
            Missing: toolchain.Missing));
        if (toolchain.RoslynDirectory is null)
            return descriptor;

        var types = new CSharpTypeProvider();
        var flow = new CSharpFlowProvider();
        return new Registration(
        [
            descriptor,
            registry.Register(
                "csharp-roslyn",
                new CSharpSyntaxTreeProvider(),
                types,
                flow,
                new CSharpDeclarationProvider(),
                new CSharpReferenceProvider(),
                languageIds: ["csharp", "c#"],
                priority: 100),
            registry.RegisterLanguage(new CSharpLanguageTools(types, flow)),
        ]);
    }

    private sealed class Registration(IReadOnlyList<IDisposable> registrations) : IDisposable
    {
        public void Dispose()
        {
            foreach (var registration in registrations)
                registration.Dispose();
        }
    }
}
