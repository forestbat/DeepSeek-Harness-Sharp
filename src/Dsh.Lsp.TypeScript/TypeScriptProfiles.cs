using Dsh.Lsp.Analysis;

namespace Dsh.Lsp.TypeScript;

/** TypeScript 与 JavaScript 共用一套编译器, 各有自己的 profile: 两者的类型系统本来就不同。 */
public static class TypeScriptProfiles
{
    public static LanguageInfoProfile TypeScript { get; } = new(
        "typescript",
        LanguageTypeSystem.Structural,
        LanguageGenerics.DeclarationSiteVariance,
        LanguageNullability.OptionType,
        LanguageOverloads.CandidateList,
        LanguageConversions.None,
        LanguageMemberKinds.Property | LanguageMemberKinds.Method,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse | LanguageFlowFeatures.AsyncChain);

    public static LanguageInfoProfile JavaScript { get; } = new(
        "javascript",
        LanguageTypeSystem.Gradual,
        LanguageGenerics.None,
        LanguageNullability.OptionType,
        LanguageOverloads.Arity,
        LanguageConversions.Coercion,
        LanguageMemberKinds.Property | LanguageMemberKinds.Method,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse | LanguageFlowFeatures.AsyncChain);
}
