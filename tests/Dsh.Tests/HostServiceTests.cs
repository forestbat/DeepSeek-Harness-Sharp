using System.Diagnostics;
using Dsh.Boot;
using Dsh.Host;

namespace Dsh.Tests;

/** 宿主守护单元: 只校验写什么, 不碰真实的 systemctl。 */
public sealed class HostServiceTests
{
    [Fact]
    public void UnitFile_RestartsOnlyOnFailure_AndStopsWithSigterm()
    {
        var home = HarnessHome.Resolve(Path.Combine(Path.GetTempPath(), "dsh-host-service-unit"));

        var unit = HostService.UnitFile(home);

        // 已有实例占锁与正常 SIGTERM 收尾都以 0 退出, always 会把这两种当失败反复拉起。
        Assert.Contains("Restart=on-failure", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("Restart=always", unit, StringComparison.Ordinal);
        Assert.Contains("KillSignal=SIGTERM", unit, StringComparison.Ordinal);
        Assert.Contains("WantedBy=default.target", unit, StringComparison.Ordinal);
        Assert.Contains($"{HarnessHome.HomeEnv}={home.Root}", unit, StringComparison.Ordinal);
        Assert.Contains(" host serve", unit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_RejectsAnUnknownAction()
    {
        var home = HarnessHome.Resolve(Path.Combine(Path.GetTempPath(), "dsh-host-service-action"));

        var outcome = await HostService.RunAsync(home, "restart");

        Assert.False(outcome.Ok);
        // 非 Linux 上先报平台不支持, 支持时才是用法提示; 两者都要能看懂命令名。
        Assert.Contains("host service", outcome.Message, StringComparison.Ordinal);
    }
}
