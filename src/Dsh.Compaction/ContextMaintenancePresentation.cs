using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Compaction;

/**
 * 把压缩事件翻译成交互层的中立视图(见 IContextMaintenancePresenter)。
 *
 * 这样 TUI/GUI 只依赖 Dsh.Interaction 就能渲染压缩进度, 不必引用本程序集;
 * 本插件没装时界面那边的取值为 null, 压缩进度自然不显示, 其余功能不受影响。
 */
public sealed class CompactionMaintenancePresenter(Context ctx)
    : Service(ctx, IContextMaintenancePresenter.ServiceName), IContextMaintenancePresenter
{
    public static CompactionMaintenancePresenter Register(Context ctx) => new(ctx);

    /**
     * 先比 `Type` 再取 `Data`: 调用方对**每一个**回放的事件都会问一次(尾窗两万条),
     * 而只有 `compaction/*` 四类才可能属于整理。信封上的 `Type` 不需要解析, 其余类型因此一条载荷都不必取 ——
     * 整理事件在日志里本来就只占极少数, 这条判据在任何语料上都成立, 与各类事件的实际占比无关。
     */
    public ContextMaintenanceEvent? Describe(SessionEvent sessionEvent) => sessionEvent.Type switch
    {
        CompactionEventTypes.Start when sessionEvent.Data is CompactionStartPayload => new ContextMaintenanceEvent.Started(),
        CompactionEventTypes.Prune when sessionEvent.Data is CompactionPrunePayload prune
            => new ContextMaintenanceEvent.Pruned(prune.ShadowedSeqs.Count, prune.ShadowedTokenCount),
        CompactionEventTypes.Summary when sessionEvent.Data is CompactionSummaryPayload summary
            => new ContextMaintenanceEvent.Summarized(
                summary.ShadowedSeqs.Count,
                summary.ShadowedTokenCount,
                MessageText.Flatten(summary.Summary)),
        CompactionEventTypes.End when sessionEvent.Data is CompactionEndPayload { Error: { Length: > 0 } failure }
            => new ContextMaintenanceEvent.Failed(failure),
        CompactionEventTypes.End when sessionEvent.Data is CompactionEndPayload => new ContextMaintenanceEvent.Finished(),
        _ => null,
    };

    public bool IsCheckpointMessage(MessageSource source) => CompactionCheckpoint.IsCheckpointSource(source);
}
