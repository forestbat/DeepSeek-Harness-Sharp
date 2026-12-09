using System.Text.Json.Nodes;
using Dsh.Lsp;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Language;
using Dsh.Lsp.Tools;
using Context = Dsh.Runtime.Context;

namespace Dsh.Tests;

/**
 * 工具面契约: 十一个语言无关工具各自只答一类信息, 名字与参数固定。
 *
 * 工具经 MCP server 暴露, 名字不带 "lsp_" 前缀: 客户端注册时会加上自己的前缀,
 * 模型侧看到的是 mcp_lsp_outline 这类名字。
 */
public sealed class LspToolSurfaceTests
{
    private static readonly string[] Expected =
    [
        "capabilities",
        "diagnostics",
        "hierarchy",
        "node",
        "outline",
        "refactor",
        "references",
        "search",
        "symbol",
        "syntax",
        "types",
    ];

    [Fact]
    public void Register_ExposesOneToolPerInformationType()
    {
        using var surface = LspTestSurface.ForLanguages();
        Assert.Equal(Expected, surface.Names.Where(name => !name.StartsWith("rust_", StringComparison.Ordinal)).ToArray());
    }

    [Fact]
    public void EveryTool_AsksForAPath()
    {
        using var surface = LspTestSurface.ForLanguages();
        foreach (var tool in surface.Surface.Tools)
            Assert.True(tool.Parameters["properties"]!.AsObject().ContainsKey("path"), $"{tool.Name} must accept path");
    }

    [Fact]
    public void OnlyRefactorTool_TakesAnApplySwitch()
    {
        using var surface = LspTestSurface.ForLanguages();
        var writers = surface.Surface.Tools
            .Where(tool => tool.Parameters["properties"]!.AsObject().ContainsKey("apply"))
            .Select(tool => tool.Name)
            .ToArray();
        Assert.Equal(["refactor"], writers);
        Assert.Equal("boolean", surface.Tool("refactor").Parameters["properties"]!["apply"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Tools_DoNotShareOneCatchAllOperationParameter()
    {
        using var surface = LspTestSurface.ForLanguages();
        var withOperation = surface.Surface.Tools
            .Where(tool => tool.Parameters["properties"]!.AsObject().ContainsKey("operation"))
            .Select(tool => tool.Name)
            .ToArray();
        Assert.Empty(withOperation);
    }

    [Fact]
    public void WithoutAnAdapter_OnlyLanguageAgnosticToolsAppear()
    {
        using var surface = LspTestSurface.ForLanguages();
        Assert.DoesNotContain(surface.Names, name => name.StartsWith("csharp", StringComparison.Ordinal));
    }

    [Fact]
    public void LanguageAdapter_BringsItsOwnToolFamily()
    {
        using var surface = LspTestSurface.ForLanguages(new FakeLanguageTools());
        Assert.Contains("outline", surface.Names);
        Assert.Contains("fixture_members", surface.Names);
    }

    /** adapter 插件晚于端点装配是常态: 后到的语言族必须立刻出现在清单里。 */
    [Fact]
    public void LanguageFamily_RegisteredAfterTheSurfaceStillAppears()
    {
        using var surface = LspTestSurface.ForLanguages();
        Assert.DoesNotContain("fixture_members", surface.Names);
        using (surface.Providers.RegisterLanguage(new FakeLanguageTools()))
            Assert.Contains("fixture_members", surface.Names);
    }

    [Fact]
    public void BuiltInLanguageFamilies_DeclareOnlyWhatEachLanguageHas()
    {
        var java = LspLanguageProfiles.Java;
        var typeScript = LspLanguageProfiles.TypeScript;
        var rust = LspLanguageProfiles.Rust;

        // 擦除与通配符是 Java 泛型的真实形态; TS 是结构类型; Rust 泛型不型变。
        Assert.True(java.Generics.HasFlag(LanguageGenerics.Erasure));
        Assert.True(java.Generics.HasFlag(LanguageGenerics.Wildcards));
        Assert.Equal(LanguageTypeSystem.Structural, typeScript.TypeSystem);
        Assert.Equal(LanguageGenerics.Invariant, rust.Generics);
        Assert.NotEqual(LanguageNullability.None, rust.Nullability);
    }

    [Fact]
    public void LanguageTools_AreNamedPerLanguage()
    {
        var providers = new LspProviderRegistry(new Context());
        using (providers.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Java, null, null)))
        {
            var names = providers.LanguageTools.Select(tool => tool.Name).ToArray();
            Assert.Equal(["java_type_system"], names);
        }
    }

    /**
     * adapter 插件是并行激活的, 端点同时在请求线程上枚举语言族:
     * 两个方向都不能踩到 "Collection was modified"(真实进程里 tools/list 曾因此 500)。
     */
    [Fact]
    public async Task LanguageTools_CanBeEnumeratedWhileAdaptersRegister()
    {
        var providers = new LspProviderRegistry(new Context());
        using var stop = new CancellationTokenSource();
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                _ = providers.LanguageTools.Count;
                _ = providers.AdaptersFor("java").Count;
                _ = providers.Snapshot().Zone;
            }
        });
        try
        {
            for (var index = 0; index < 200; index++)
            {
                using var registration = providers.RegisterLanguage(
                    new LspLanguageTools(LspLanguageProfiles.Java, null, null));
            }
        }
        finally
        {
            stop.Cancel();
            await reader;
        }
    }

    private sealed class FakeLanguageTools : ILanguageToolProvider
    {
        public LanguageInfoProfile Profile { get; } = new(
            "fixture",
            LanguageTypeSystem.Nominal,
            LanguageGenerics.Invariant,
            LanguageNullability.None,
            LanguageOverloads.FullResolution,
            LanguageConversions.Implicit,
            LanguageMemberKinds.Method,
            LanguageFlowFeatures.None);

        public IReadOnlyList<LspTool> CreateTools() =>
        [
            new()
            {
                Name = "fixture_members",
                Description = "List members.",
                Parameters = LspToolSupport.Parameters(new JsonObject { ["path"] = LspToolSupport.PathParameter() }, "path"),
                Execute = (_, _) => Task.FromResult<object?>(new JsonObject()),
            },
        ];
    }
}
