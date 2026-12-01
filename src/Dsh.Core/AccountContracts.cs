namespace Dsh.Core;

/**
 * DeepSeek 账号的契约: 前端(GUI/TUI/Android)只看到这份快照与接口, 实现由 `@deepseek-ai/dsh-account` 插件注册。
 *
 * 放在 Dsh.Core 而不是账号实现工程里, 是为了让前端**不引用**实现工程:
 * 插件在, `ctx.Get<IAccountService>("account", false)` 就拿得到, 相关界面随之可用;
 * 插件被禁用或没随包发布, 同一个查询返回 null, 前端据此隐藏/禁用登录入口, 而不是加载失败。
 */
public enum AccountPhase
{
    SignedOut,
    Initializing,
    WaitingBrowser,
    Exchanging,
    SignedIn,
    Cancelled,
    Failed,
}

/** 账号失败分类: 不含任何响应正文或 URL, 可安全进 UI 与日志。 */
public enum AccountFailure
{
    Network,
    Protocol,
    Storage,
    Expired,
}

/** 平台个人页上的官方页面: 用量明细与充值都只有平台官网提供, 客户端只负责跳转。 */
public enum AccountPlatformPage
{
    Usage,
    TopUp,
}

/** 账号协议错误: 消息只暴露稳定分类, 绝不携带 token/正文/授权 URL。 */
public sealed class AccountException(AccountFailure failure) : Exception($"account: {failure}")
{
    public AccountFailure Failure { get; } = failure;
}

/** 平台账号资料: contact 为手机号或邮箱原文, UI 一律显示脱敏值。 */
public sealed record AccountProfile(string? Id, string? Name, string? AvatarUrl, string? Contact)
{
    public string MaskedContact => AccountMasking.MaskContact(Contact);
}

/** 钱包余额: 金额保持平台返回的字符串原样。 */
public sealed record AccountWallet(string Currency, string Balance);

public sealed record AccountBalance(IReadOnlyList<AccountWallet> NormalWallets, IReadOnlyList<AccountWallet> BonusWallets);

/** 账号状态快照: 前端消费的唯一状态形态。 */
public sealed record AccountSnapshot(
    AccountPhase Phase,
    AccountProfile? Profile,
    AccountBalance? Balance,
    string? AuthorizeUrl,
    string? FailureCode)
{
    /**
     * 本次登录等待回调的本机地址(如 `http://127.0.0.1:51234/oauth/callback`), 未在等待时为 null。
     * 服务器上的 TUI 用它在别处手动完成登录: 浏览器能打开的机器要能访问到这个地址。
     */
    public string? RedirectUri { get; init; }
}

/** 账号服务 seam: 前端只依赖它, 便于 VM 层注入假实现; 实现由 account 插件注册。 */
public interface IAccountService
{
    public const string ServiceName = "account";

    event Action? Changed;

    event Action? SessionExpired;

    AccountSnapshot Snapshot { get; }

    Task<AccountProfile?> SignInAsync(CancellationToken cancellationToken);

    Task CancelAsync();

    Task SignOutAsync();

    Task<AccountProfile?> GetProfileAsync(CancellationToken cancellationToken);

    Task<AccountBalance?> GetBalanceAsync(CancellationToken cancellationToken);

    /** 在系统浏览器打开平台个人页; 用作"用量/充值"这类官方页面跳转的入口。 */
    bool OpenPlatformPage(AccountPlatformPage page);
}
