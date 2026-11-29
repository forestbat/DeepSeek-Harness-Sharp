using System.Reflection;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.Runtime;

namespace Dsh.SimdJsonBench;

/**
 * 直接验证"冷开到底有没有把负载物化": 走产品路径 SessionRestore.Restore,
 * 然后用反射看每条事件落的是 `_data`（已物化）还是 `_rawRecord`（惰性）。
 *
 * 这是对报告里那句"104 万条 SafetyDecisionAuditPayload 全建出来了"的核对 ——
 * 如果真实代码走的是惰性路径, 那句话就是错的, 对应的优化空间也就不存在。
 */
internal static class PayloadProbe
{
    private static readonly FieldInfo DataField =
        typeof(SessionEvent).GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo RawField =
        typeof(SessionEvent).GetField("_rawRecord", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo DeferredField =
        typeof(SessionEvent).GetField("_deferred", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: probe <sessionsRoot> <sessionIdPrefix>");
            return 2;
        }
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        var persistence = new JsonlSessionPersistence(args[1]);
        var match = persistence.List()
            .FirstOrDefault(snapshot => snapshot.Header.Id.Value.StartsWith(args[2], StringComparison.Ordinal));
        if (match is null)
        {
            Console.Error.WriteLine($"no session starting with {args[2]} under {args[1]}");
            return 1;
        }
        var id = match.Header.Id;
        Console.WriteLine($"session {id.Value} events={match.EventCount:N0} bytes={match.SizeBytes:N0}");

        using var handle = persistence.Open(id, SessionAccess.Read);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var read = handle.Read();
        watch.Stop();
        var readAllocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine($"handle.Read: {watch.Elapsed.TotalMilliseconds:F0}ms events={read.Count:N0} alloc {readAllocated / 1024.0 / 1024.0:F0}MB");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        before = GC.GetTotalAllocatedBytes(precise: true);
        watch.Restart();
        var session = SessionRestore.Restore(id, persistence, handle);
        watch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine($"Restore: {watch.Elapsed.TotalMilliseconds:F0}ms alloc {allocated / 1024.0 / 1024.0:F0}MB");
        Console.WriteLine($"windowed={session.ResidentFrom > 0} residentFrom={session.ResidentFrom:N0} total={session.Seq:N0}");

        var tally = new Dictionary<string, long>(StringComparer.Ordinal);
        long materialized = 0, lazy = 0, deferred = 0;
        foreach (var sessionEvent in session.SnapshotEvents())
        {
            if (DeferredField.GetValue(sessionEvent) is not null)
                deferred += 1;
            else if (DataField.GetValue(sessionEvent) is not null)
                materialized += 1;
            else if (RawField.GetValue(sessionEvent) is ReadOnlyMemory<byte> { IsEmpty: false })
                lazy += 1;
            var key = sessionEvent.Type;
            tally[key] = tally.GetValueOrDefault(key) + 1;
        }
        Console.WriteLine($"events scanned: materialized={materialized:N0} lazy(rawRecord)={lazy:N0} deferred={deferred:N0}");
        foreach (var (type, count) in tally.OrderByDescending(kv => kv.Value).Take(6))
            Console.WriteLine($"  {count,10:N0}  {type}");
        return 0;
    }
}
