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

public enum LanguageGenerics
{
    None,
    Invariant,
    Covariant,
    DeclarationSiteVariance,
    Wildcards,
    Erasure,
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

public enum LanguageConversions
{
    None,
    Implicit,
    Coercion,
    Boxing,
    UserDefined,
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
