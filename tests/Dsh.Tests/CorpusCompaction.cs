using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 把种子复制过来的老日志按写盘预算收拾一次。
 *
 * 老日志是"一事件一帧"写的(zstd 的参考窗口只在帧内, 跨记录冗余全浪费): 按写盘预算重切之后,
 * 帧数从"一条事件一帧"降到"按预算装到满", 日志体积也随之降一个数量级。收拾是**一次性的、落在文件上的**:
 * `NeedsReframe` 只看帧索引与帧头, 收好的会话下次直接就是"不需要", 不会每开一次就重写一遍。
 *
 * 产品里这件事发生在"接着写这份会话"的时候(独占写权、没有别的读者); 语料是只读副本, 所以这里
 * 就把同一套维护动作直接作用在复制出来的那份文件上, 量的才是用户真正会拿到的日志。
 *
 * 返回 false 表示这份日志**不该被重写**(末尾半帧/有损伤: 重写会连损伤一起改掉), 这不是失败:
 * 调用方仍应打开它, 只是不量"体积缩小"。
 */
internal static class CorpusCompaction
{
    public static async Task<bool> SettleAsync(string sessionsRoot, string sessionId)
    {
        using var persistence = new JsonlSessionPersistence(sessionsRoot);
        var id = SessionId.Create(sessionId);
        if (!persistence.NeedsReframe(id))
            return true;
        var rewritten = await Task.Run(() => persistence.TryReframeStoredLog(id));
        if (!rewritten)
            return false;
        Assert.False(persistence.NeedsReframe(id), $"{sessionId}: 重切之后仍然是碎帧");
        return true;
    }
}
