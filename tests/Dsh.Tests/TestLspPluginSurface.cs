namespace Dsh.Tests;

/**
 * 插件装配面的集合级夹具。
 *
 * 走插件调度器装起 @deepseek-ai/dsh-lsp 与全部语言 adapter 是重活: 每个 adapter 都要探一次工具链。
 * 端点本来就关着(LspTestSurface 不监听端口), 工具面只读, 所以整个集合同用一份。
 */
[CollectionDefinition(LspPluginSurfaceCollection.Name)]
public sealed class LspPluginSurfaceCollection : ICollectionFixture<LspPluginSurfaceFixture>
{
    public const string Name = "LspPluginSurface";
}

/** 一份由插件调度器装起来的工具面, 随集合结束一起拆掉。 */
public sealed class LspPluginSurfaceFixture : IDisposable
{
    public LspTestSurface Surface { get; } = LspTestSurface.ForPlugin();

    public void Dispose() => Surface.Dispose();
}
