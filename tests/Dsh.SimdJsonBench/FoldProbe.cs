using Dsh.Core;
using Dsh.Llm;

namespace Dsh.SimdJsonBench;

/**
 * 核对两件事, 都要用产品代码的真实行为回答:
 *
 * 1. **折叠会不会把惰性负载拉出来?**
 *    代码里 `Session.FoldAggregates` 第一句是 `switch (sessionEvent.Data)`,
 *    `Surface.PlanSurfaceEvent` 第一句是 `if (sessionEvent.Data is SessionRevertPayload revert)` ——
 *    两条都对**每一条事件**取 Data。所以惰性负载在折叠时会被全部物化。
 *    这里用 SessionEvent.Deferred 造 n 条惰性事件验证这一点。
 *
 * 2. **折叠状态机本身对每条事件要多少钱?**（与负载无关的部分）
 *    用"已经物化好的极简负载"跑一遍, 得到状态机的单价。
 */
internal static class FoldProbe
{
    private static readonly System.Reflection.FieldInfo ResolvedField =
        typeof(SessionEvent).GetField("_resolved", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

    public static int Run(string[] args)
    {
        var count = args.Length > 1 ? int.Parse(args[1]) : 200_000;
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        Deferred(count);
        StateMachine(count);
        return 0;
    }

    /** 惰性事件在折叠时被物化多少次。 */
    private static void Deferred(int count)
    {
        var resolved = 0;
        var events = new List<SessionEvent>(count);
        for (var index = 0; index < count; index += 1)
        {
            var seq = index;
            events.Add(SessionEvent.Deferred(seq, () =>
            {
                resolved += 1;
                return new SessionEvent
                {
                    Type = SafetyDecisionAuditPayload.EventType,
                    Seq = seq,
                    Time = 1794914980918,
                    Ignorable = true,
                    Data = Safety(),
                };
            }));
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _ = Session.FromRestore(new SessionId("probe"), events, Header(), 0);
        watch.Stop();
        var resolvedAfterRestore = resolved;
        Console.WriteLine($"惰性 {count:N0} 条 → FromRestore {watch.Elapsed.TotalMilliseconds:F0}ms, 被物化 {resolvedAfterRestore:N0} 条 ({resolvedAfterRestore * 100.0 / count:F1}%)");
        _ = ResolvedField;
    }

    /** 折叠状态机单价: 负载已物化（同一个实例复用）, 只量状态机。 */
    private static void StateMachine(int count)
    {
        var shared = Safety();
        var events = new List<SessionEvent>(count);
        for (var index = 0; index < count; index += 1)
            events.Add(new SessionEvent
            {
                Type = SafetyDecisionAuditPayload.EventType,
                Seq = index,
                Time = 1794914980918,
                Ignorable = true,
                Data = shared,
            });
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _ = Session.FromRestore(new SessionId("probe"), events, Header(), 0);
        watch.Stop();
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine($"已物化 {count:N0} 条 → FromRestore {watch.Elapsed.TotalMilliseconds:F0}ms alloc {allocated / 1024.0 / 1024.0:F0}MB ({watch.Elapsed.TotalMilliseconds * 1000 / count:F3}µs/条)");
    }

    private static SafetyDecisionAuditPayload Safety() => new(
        RuleId: null, RuleKind: "default", AutoApprove: true, Decision: "allow",
        Tool: "read", Dialect: null, MatchedField: [], MatchedPattern: [],
        Path: @"D:\X\TUISETTINGS.CS", Intent: "read",
        SessionId: "345b074a", CallId: "call-1", Timestamp: 1794914980918);

    private static SessionHeader Header() => new()
    {
        Version = SessionHeader.SessionFormatVersion,
        Id = new SessionId("probe"),
        Title = "probe",
        CreatedAt = 1794914899352,
        Cwd = @"D:\X",
        IsSeeded = false,
    };
}
