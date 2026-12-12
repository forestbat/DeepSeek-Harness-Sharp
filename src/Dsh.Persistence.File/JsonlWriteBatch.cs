namespace Dsh.Persistence;

/**
 * 写盘批次: 一个压缩帧的预算 —— 先到者提交。
 *
 *  - MaxPlaintextBytes: 这一帧装机前的**明文字节**上限。它决定帧有多大, 而帧大小同时决定两头:
 *    帧越大, 一帧内的重复内容压得越好(日志更小); 帧越小, 随机访问(窗口/翻页)解的帧越少。
 *  - Interval: 时间上限, 决定崩溃(断电/被杀)时最多丢多久的增量, 也决定交互事件多久可见。
 *
 * 默认这条路上的判据只有**明文字节**与**时间**: 一条工具输出顶几百条 chunk, 条数与缓冲/帧的实际体积无关,
 * 所以 `Default` 不设条数上限。`MaxEvents` 只留给用例把帧切成它想要的形状(一帧一条、一帧两条)。
 *
 * 消息、工具调用、回合边界与流式 chunk 一样攒批 —— 它们不再单独触发落盘,
 * 否则每条消息、每次工具调用、每个回合边界都会是一个只有一条事件的帧(现场日志实测 99.7%~100% 的帧就是这样)。
 * 首次落盘仍然立即发生: 日志文件的存在与可见性(会话目录、侧栏)依赖它, 见 JsonlSessionHandle.Append。
 */
public readonly record struct JsonlWriteBatch(int MaxEvents, TimeSpan Interval)
{
    /** 明文字节上限与数据库后端共用一份(见 `SessionFrameWriter`), 只有时间上限是文件特有的。 */
    public const int DefaultMaxPlaintextBytes = SessionFrameWriter.DefaultMaxPlaintextBytes;

    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(100);

    public int MaxPlaintextBytes { get; init; } = DefaultMaxPlaintextBytes;

    /** 默认不按条数攒批: 只有明文字节与时间两道闸门。 */
    public static JsonlWriteBatch Default => new(int.MaxValue, DefaultInterval);
}
