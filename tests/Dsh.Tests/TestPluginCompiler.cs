using Dsh.Plugins;
using Dsh.Plugins.Generator;
using Dsh.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Dsh.Tests;

/** 端到端编译插件源码的共享脚手架: 引用的都是本进程真实程序集, 可选先跑 DshPluginCatalogGenerator。 */
internal static class TestPluginCompiler
{
    /** 编译并落盘成程序集文件; 生成器或编译报错即断言失败。 */
    public static void Emit(
        string outputPath,
        string assemblyName,
        string source,
        IEnumerable<MetadataReference>? extraReferences = null,
        bool runPluginGenerator = true)
    {
        var compilation = CreateCompilation(assemblyName, source, extraReferences ?? []);
        if (runPluginGenerator)
        {
            CSharpGeneratorDriver.Create(new DshPluginCatalogGenerator())
                .RunGeneratorsAndUpdateCompilation(compilation, out var updated, out var generatorDiagnostics);
            Assert.DoesNotContain(generatorDiagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            compilation = (CSharpCompilation)updated;
        }
        var emit = compilation.Emit(outputPath);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
    }

    /** 只跑目录生成器, 把生成的文件树与诊断交回给生成器用例断言。 */
    public static GeneratorDriverRunResult RunCatalogGenerator(
        string assemblyName,
        string source,
        IEnumerable<MetadataReference>? extraReferences = null)
        => CSharpGeneratorDriver.Create(new DshPluginCatalogGenerator())
            .RunGenerators(CreateCompilation(assemblyName, source, extraReferences ?? []))
            .GetRunResult();

    /** 编译插件源码必带的契约引用: 插件抽象与运行时。 */
    public static MetadataReference[] PluginContractReferences() =>
    [
        MetadataReference.CreateFromFile(typeof(IDshPlugin).Assembly.Location),
        MetadataReference.CreateFromFile(typeof(Context).Assembly.Location),
    ];

    private static CSharpCompilation CreateCompilation(string assemblyName, string source, IEnumerable<MetadataReference> extraReferences)
        => CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            TrustedReferences().Concat(extraReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    private static MetadataReference[] TrustedReferences() =>
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => !string.IsNullOrEmpty(path))
            .Distinct(StringComparer.Ordinal)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
    ];
}
