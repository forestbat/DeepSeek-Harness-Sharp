using Dsh.Account;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;
using Dsh.Tui;

namespace Dsh.Tests;

/**
 * TUI 的 /login 与 GUI 的"登录到 DeepSeek"是同一件事: 账号服务在本机起回调并拉起浏览器。
 * 远程服务器的浏览器打不开时, 授权地址与回调地址必须打印出来, 用户才能在手边的机器上完成登录。
 */
public sealed class TuiLoginCommandTests : IDisposable
{
    private readonly string _homeDir = Path.Combine(
        Path.GetTempPath(), $"dsh-tui-login-{Guid.NewGuid():N}");

    public TuiLoginCommandTests() => Directory.CreateDirectory(_homeDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_homeDir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Login_IsListedAsALocalCommand()
    {
        var account = new FakeAccountService();
        using var chat = await CreateChat(account);

        Assert.Contains("login", chat.LocalCommandDescriptors.Select(descriptor => descriptor.Name));
    }

    /** 联动: 账号插件没组合出来时, /login 根本不出现在命令表里, 而不是敲进去再报"不可用"。 */
    [Fact]
    public async Task Login_IsNotListed_WhenTheAccountPluginIsAbsent()
    {
        using var chat = await CreateChat(account: null);

        Assert.DoesNotContain("login", chat.LocalCommandDescriptors.Select(descriptor => descriptor.Name));
    }

    /** 未登录: 打印服务给出的授权地址与回调地址, 成功后报告账号名。 */
    [Fact]
    public async Task Login_SignedOut_PrintsTheAuthorizeUrlAndReportsSuccess()
    {
        var account = new FakeAccountService();
        account.SignInHandler = async cancellationToken =>
        {
            account.Snapshot = new AccountSnapshot(AccountPhase.WaitingBrowser, null, null, "https://platform.deepseek.com/dsh/authorize?x=1", null)
            {
                RedirectUri = "http://127.0.0.1:51234/oauth/callback",
            };
            account.RaiseChanged();
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            account.Snapshot = new AccountSnapshot(AccountPhase.SignedIn, new AccountProfile("u-1", "小明", null, "13812345678"), null, null, null);
            account.RaiseChanged();
            return account.Snapshot.Profile;
        };
        using var chat = await CreateChat(account);

        chat.RunSlashCommand(chat.InputPane, "/login");
        await SettleAsync(chat, () => DrawFrame(chat).Contains("登录成功"));

        var frame = DrawFrame(chat);
        Assert.Contains("platform.deepseek.com/dsh/authorize", frame);
        Assert.Contains("127.0.0.1:51234", frame);
        Assert.Contains("登录成功", frame);
        Assert.Contains("小明", frame);
    }

    /** 已经登录: 不再走一遍浏览器流程, 直接显示当前账号。 */
    [Fact]
    public async Task Login_AlreadySignedIn_ShowsTheAccountWithoutStartingANewSignIn()
    {
        var signIns = 0;
        var account = new FakeAccountService
        {
            Snapshot = new AccountSnapshot(AccountPhase.SignedIn, new AccountProfile("u-1", "小明", null, "13812345678"), null, null, null),
            SignInHandler = _ =>
            {
                signIns++;
                return Task.FromResult<AccountProfile?>(null);
            },
            BalanceHandler = _ => Task.FromResult<AccountBalance?>(
                new AccountBalance([new AccountWallet("CNY", "12.34")], [])),
        };
        using var chat = await CreateChat(account);

        chat.RunSlashCommand(chat.InputPane, "/login");
        await SettleAsync(chat, () => DrawFrame(chat).Contains("已登录"));

        Assert.Equal(0, signIns);
        Assert.Contains("已登录: 小明", DrawFrame(chat));
        Assert.Contains("12.34", DrawFrame(chat));
    }

    /** 插件不在时命令表里没有 /login, 手动输入仍要给出原因, 不能静默当成普通消息。 */
    [Fact]
    public async Task Login_WithoutTheAccountPlugin_SaysWhy()
    {
        using var chat = await CreateChat(account: null);

        chat.RunSlashCommand(chat.InputPane, "/login");
        await SettleAsync(chat, () => DrawFrame(chat).Contains("plugin is not loaded"));

        Assert.Contains("dsh-account", DrawFrame(chat));
    }

    private async Task<ChatWindow> CreateChat(IAccountService? account)
    {
        var ctx = new Context();
        _ = new SessionStore(ctx);
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var agents = new AgentRegistry(ctx);
        _ = new AgentLoop(ctx);
        _ = CommandsService.Register(ctx);
        if (account is not null)
            ctx.Provide(IAccountService.ServiceName, account);
        var handle = await agents.Create(new CreateAgentOptions(
            SessionId.Create($"session-{Guid.NewGuid():N}"),
            null,
            new AgentOptions("deepseek-official", "deepseek-v4-flash")));
        var agent = (AgentLoopAgent)handle.Agent;
        await agent.WhenIdle();
        return new ChatWindow(ctx, agent, HarnessHome.Resolve(_homeDir));
    }

    /** 命令在后台跑(登录要等浏览器), 界面靠主循环把结果落进转录: 这里手动把队列泵干净。 */
    private static async Task SettleAsync(ChatWindow chat, Func<bool> condition)
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            chat.DrainUi();
            if (condition())
                return;
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        chat.DrainUi();
        Assert.True(condition(), "condition not reached in time");
    }

    private static string DrawFrame(ChatWindow chat)
    {
        var layout = LayoutEngine.Calculate(100, 30);
        var grid = new CellGrid(100, 30);
        chat.Draw(grid, layout);
        var lines = new List<string>();
        for (var y = 0; y < grid.Height; y++)
        {
            var chars = new char[grid.Width];
            for (var x = 0; x < grid.Width; x++)
                chars[x] = grid[x, y].Character;
            lines.Add(new string(chars).Replace("\0", ""));
        }
        return string.Join('\n', lines);
    }
}
