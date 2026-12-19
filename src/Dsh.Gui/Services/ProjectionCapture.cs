using Dsh.Gui.ViewModels;

namespace Dsh.Gui.Services;

/** 把视图模型的消息与界面状态抓成投影缓存 DTO 的公共转换。 */
internal static class ProjectionCapture
{
    public static MessageSnapshot SnapshotMessage(MessageViewModel message, List<DiffCardSnapshot> diffs)
    {
        int? diff = null;
        if (message.Diff is { } card)
        {
            diff = diffs.Count;
            diffs.Add(DiffCardSnapshot.FromCard(card));
        }
        return new MessageSnapshot
        {
            Role = message.Role,
            Kind = (int)message.Kind,
            Text = message.Text,
            Seq = message.Seq,
            RenderSeq = message.RenderSeq,
            Time = message.Time,
            Detail = message.Detail,
            IsExpanded = message.IsExpanded,
            IsStreaming = message.IsStreaming,
            Feedback = (int)message.Feedback,
            ToolName = message.ToolName,
            ArgumentText = message.ArgumentText,
            ResultText = message.ResultText,
            HasResult = message.HasResult,
            IsToolError = message.IsToolError,
            IsDiffExpanded = message.IsDiffExpanded,
            IsSubagentTool = message.IsSubagentTool,
            SubagentLabel = message.SubagentLabel,
            SubagentSessionId = message.SubagentSessionId?.Value,
            Diff = diff,
            DiffResultSeq = message.DiffSourceSeq,
        };
    }

    public static ProjectionUiState CaptureUiState(IReadOnlyList<MessageViewModel> messages)
    {
        var states = new List<MessageUiState>(messages.Count);
        for (var index = 0; index < messages.Count; index += 1)
        {
            var message = messages[index];
            states.Add(new MessageUiState(index, message.IsExpanded, message.IsDiffExpanded, (int)message.Feedback));
        }
        return new ProjectionUiState { States = states };
    }
}
