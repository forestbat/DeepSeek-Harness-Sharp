using Dsh.Lsp.Analysis;

namespace Dsh.Lsp.Clang;

/** C 与 C++ 的语义: 名义类型、模板不型变、隐式与用户定义转换并存, 没有可空注解。 */
public static class ClangProfiles
{
    public static LanguageInfoProfile C { get; } = new(
        "c",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.None,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.Implicit | LanguageConversions.Explicit,
        LanguageMemberKinds.Field,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse);

    public static LanguageInfoProfile Cpp { get; } = new(
        "cpp",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Invariant,
        LanguageNullability.None,
        LanguageOverloads.FullResolution,
        LanguageConversions.Implicit | LanguageConversions.Explicit | LanguageConversions.UserDefined,
        LanguageMemberKinds.Field | LanguageMemberKinds.Method | LanguageMemberKinds.NestedType
            | LanguageMemberKinds.ExtensionMethod,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse | LanguageFlowFeatures.ExceptionEdges);
}
