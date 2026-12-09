using Dsh.Boot;
using Dsh.Core;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 会话归属: 只有会话归属进程注册持久化后端。
 *
 * 这条判据是"库只被一个进程打开"的全部依据(`plans/会话库与宿主拓扑-2026-12-08.md` §3.2):
 * UI 与网关照常组合插件, 但组合出来的进程里根本没有会话库。
 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class SessionOwnershipTests
{
    private const string DatabaseBackend = """
        storage:
          session_store:
            backend: database
        """;

    [Fact(Timeout = 180000)]
    public async Task OwnerProcess_OpensTheDatabaseAndRecordsItsHealth()
    {
        var root = TempTree.CreateSocketDirectory("owner");
        try
        {
            File.WriteAllText(Path.Combine(root, "settings.yaml"), DatabaseBackend);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(HarnessHome.Resolve(root), root),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            Assert.NotNull(app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false));
            Assert.True(File.Exists(Path.Combine(root, "sessions.db")), "归属进程应当把库打开出来");
            var health = HostHealth.Read(DshPaths.FromContext(app.Ctx) ?? DshPaths.Default(root));
            Assert.NotNull(health);
            Assert.Equal(HostHealthStatus.Success, health.Status);
            Assert.False(string.IsNullOrEmpty(health.Version), "打开成功后要记下引擎版本");
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 180000)]
    public async Task ClientProcess_ComposesWithoutOpeningTheDatabase()
    {
        var root = TempTree.CreateSocketDirectory("client");
        try
        {
            File.WriteAllText(Path.Combine(root, "settings.yaml"), DatabaseBackend);
            using var app = await ConfigBoot.Compose(
                new HarnessOptions(HarnessHome.Resolve(root), root, OwnsSessions: false),
                global::Dsh.Plugins.Generated.DshPluginCatalog.CreatePluginRuntime);
            Assert.Null(app.Ctx.Get<ISessionPersistence>(ISessionPersistence.ServiceName, false));
            Assert.False(File.Exists(Path.Combine(root, "sessions.db")), "客户端组合不该碰库文件");
            Assert.Null(HostHealth.Read(DshPaths.FromContext(app.Ctx) ?? DshPaths.Default(root)));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }
}
