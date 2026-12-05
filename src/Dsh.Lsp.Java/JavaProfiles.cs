using Dsh.Lsp.Analysis;

namespace Dsh.Lsp.Java;

/** Java 的语义: 擦除与通配符是泛型真实形态, 装箱与用户定义转换都要显式写出。 */
public static class JavaProfiles
{
    public static LanguageInfoProfile Java { get; } = new(
        "java",
        LanguageTypeSystem.Nominal,
        LanguageGenerics.Erasure | LanguageGenerics.Wildcards,
        LanguageNullability.Annotation,
        LanguageOverloads.FullResolution,
        LanguageConversions.Boxing | LanguageConversions.UserDefined,
        LanguageMemberKinds.Field | LanguageMemberKinds.Method | LanguageMemberKinds.NestedType,
        LanguageFlowFeatures.ControlFlowGraph | LanguageFlowFeatures.DefinitionUse | LanguageFlowFeatures.ExceptionEdges);
}
