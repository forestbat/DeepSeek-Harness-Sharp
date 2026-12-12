namespace Dsh.Runtime;

/**
 * 会话归属: 组合根告诉持久化插件"本进程是否拥有会话库"。
 *
 * 组织会话的进程(host)拥有库; UI、网关与只做查询的入口只组合 harness, 不拥有库。
 * 判据是进程角色, 由组合根传入, 不进 settings.yaml —— 同一份设置会被同一台机器上的多个入口共用,
 * 而"谁该持有排他写句柄"是进程的属性。
 */
public static class SessionOwnership
{
    public const string PropName = "sessionOwnership";

    /**
     * 组合根未声明时按"拥有"处理: 单进程入口(测试、headless、`session *` 一次命令)组合即拥有会话,
     * 它们的进程里没有第二个组合根来争抢。
     */
    public static bool Owns(Context ctx) => ctx.GetProp(PropName) is not false;
}
