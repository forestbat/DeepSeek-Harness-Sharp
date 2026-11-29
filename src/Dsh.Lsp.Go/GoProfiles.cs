using Dsh.Lsp.Analysis;

namespace Dsh.Lsp.Go;

/** Go 的语义: 名义类型、不型变泛型、没有重载、没有可空注解, 转换必须写出 T(x)。 */
public static class GoProfiles
{
    public static LanguageInfoProfile Go { get; } = new(
        "go",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Invariant,
        LanguageNullability.None,
        LanguageOverloads.None,
        LanguageConversions.Explicit | LanguageConversions.Implicit,
        LanguageMemberKinds.Field | LanguageMemberKinds.Method,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse);
}
