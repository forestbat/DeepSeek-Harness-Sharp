using Dsh.Lsp.Analysis;
using Dsh.Lsp.Clang;
using Dsh.Lsp.Go;
using Dsh.Lsp.Java;
using Dsh.Lsp.Language;
using Dsh.Lsp.PowerShell;
using Dsh.Lsp.TypeScript;

namespace Dsh.Tests;

/**
 * 每门语言都要满足的三条契约, 表驱动一遍覆盖全部语言:
 * 档位自述与语言实际成立的语义一致, 工具族只出自己真有的工具, 工具链缺席时说明原因而不是假装可用。
 *
 * 逐语言的语义断言(Go 的字节列与 go/cfg、Java 擦除、C 与 C++ 之别、TS 结构类型、
 * Rust 宏展开、Swift 跨文件、PowerShell 数据族)各留原处, 那是实现被改动时唯一的防线。
 */
public sealed class LspLanguageContractTests
{
    /** 一份 profile 的自述: 类型系统、泛型、可空、重载、转换表。 */
    [Theory]
    [InlineData("go", LanguageTypeSystem.Nominal, LanguageGenerics.Invariant, LanguageNullability.None, LanguageOverloads.None, LanguageConversions.Explicit | LanguageConversions.Implicit)]
    [InlineData("java", LanguageTypeSystem.Nominal, LanguageGenerics.Erasure | LanguageGenerics.Wildcards, LanguageNullability.Annotation, LanguageOverloads.FullResolution, LanguageConversions.Boxing | LanguageConversions.UserDefined)]
    [InlineData("c", LanguageTypeSystem.Nominal, LanguageGenerics.None, LanguageNullability.None, LanguageOverloads.None, LanguageConversions.Implicit | LanguageConversions.Explicit)]
    [InlineData("cpp", LanguageTypeSystem.Nominal, LanguageGenerics.Invariant, LanguageNullability.None, LanguageOverloads.FullResolution, LanguageConversions.Implicit | LanguageConversions.Explicit | LanguageConversions.UserDefined)]
    [InlineData("typescript", LanguageTypeSystem.Structural, LanguageGenerics.DeclarationSiteVariance, LanguageNullability.OptionType, LanguageOverloads.CandidateList, LanguageConversions.None)]
    [InlineData("javascript", LanguageTypeSystem.Gradual, LanguageGenerics.None, LanguageNullability.OptionType, LanguageOverloads.Arity, LanguageConversions.Coercion)]
    [InlineData("powershell", LanguageTypeSystem.Gradual, LanguageGenerics.None, LanguageNullability.None, LanguageOverloads.FullResolution, LanguageConversions.Coercion)]
    [InlineData("server:java", LanguageTypeSystem.Nominal, LanguageGenerics.Erasure | LanguageGenerics.Wildcards, LanguageNullability.Annotation, LanguageOverloads.FullResolution, LanguageConversions.Boxing | LanguageConversions.UserDefined)]
    [InlineData("server:typescript", LanguageTypeSystem.Structural, LanguageGenerics.DeclarationSiteVariance, LanguageNullability.OptionType, LanguageOverloads.CandidateList, LanguageConversions.Coercion)]
    [InlineData("server:rust", LanguageTypeSystem.Nominal, LanguageGenerics.Invariant, LanguageNullability.OptionType, LanguageOverloads.None, LanguageConversions.Implicit)]
    [InlineData("server:kotlin", LanguageTypeSystem.Nominal, LanguageGenerics.DeclarationSiteVariance, LanguageNullability.Annotation, LanguageOverloads.FullResolution, LanguageConversions.Boxing | LanguageConversions.UserDefined)]
    [InlineData("server:swift", LanguageTypeSystem.Nominal, LanguageGenerics.Invariant, LanguageNullability.OptionType, LanguageOverloads.FullResolution, LanguageConversions.Implicit | LanguageConversions.UserDefined)]
    public void Profile_DeclaresWhatTheLanguageActuallyHas(
        string language,
        LanguageTypeSystem typeSystem,
        LanguageGenerics generics,
        LanguageNullability nullability,
        LanguageOverloads overloads,
        LanguageConversions conversions)
    {
        var profile = ProfileOf(language);

        Assert.Equal(language.Replace("server:", string.Empty, StringComparison.Ordinal), profile.LanguageId);
        Assert.Equal(typeSystem, profile.TypeSystem);
        Assert.Equal(generics, profile.Generics);
        Assert.Equal(nullability, profile.Nullability);
        Assert.Equal(overloads, profile.Overloads);
        Assert.Equal(conversions, profile.Conversions);
        Assert.NotEqual(LanguageMemberKinds.None, profile.Members);
    }

    /** 数据语言不该出现 type_system: 那会是一个永远回答空的工具; 其余语言族只出自己真有的工具。 */
    [Theory]
    [InlineData("powershell", new[] { "powershell_scope", "powershell_commands", "powershell_classes" })]
    [InlineData("typescript", new[] { "typescript_type_members", "typescript_signatures", "typescript_narrowing", "typescript_flow", "typescript_project" })]
    [InlineData("javascript", new[] { "javascript_type_members", "javascript_signatures", "javascript_narrowing", "javascript_flow", "javascript_project" })]
    [InlineData("server:java", new[] { "java_type_system" })]
    [InlineData("server:rust", new[] { "rust_type_system" })]
    [InlineData("server:kotlin", new[] { "kotlin_type_system" })]
    [InlineData("server:swift", new[] { "swift_type_system" })]
    public void ToolFamily_DeclaresOnlyTheToolsItActuallyHas(string family, string[] names)
        => Assert.Equal(names, Family(family).CreateTools().Select(tool => tool.Name));

    /** 工具链缺席要说明缺什么, 配置关掉要说关掉了: 不报"可用", 也不静默退回空气。 */
    [Theory]
    [InlineData("go", "dsh-no-such-go", "is not a usable go executable")]
    [InlineData("java", "dsh-no-such-java", "is not a JDK")]
    [InlineData("clang", "dsh-no-such-clang", "is not a usable clang executable")]
    [InlineData("typescript", "dsh-no-such-node", "is not a usable node executable")]
    [InlineData("powershell", "dsh-no-such-pwsh", "is not a usable pwsh executable")]
    public void MissingToolchain_IsReportedInsteadOfPretendingToBeAvailable(
        string analyzer,
        string configuredPath,
        string expected)
    {
        var missing = Probe(analyzer, configuredPath);
        Assert.False(missing.Available);
        // 报错点名的是配置里那一份: 只说"找不到工具"会把排查方向引到安装本身。
        Assert.Contains(configuredPath, missing.Why, StringComparison.Ordinal);
        Assert.Contains(expected, missing.Why, StringComparison.Ordinal);

        var disabled = Probe(analyzer, configuredPath: null);
        Assert.False(disabled.Available);
        Assert.Contains("disabled", disabled.Why, StringComparison.Ordinal);
    }

    private static LanguageInfoProfile ProfileOf(string language) => language switch
    {
        "go" => GoProfiles.Go,
        "java" => JavaProfiles.Java,
        "c" => ClangProfiles.C,
        "cpp" => ClangProfiles.Cpp,
        "typescript" => TypeScriptProfiles.TypeScript,
        "javascript" => TypeScriptProfiles.JavaScript,
        "powershell" => Family("powershell").Profile,
        "server:java" => LspLanguageProfiles.Java,
        "server:typescript" => LspLanguageProfiles.TypeScript,
        "server:rust" => LspLanguageProfiles.Rust,
        "server:kotlin" => LspLanguageProfiles.Kotlin,
        "server:swift" => LspLanguageProfiles.Swift,
        _ => throw new ArgumentOutOfRangeException(nameof(language), language, "unknown language profile"),
    };

    private static ILanguageToolProvider Family(string family) => family switch
    {
        "powershell" => new PowerShellLanguageTools(new PowerShellAnalyzer(new PowerShellOptions())),
        "typescript" => new TypeScriptLanguageTools("typescript", TypeScriptProfiles.TypeScript, new TypeScriptAnalyzer(new TypeScriptOptions())),
        "javascript" => new TypeScriptLanguageTools("javascript", TypeScriptProfiles.JavaScript, new TypeScriptAnalyzer(new TypeScriptOptions())),
        "server:java" => new LspLanguageTools(LspLanguageProfiles.Java, null, null),
        "server:rust" => new LspLanguageTools(LspLanguageProfiles.Rust, null, null),
        "server:kotlin" => new LspLanguageTools(LspLanguageProfiles.Kotlin, null, null),
        "server:swift" => new LspLanguageTools(LspLanguageProfiles.Swift, null, null),
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "unknown language family"),
    };

    /** 配一个不存在的工具链路径, 或直接关掉; 两种都不该报可用。 */
    private static (bool Available, string Why) Probe(string analyzer, string? configuredPath)
    {
        var enabled = configuredPath is not null;
        switch (analyzer)
        {
            case "go":
            {
                var instance = new GoAnalyzer(new GoOptions(Enabled: enabled, GoPath: configuredPath));
                return (instance.IsAvailable, instance.Unavailable()!);
            }
            case "java":
            {
                var instance = new JavaAnalyzer(new JavaOptions(Enabled: enabled, JavaPath: configuredPath));
                return (instance.IsAvailable, instance.Unavailable()!);
            }
            case "clang":
            {
                var instance = new ClangAnalyzer(new ClangOptions(Enabled: enabled, ClangPath: configuredPath));
                return (instance.IsAvailable, instance.Unavailable()!);
            }
            case "typescript":
            {
                var instance = new TypeScriptAnalyzer(new TypeScriptOptions(Enabled: enabled, NodePath: configuredPath));
                return (instance.IsAvailable, instance.Unavailable()!);
            }
            case "powershell":
            {
                var instance = new PowerShellAnalyzer(new PowerShellOptions(Enabled: enabled, PwshPath: configuredPath));
                return (instance.IsAvailable, instance.Unavailable()!);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(analyzer), analyzer, "unknown analyzer");
        }
    }
}
