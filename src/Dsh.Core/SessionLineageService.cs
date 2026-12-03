using Dsh.Llm;

namespace Dsh.Core;

/**
 * 会话树查询: 会话内核把它交给 llm, 因为 llm 只能引用 Dsh.Llm 而不能反向引用 Dsh.Core。
 *
 * 单独成形而不是让 SessionStore 兼任: 服务表的类型索引按实例的运行时类型与接口建立,
 * 同一个实例注册两个名字会让按类型取 SessionStore 的调用方被判成 AMBIGUOUS_SERVICE。
 */
public sealed class SessionLineageService(SessionStore sessions) : ISessionLineage
{
    /** 谱系树根: 主会话是它自己, 子代理会话取头部继承下来的根。 */
    public string? RootOf(string sessionId)
    {
        var header = sessions.Get(SessionId.Create(sessionId))?.Header;
        return header is null ? null : (header.RootSession ?? header.Id).Value;
    }
}
