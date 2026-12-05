using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.Tests;

/**
 * 真实会话上的**回读**不变量: 常驻不跟着事件数线性涨, 而按序号取回的负载仍然对。
 *
 * 这两条是"全量打开不再持有明文"的验收面:
 * - 常驻: 打开一份十万条以上事件的会话之后, 每条事件的常驻必须远小于"事件对象 + 记录原文";
 * - 正确: 均匀抽样若干条(头/中/尾/跨页边界), 回读出来的负载类型必须与信封一致。
 *
 * 源目录默认 `~/.dsh/sessions`, 可用 `DSH_VALIDATE_SESSION_ROOT` 指定; 目录不存在就直接返回 ——
 * 容器/CI 上没有会话副本不该报错。
 */
[Collection(SerialProcessCollection.Name)]
[Trait("Category", "RealSessions")]
public sealed class RealSessionReadBackTests
{
    /** 只取够大的会话: 太小的一份涨不了多少内存, 也暴露不出页边界问题。 */
    private const long MinimumBytes = 10L * 1024 * 1024;

    /** 抽样条数: 覆盖头、尾与中间, 足以跨过若干页。 */
    private const int Samples = 64;

    /** 打开之后每条事件允许的常驻字节: 实测约 190B(事件对象 + 槽位), 留一倍余量。 */
    private const long MaxBytesPerEvent = 400;

    [Fact(Timeout = 900_000)]
    public void LargeSessions_DoNotKeepTheWholePlaintextResident()
    {
        var root = CreateIsolatedCopy();
        if (root is null)
            return;
        try
        {
            using var persistence = new JsonlSessionPersistence(root);
            var ran = 0;
            foreach (var (id, bytes) in Sessions(root))
            {
                TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
                using var handle = persistence.Open(id, SessionAccess.Read);
                var baseline = Live();
                var events = handle.Read();
                var resident = Live() - baseline;
                var perEvent = resident / Math.Max(1, events.Count);
                Assert.True(perEvent <= MaxBytesPerEvent,
                    $"session \"{id}\" ({bytes / 1024 / 1024}MB, {events.Count} 事件) 打开后常驻 "
                    + $"{resident / 1024 / 1024}MB, 每条 {perEvent}B(上限 {MaxBytesPerEvent}B): "
                    + "明文不该跟着事件一起留下");

                // 抽样: 回读出来的负载必须与信封说的一致。
                var step = Math.Max(1, events.Count / Samples);
                var sampled = 0;
                for (var index = 0; index < events.Count && sampled < Samples; index += step)
                {
                    var sessionEvent = events[index];
                    Assert.Equal(sessionEvent.Type, sessionEvent.Data.Type);
                    sampled += 1;
                }
                Assert.True(sampled > 0, $"session \"{id}\" 一条都没抽到");
                ran += 1;
            }
            Assert.True(ran > 0, "有会话语料却一条都没校验");
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /**
     * 真实语料目录里可能还留着旧的扁平布局(项目目录下直接放 session.jsonl.zstd), 那种目录本身会被拒绝打开。
     * 这里按"一份会话一个项目目录"复制成规范布局 —— 与其余真实语料用例同一做法, 且不碰原文件。
     */
    private static string? CreateIsolatedCopy()
    {
        var source = SessionsRoot();
        if (!Directory.Exists(source))
            return null;
        var root = Path.Combine(Path.GetTempPath(), $"dsh-readback-corpus-{Guid.NewGuid():N}");
        var count = int.TryParse(Environment.GetEnvironmentVariable("DSH_VALIDATE_COUNT"), out var wanted) && wanted > 0
            ? wanted
            : 3;
        var picked = Directory.EnumerateDirectories(source)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(directory => (Project: Path.GetFileName(project), Session: Path.GetFileName(directory),
                    Log: Path.Combine(directory, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .Select(entry => (entry.Project, entry.Session, Bytes: new FileInfo(entry.Log).Length))
            .Where(entry => entry.Bytes >= MinimumBytes)
            .OrderByDescending(entry => entry.Bytes)
            .Take(count)
            .ToList();
        if (picked.Count == 0)
            return null;
        // 目录名要照原样保留: 日志头里记着 cwd, 身份校验会核对"目录编码出来的项目 + 会话 id"与它一致。
        foreach (var (project, session, _) in picked)
        {
            var target = Path.Combine(root, project, session);
            Directory.CreateDirectory(target);
            File.Copy(Path.Combine(source, project, session, "session.jsonl.zstd"),
                Path.Combine(target, "session.jsonl.zstd"), overwrite: true);
        }
        return root;
    }

    private static IEnumerable<(SessionId Id, long Bytes)> Sessions(string root)
        => Directory.EnumerateDirectories(root)
            .SelectMany(project => Directory.EnumerateDirectories(project)
                .Select(directory => (Directory: directory, Log: Path.Combine(directory, "session.jsonl.zstd"))))
            .Where(entry => File.Exists(entry.Log))
            .Select(entry => (Id: SessionId.Create(Path.GetFileName(entry.Directory)),
                Bytes: new FileInfo(entry.Log).Length));

    private static long Live()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(true);
    }

    private static string SessionsRoot()
        => Environment.GetEnvironmentVariable("DSH_VALIDATE_SESSION_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh", "sessions");
}
