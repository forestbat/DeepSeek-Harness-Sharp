using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Dsh.Account;
using Dsh.Core;
using Dsh.Boot;
using Dsh.Gui.ViewModels;
using Dsh.Gui.Views;
using Button = Avalonia.Controls.Button;

namespace Dsh.Tests;

/**
 * 重启后账号按钮的回归验证: 登录态在盘上, 新进程一开始就该是"已登录"。
 *
 * 曾经的 bug: AccountService 构造时把阶段写死成 SignedOut, 且账号页把"已登录但还没拉到资料"改判成未登录,
 * 于是每次重启标题栏都退回到"登录到 DeepSeek", 用户以为登录态没保存。
 * 这里用真实插件组合 + 真实授权文件 + 真实重启(旧组合 Dispose, 同 home 重新 Compose), 并留下截图。
 */
[Collection(GuiSerialCollection.CollectionName)]
[Trait("Category", "LlmSmoke")]
public sealed class AccountRestartGuiTests
{
    private static readonly string ScreenshotDirectory = Path.GetFullPath(
        Path.Combine(TempTree.RepositoryRoot, "tests/.scratch", "gui-screenshots"));

    [Fact]
    public async Task SignedInAccount_SurvivesRestart_AndTheTitleBarStopsOfferingSignIn() => await HeadlessGui.RunAsync(async () =>
    {
        // 真实登录态来自本机 dsharp 的登录(没有就跳过: 这条验证需要真的账号令牌)。
        var source = new AccountStore(HarnessHome.Resolve());
        var grant = source.ReadGrant(AccountConfig.DefaultPlatformOrigin);
        if (grant is null)
            return;

        var environment = await GuiTestEnvironment.CreateIsolatedAsync(GuiTestEnvironment.HomeSettings);
        await using var environmentScope = environment;
        // 模拟"用户刚在 GUI 里登录成功": 授权已经落盘, 但本进程的账号服务是登录之前构造的。
        new AccountStore(environment.App.Home).WriteGrant(grant);

        var before = await CaptureTitleBarAsync(environment, "account-restart-before", expectSignedIn: false);

        // 真实重启: 同一个 home, 新的插件组合与新的账号服务。
        var restarted = await environment.RestartAsync();
        await using var restartedScope = restarted;
        var after = await CaptureTitleBarAsync(restarted, "account-restart-after", expectSignedIn: true);

        // 重启后的进程必须自认已登录: 按钮上不再是"登录到 DeepSeek"。
        var account = after.ViewModel.Preferences.Account;
        Assert.Equal(AccountPhase.SignedIn, account.Stage);
        Assert.True(account.IsSignedIn);
        Assert.NotEqual("登录到 DeepSeek", after.Content);
        Assert.True(after.SignedInClass);
        // 重启之前(登录前构造的服务)停留在未登录: 这正是原 bug 的现场。
        Assert.Equal("登录到 DeepSeek", before.Content);
    }, TimeSpan.FromSeconds(120));

    private static async Task<TitleBarSnapshot> CaptureTitleBarAsync(
        GuiTestEnvironment environment, string name, bool expectSignedIn)
    {
        var window = new MainWindow(environment.App, await environment.OpenChatAsync()) { Width = 1200, Height = 800 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            // 账号资料要问平台: 等它落地, 截图才不是"已登录但还没显示名字"的中间态。
            if (expectSignedIn)
            {
                await GuiTestEnvironment.WaitForAsync(
                    window.ViewModel!.Preferences.Account,
                    () => window.ViewModel.Preferences.Account.Stage == AccountPhase.SignedIn);
            }
            else
            {
                await GuiTestEnvironment.WaitForAsync(
                    window.ViewModel!.Preferences.Account,
                    () => window.ViewModel.Preferences.Account.IsAvailable);
            }
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var button = window.GetVisualDescendants().OfType<Button>().Single(candidate => candidate.Name == "TitleAccount");
            Directory.CreateDirectory(ScreenshotDirectory);
            using var frame = window.CaptureRenderedFrame();
            frame?.Save(Path.Combine(ScreenshotDirectory, $"{name}.png"), PngBitmapEncoderOptions.Default);
            return new TitleBarSnapshot(
                window.ViewModel!,
                button.Content as string ?? "",
                button.Classes.Contains("signedIn"));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed record TitleBarSnapshot(MainViewModel ViewModel, string Content, bool SignedInClass);
}
