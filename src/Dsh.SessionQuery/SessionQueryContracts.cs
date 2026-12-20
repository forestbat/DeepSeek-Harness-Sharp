using Dsh.Core;

namespace Dsh.SessionQuery;

public sealed record SessionQueryHit(string SessionId, long Seq, string Type, string Snippet);

/**
 * 一个会话已经进索引到哪儿了: Seq 是已扫过的事件条数(含被跳过的非正文事件),
 * Revision / SizeBytes 是落盘会话当时的日志版本(活会话内存进度没有修订, 为 null)。
 */
public sealed record SessionIndexState(long Seq, string? Revision = null, long? SizeBytes = null);
