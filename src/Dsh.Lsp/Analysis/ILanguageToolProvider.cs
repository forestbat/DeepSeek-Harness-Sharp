using Dsh.Agent;

namespace Dsh.Lsp.Analysis;

/** 语言专属信息的地基: 每个 adapter 声明自己属于哪一类类型系统。 */
public enum LanguageTypeSystem
{
    Nominal,
    Structural,
    Gradual,
    Dynamic,
}

[Flags]
public enum LanguageGenerics
{
    None = 0,
    Invariant = 1,
    Covariant = 2,
    DeclarationSiteVariance = 4,
    Wildcards = 8,
    Erasure = 16,
}

public enum LanguageNullability
{
    None,
    Annotation,
    FlowAnalysis,
    OptionType,
}

public enum LanguageOverloads
{
    None,
    Arity,
    FullResolution,
    CandidateList,
}

[Flags]
public enum LanguageConversions
{
    None = 0,

    /** 编译器自动插入的转换, 例如子类到父类、untyped 常量到目标类型。 */
    Implicit = 1,

    /** 需要写出转换语法才成立, 例如 Go 的 T(x) 与 C++ 的 static_cast。 */
    Explicit = 2,

    Coercion = 4,
    Boxing = 8,
    UserDefined = 16,
}

[Flags]
public enum LanguageMemberKinds
{
    None = 0,
    Field = 1,
    Property = 2,
    Method = 4,
    Event = 8,
    NestedType = 16,
    ExtensionMethod = 32,
}

[Flags]
public enum LanguageFlowFeatures
{
    None = 0,
    ControlFlowGraph = 1,
    DefinitionUse = 2,
    ExceptionEdges = 4,
    AsyncChain = 8,
}

/** 语言专属能力的声明: 决定注册哪些工具。 */
public sealed record LanguageInfoProfile(
    string LanguageId,
    LanguageTypeSystem TypeSystem,
    LanguageGenerics Generics,
    LanguageNullability Nullability,
    LanguageOverloads Overloads,
    LanguageConversions Conversions,
    LanguageMemberKinds Members,
    LanguageFlowFeatures Flow);

/**
 * adapter 在注册 provider 的同时注册自己的工具族。
 *
 * 工具只在 profile 声明的能力上出现: 没声明的能力不该有一个永远回答空的工具。
 */
public interface ILanguageToolProvider
{
    LanguageInfoProfile Profile { get; }

    IReadOnlyList<ToolDefinition> CreateTools();
}
