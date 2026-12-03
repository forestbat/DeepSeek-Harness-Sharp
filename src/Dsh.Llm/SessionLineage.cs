namespace Dsh.Llm;

/**
 * 会话树查询: 一条会话属于哪个根会话。
 *
 * 子代理与后台工作没有自己的 provider 绑定 —— 它们用的凭据由根会话投递进来,
 * 因此解析会话级绑定时要沿这棵树上溯, 否则子代理会落到进程级适配器上变成 no adapter。
 * 由会话内核实现并登记; 没登记时只做精确匹配。
 */
public interface ISessionLineage
{
    const string ServiceName = "session-lineage";

    /** 该会话所属的根会话; 它自己是根时返回自己, 未知会话返回 null。 */
    string? RootOf(string sessionId);
}
