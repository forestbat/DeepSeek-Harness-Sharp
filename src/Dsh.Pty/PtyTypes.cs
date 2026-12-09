namespace Dsh.Pty;

public readonly record struct PtySessionId(string Value)
{
    public static PtySessionId Create(string value) => new(value);

    public override string ToString() => Value;
}

public enum PtySessionStatus
{
    Running,
    Exited,
}

public sealed record PtyStartInfo
{
    public required string FileName { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = [];

    public string? WorkingDirectory { get; init; }

    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    /** harness 持久化根(会话归属): 启动终端时带上, 子进程据此解析自己的会话与日志。 */
    public string? Home { get; init; }

    public int Rows { get; init; } = 24;

        public int Columns { get; init; } = 80;

        /** 子进程是否要鼠标事件; 终端前端据此决定要不要替它打开上报。 */
        public bool WantsMouse { get; init; }

        public string Command => string.Join(' ', new[] { FileName }.Concat(Arguments));
}

public sealed record PtySessionInfo(
    PtySessionId Id,
    string Command,
    DateTimeOffset StartedAt,
    int? Pid,
    PtySessionStatus Status,
    int? ExitCode,
    bool IsAttached,
    int Columns = 0,
    int Rows = 0,
    bool WantsMouse = false,
    string? Home = null);


