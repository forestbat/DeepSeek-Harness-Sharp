using Dsh.Fleet.Iroh;

namespace Dsh.Tests.Iroh;

/**
 * 真实 iroh-ssh 是可选组件: 夹具缺失时依赖它的用例跳过, 而不是让可选依赖把整条流水线判红。
 */
internal static class IrohFixture
{
    internal static void Require()
    {
        if (IrohSshComponent.FindExecutable() is null)
            Assert.Skip("iroh-ssh is an optional dependency: no native fixture on PATH");
    }
}