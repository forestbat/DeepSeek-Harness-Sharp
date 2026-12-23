using Dsh.Gui.ViewModels;
using Dsh.Workspace;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;

namespace Dsh.Gui.Services;

/**
 * 侧栏会话目录: 只认 host 报上来的会话。
 *
 * 侧栏曾自己扫一遍本地库来补齐 host 列表里没有的历史会话 —— 切到本地库后端之后, 那次扫描就是
 * GUI 抢排他锁的源头, 而它补的东西 host 的 `ListSessionsAsync` 已经列全(库里的历史 + 内存里的活会话)。
 */
public sealed class SessionCatalog(FleetWorkspace fleet)
{
    /** 空 cwd 会话的占位分组名。 */
    public const string UnspecifiedWorkspace = "未指定目录";

    public IReadOnlyList<SessionNodeViewModel> Load(
        string machine = MachineSpec.LocalName,
        Func<SessionId, bool>? isFocused = null,
        IReadOnlyDictionary<SessionId, SessionNodeViewModel>? existing = null,
        Func<RemoteSessionSummary, RemoteSessionSummary>? adjustSummary = null)
        => [.. (fleet.Find(machine)?.Sessions ?? [])
            .Where(session => session.Kind == HostSessionKinds.Harness)
            .Select(session => CreateOrUpdate(
                adjustSummary is not null ? adjustSummary(session) : session,
                machine == MachineSpec.LocalName,
                isFocused?.Invoke(SessionId.Create(session.SessionId)) == true,
                existing))
            .OrderByDescending(node => node.CreatedAt)];

    private static SessionNodeViewModel CreateOrUpdate(
        RemoteSessionSummary session,
        bool localMachine,
        bool isFocused,
        IReadOnlyDictionary<SessionId, SessionNodeViewModel>? existing)
    {
        var id = SessionId.Create(session.SessionId);
        var path = WorkspacePath(session.ProjectPath, localMachine);
        if (existing is not null
            && existing.TryGetValue(id, out var cached)
            && string.Equals(cached.WorkspacePath, path, StringComparison.Ordinal)
            && string.Equals(cached.Cwd, session.ProjectPath ?? "", StringComparison.Ordinal))
        {
            cached.UpdateFromSummary(session, isFocused);
            return cached;
        }
        var created = new SessionNodeViewModel
        {
            SessionId = id,
            Workspace = WorkspaceDisplayName(path),
            WorkspacePath = path,
            Cwd = session.ProjectPath ?? "",
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(session.CreatedAt),
        };
        created.UpdateFromSummary(session, isFocused);
        return created;
    }

    /**
     * 分组键: 归一化后的完整路径; 空 cwd 归到一个占位组。
     * 只有本机路径能用本机 OS 规则归一化: 远端路径交给 Path.GetFullPath 会变成 "D:\home\pub\x" 这类客户端路径
     * (远端 Linux 上是 /home/pub/x), 再被当成页面路径送回远端就是一个不存在的目录。
     */
    public static string WorkspacePath(string? cwd, bool localMachine = true)
    {
        if (string.IsNullOrWhiteSpace(cwd))
            return UnspecifiedWorkspace;
        var trimmed = cwd.Trim();
        if (!localMachine)
            return trimmed;
        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch (Exception)
        {
            return trimmed;
        }
    }

    /** 显示名: 末段目录名; 占位分组原样返回。 */
    public static string WorkspaceDisplayName(string path)
    {
        if (path == UnspecifiedWorkspace)
            return path;
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return name.Length > 0 ? name : trimmed;
    }
}
