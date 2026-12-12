namespace Dsh.Tui;

/**
 * 界面用的终端描述: 从宿主的会话表映射出来, 只含界面要画的那几列。
 *
 * 终端由宿主持有, 这里只是本进程内部的视图模型。
 */
internal sealed class RemoteTerminal
{
    public string Id { get; set; } = "";

    public string Command { get; set; } = "";

    public DateTimeOffset StartedAt { get; set; }

    public string Status { get; set; } = "";

    public int? ExitCode { get; set; }

    public int? Pid { get; set; }

    public int Columns { get; set; }

    public int Rows { get; set; }

    /** 这个终端里跑的外部 Agent 种类(外部 Agent 会话才有); 无则 null。 */
    public string? AgentSessionId { get; set; }


    /** 终端内部发布的窗格目录; 宿主不提供这一层, 恒为 null。 */
    public List<PaneSnapshot>? Panes { get; set; }
}

/** 一个终端里某个窗格的尾行快照(总览与 pane 工具用)。 */
internal sealed class PaneSnapshot
{
    public int Id { get; set; }

    public string Kind { get; set; } = "";

    public string Title { get; set; } = "";

    public string? SessionId { get; set; }

    public string? PtyId { get; set; }

    /** 该窗格所在的终端程序名(总览里显示用)。 */
    public string? Command { get; set; }

    public bool Focused { get; set; }

    public bool Exited { get; set; }

    public List<string>? Lines { get; set; }

    /** 发布时是否因总量上限被裁剪(只保留了尾行的一部分)。 */
    public bool Truncated { get; set; }
}





