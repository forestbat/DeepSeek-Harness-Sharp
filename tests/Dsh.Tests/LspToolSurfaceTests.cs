using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Lsp;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Language;
using Dsh.Lsp.Tools;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 工具面契约: 十一个语言无关工具各自只答一类信息, 名字、参数与披露形状固定。
 *
 * 这里只验注册结果与 schema, 不跑真实语言服务器 —— 结构行为由 LspStructuredTests 覆盖。
 */
public sealed class LspToolSurfaceTests
{
    private static readonly string[] Expected =
    [
        "lsp_capabilities",
        "lsp_outline",
        "lsp_node",
        "lsp_syntax",
        "lsp_symbol",
        "lsp_types",
        "lsp_references",
        "lsp_hierarchy",
        "lsp_diagnostics",
        "lsp_search",
        "lsp_refactor",
    ];

    [Fact]
    public void Register_ExposesOneToolPerInformationType()
    {
        var (ctx, tools, registration) = CreateRuntime();
        using (registration)
        {
            var names = tools.All()
                .Select(tool => tool.Name)
                .Where(name => name.StartsWith("lsp_", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(Expected.Order(StringComparer.Ordinal).ToArray(), names);
        }

        _ = ctx;
    }

    [Fact]
    public void EveryTool_AsksForAPathAndDeclaresAnObjectOutput()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            foreach (var tool in LspTools(tools))
            {
                var properties = tool.Parameters["properties"]!.AsObject();
                Assert.True(properties.ContainsKey("path"), $"{tool.Name} must accept path");
                Assert.Equal("object", tool.Output.Schema["type"]!.GetValue<string>());
            }
        }
    }

    [Fact]
    public void OnlyRefactorTool_DeclaresWriteTargets()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            var writers = LspTools(tools)
                .Where(tool => tool.WriteTargets is not null)
                .Select(tool => tool.Name)
                .ToArray();
            Assert.Equal(["lsp_refactor"], writers);
        }
    }

    [Fact]
    public void RefactorTool_PreviewsByDefault()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            var refactor = tools.Get("lsp_refactor")!;
            var properties = refactor.Parameters["properties"]!.AsObject();
            Assert.Equal("boolean", properties["apply"]!["type"]!.GetValue<string>());

            using var document = System.Text.Json.JsonDocument.Parse("""{"path":"a.cs"}""");
            Assert.Empty(refactor.WriteTargets!(document.RootElement, default!));
        }
    }

    [Fact]
    public void Tools_DoNotShareOneCatchAllOperationParameter()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            var withOperation = LspTools(tools)
                .Where(tool => tool.Parameters["properties"]!.AsObject().ContainsKey("operation"))
                .Select(tool => tool.Name)
                .ToArray();
            Assert.Empty(withOperation);
        }
    }

    [Fact]
    public void EveryTool_DeclaresATimeoutAndAGroup()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            foreach (var tool in LspTools(tools))
            {
                Assert.NotNull(tool.TimeoutMs);
                Assert.NotNull(tool.Disclosure);
                Assert.StartsWith("lsp:", tool.Disclosure!.Group, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Tools_AreGroupedByInformationType()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            var groups = LspTools(tools)
                .GroupBy(tool => tool.Disclosure!.Group, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Select(tool => tool.Name).Order(StringComparer.Ordinal).ToArray());

            Assert.Equal(
                ["lsp_capabilities", "lsp_node", "lsp_outline", "lsp_syntax"],
                groups["lsp:structure"]);
            Assert.Equal(["lsp_symbol", "lsp_types"], groups["lsp:types"]);
            Assert.Equal(
                ["lsp_diagnostics", "lsp_hierarchy", "lsp_references", "lsp_search"],
                groups["lsp:graph"]);
            Assert.Equal(["lsp_refactor"], groups["lsp:edit"]);
        }
    }

    [Fact]
    public void WithoutAnAdapter_OnlyLanguageAgnosticToolsAppear()
    {
        var (_, tools, registration) = CreateRuntime();
        using (registration)
        {
            Assert.DoesNotContain(LspTools(tools), tool => tool.Name.Contains('_') && tool.Name.StartsWith("csharp", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void LanguageAdapter_BringsItsOwnToolFamily()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var providers = new LspProviderRegistry(ctx);
        using (providers.RegisterLanguage(new FakeLanguageTools()))
        using (LspToolSet.Register(ctx, providers))
        {
            var names = tools.All().Select(tool => tool.Name).ToArray();
            Assert.Contains("lsp_outline", names);
            Assert.Contains("fixture_members", names);
            Assert.Equal("lsp:fixture", tools.Get("fixture_members")!.Disclosure!.Group);
        }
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
    public void LanguageTools_AreNamedPerLanguageAndGroupedTogether()
    {
        var providers = new LspProviderRegistry(new Context());
        using (providers.RegisterLanguage(new LspLanguageTools(LspLanguageProfiles.Java, null, null)))
        {
            var names = providers.LanguageTools.Select(tool => tool.Name).ToArray();
            Assert.Equal(["java_type_system"], names);
            Assert.Equal("lsp:java", providers.LanguageTools[0].Disclosure!.Group);
        }
    }

    private sealed class FakeLanguageTools : Dsh.Lsp.Analysis.ILanguageToolProvider
    {
        public Dsh.Lsp.Analysis.LanguageInfoProfile Profile { get; } = new(
            "fixture",
            Dsh.Lsp.Analysis.LanguageTypeSystem.Nominal,
            Dsh.Lsp.Analysis.LanguageGenerics.Invariant,
            Dsh.Lsp.Analysis.LanguageNullability.None,
            Dsh.Lsp.Analysis.LanguageOverloads.FullResolution,
            Dsh.Lsp.Analysis.LanguageConversions.Implicit,
            Dsh.Lsp.Analysis.LanguageMemberKinds.Method,
            Dsh.Lsp.Analysis.LanguageFlowFeatures.None);

        public IReadOnlyList<ToolDefinition> CreateTools() =>
        [
            new()
            {
                Name = "fixture_members",
                Description = "List members.",
                Parameters = LspToolSupport.Parameters(new JsonObject { ["path"] = LspToolSupport.PathParameter() }, "path"),
                Output = LspToolSupport.Output(),
                Execute = (_, _) => Task.FromResult<object?>(new JsonObject()),
                Disclosure = new ToolDisclosure("lsp:fixture", "Fixture members."),
            },
        ];
    }


    private static IEnumerable<ToolDefinition> LspTools(ToolRuntime tools)
        => tools.All().Where(tool => tool.Name.StartsWith("lsp_", StringComparison.Ordinal));

    private static (Context Ctx, ToolRuntime Tools, IDisposable Registration) CreateRuntime()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var tools = new ToolRuntime(ctx);
        var registration = LspToolSet.Register(ctx);
        return (ctx, tools, registration);
    }
}
