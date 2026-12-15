using Dsh.Llm;

namespace Dsh.Tui;

/** 子代理树条目: Id/Label/Mode/层级 来自持久化 descriptor, live 由通知与 GetLive 共同判定。 */
public sealed record SubagentNode(
    SessionId Id,
    SessionId? Parent,
    int Depth,
    string Mode,
    string? Label,
    bool HasChildren,
    bool Live = false,
    long CreatedAt = 0);

/**
 * TUI 侧子代理查询层: 目录由会话持有者给(客户端问宿主), 本进程只做缓存与树形重排。
 *
 * 子代理本来就跑在宿主进程里, 所以"有哪些子代理"必须问宿主; 本地进程读自己的注册表只会读到空表。
 * 缓存活到下一次刷新: 事件驱动(子代理开始/结束通知)和按键刷新都走 `Invalidate`。
 */
internal sealed class SubagentDirectory(ITuiSessions sessions)
{
    private readonly Dictionary<SessionId, IReadOnlyList<SubagentNode>> _byRoot = [];

    /** 清掉缓存: 新的子代理开始/结束时调用, 下次查询重新问会话持有者。 */
    public void Invalidate() => _byRoot.Clear();

    public IReadOnlyList<SubagentNode> Descendants(SessionId root)
    {
        if (_byRoot.TryGetValue(root, out var cached))
            return cached;
        IReadOnlyList<SubagentNode> nodes;
        try
        {
            nodes = sessions.SubagentsAsync(root, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // 宿主暂时不可达: 当作还没有子代理, 下次刷新再问。
            return [];
        }
        nodes = Order(nodes, root);
        _byRoot[root] = nodes;
        return nodes;
    }

    /**
     * 平铺结果按父链重排为稳定的前序树: 同层兄弟保持宿主给的顺序。
     *
     * 不能按 id 排: 子会话 id 是随机 guid, 按它排等于随机换序 —— 兄弟导航("第 2/3 个")会跟着乱跳。
     * 宿主返回的就是创建序, 这里只负责把它摊成树。
     */
    private static IReadOnlyList<SubagentNode> Order(IReadOnlyList<SubagentNode> nodes, SessionId root)
    {
        if (nodes.Count == 0)
            return nodes;
        var byParent = new Dictionary<SessionId, List<SubagentNode>>();
        foreach (var node in nodes)
        {
            if (node.Parent is not { } parent)
                continue;
            if (!byParent.TryGetValue(parent, out var children))
                byParent[parent] = children = [];
            children.Add(node);
        }

        var ordered = new List<SubagentNode>(nodes.Count);
        var visited = new HashSet<SessionId> { root };
        AddChildren(root, 1);
        return ordered;

        void AddChildren(SessionId parentId, int depth)
        {
            if (!byParent.TryGetValue(parentId, out var children))
                return;
            // 按创建时刻排: 宿主给的本就是创建序, 这一趟只在跨层级重排后把顺序重新确认一遍。
            // 同一毫秒创建的两个兄弟会并列, OrderBy 是稳定排序, 并列时保留下来的正是宿主给的先后;
            // 不能拿 id 兜底 —— 子会话 id 是随机 guid, 那样并列就成了随机换序。
            foreach (var child in children.OrderBy(node => node.CreatedAt))
            {
                if (!visited.Add(child.Id))
                    continue;
                ordered.Add(child with { Parent = parentId, Depth = depth });
                AddChildren(child.Id, depth + 1);
            }
        }
    }

    /** 某一层的直接子节点(子代理窗格的兄弟导航用)。 */
    public IReadOnlyList<SubagentNode> Children(SessionId parent)
        => [.. Descendants(parent).Where(node => node.Parent == parent)];

    public SubagentNode? FindChildByLabel(SessionId parent, string label)
        => Children(parent).FirstOrDefault(child => string.Equals(child.Label, label, StringComparison.Ordinal));
}


