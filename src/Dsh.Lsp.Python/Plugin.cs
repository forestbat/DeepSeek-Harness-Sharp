using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-python")]

namespace Dsh.Lsp.Python;

/**
 * Python 的编译期 adapter: 语义来自 CPython 自己的 ast 与 typing。
 *
 * 找不到解释器时不注册任何语义 provider, 该语言的专属工具由 Dsh.Lsp 的服务器档 profile 提供。
 */
public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the Python LSP adapter");
        var install = PythonInterpreter.Found();
        var toolchain = registry.Describe(ToolchainDescriptor.For(
            "python-ast",
            ["python"],
            install,
            install is null ? "no python interpreter found: check the project virtualenv, VIRTUAL_ENV, PATH, or a known install location" : null));
        if (install is null)
            return toolchain;

        return new Registration(
            toolchain,
            registry.Register(
                "python-ast",
                structuredType: new PythonTypeProvider(),
                flow: new PythonFlowProvider(),
                declarations: new PythonDeclarationProvider(),
                references: new PythonReferenceProvider(),
                languageIds: ["python"],
                priority: 100));
    }

    private sealed class Registration(IDisposable toolchain, IDisposable providers) : IDisposable
    {
        public void Dispose()
        {
            providers.Dispose();
            toolchain.Dispose();
        }
    }
}
