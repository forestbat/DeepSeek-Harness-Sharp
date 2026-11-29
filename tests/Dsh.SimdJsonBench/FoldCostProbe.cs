using Dsh.Core;
using Dsh.Llm;
using Dsh.Persistence;

namespace Dsh.SimdJsonBench;

/**
 * 量"折叠时取 Data"到底值多少。
 *
 * 代码事实: `Surface.PlanSurfaceEvent` 第一句 `if (sessionEvent.Data is SessionRevertPayload revert)`、
 * `Session.FoldAggregates` 第一句 `switch (sessionEvent.Data)` —— 两条都对每一条事件取 Data。
 * SafetyDecisionAudit 既不是 surface-eligible、也不参与 FoldAggregates 的任何分支,
 * 所以这个取用纯粹是白花的。这里分别量:
 *   touchType   只读 Type（折叠真正需要的最小信息）
 *   touchData   读 Data（当前实现）
 * 二者之差就是"先按 Type 分派"能省下的钱。
 */
internal static class FoldCostProbe
{
    public static int Run(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("usage: foldcost <sessionsRoot> <sessionIdPrefix>");
            return 2;
        }
        DshJson.RegisterResolver(DshCoreJsonContext.Default);
        var persistence = new JsonlSessionPersistence(args[1]);
        var match = persistence.List()
            .FirstOrDefault(snapshot => snapshot.Header.Id.Value.StartsWith(args[2], StringComparison.Ordinal));
        if (match is null)
            return 2;
        using var handle = persistence.Open(match.Header.Id, SessionAccess.Read);
        var events = handle.Read();
        Console.WriteLine($"events={events.Count:N0}");

        Measure("只读 Type", events, sessionEvent => _ = sessionEvent.Type);
        Measure("读 Data（当前实现）", events, sessionEvent => _ = sessionEvent.Data);
        Measure("Type + IsSurfaceEligible", events, sessionEvent => _ = sessionEvent.IsSurfaceEligible);
        return 0;
    }

    private static void Measure(string label, IReadOnlyList<SessionEvent> events, Action<SessionEvent> body)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var sessionEvent in events)
            body(sessionEvent);
        watch.Stop();
        Console.WriteLine($"{label}: {watch.Elapsed.TotalMilliseconds:F0}ms ({watch.Elapsed.TotalMilliseconds * 1000 / events.Count:F3}µs/条)");
    }
}
