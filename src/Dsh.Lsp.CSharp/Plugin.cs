using Dsh.Lsp.Toolchain;
using Dsh.Plugins;
using Dsh.Runtime;

[assembly: DshPlugin("@deepseek-ai/dsh-lsp-csharp")]

namespace Dsh.Lsp.CSharp;

public sealed class Plugin : IDshPlugin
{
    public string[] Inject => [LspProviderRegistry.ServiceName];

    public IDisposable Apply(Context ctx, object? config)
    {
        var registry = ctx.Get<LspProviderRegistry>(LspProviderRegistry.ServiceName)
            ?? throw new InvalidOperationException("lspProviders is required for the C# LSP adapter");
        var toolchain = registry.Describe(new ToolchainDescriptor(
            "csharp-roslyn",
            ["csharp", "c#"],
            RoslynProbe.ResolvedDirectory));
        var types = new CSharpTypeProvider();
        var flow = new CSharpFlowProvider();
        return new Registration(
        [
            toolchain,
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
