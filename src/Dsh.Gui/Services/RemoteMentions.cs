using Dsh.Interaction;
using Dsh.RemoteHost;
using Dsh.Transport;

namespace Dsh.Gui.Services;

/**
 * `@` 引用的候选: 会话匹配与本地一致, 文件系统条目从会话所在机器读取并按远端平台的分隔符解析。
 * 本地会话的补全直接查本机文件系统(MentionResolver), 远端会话没有本机路径可查, 只能走 host.fs.list。
 */
public static class RemoteMentions
{
    public static async Task<IReadOnlyList<string>> ResolveCandidatesAsync(
        IWorkspaceFiles files,
        string token,
        string cwd,
        RemotePathStyle style,
        IReadOnlyList<MentionSessionInfo> sessions,
        CancellationToken cancellationToken)
        => [.. MentionResolver.SessionCandidates(token, sessions), .. await ResolveFileCandidatesAsync(files, token, cwd, style, cancellationToken).ConfigureAwait(false)];

    public static async Task<IReadOnlyList<string>> ResolveFileCandidatesAsync(
        IWorkspaceFiles files,
        string token,
        string cwd,
        RemotePathStyle style,
        CancellationToken cancellationToken)
    {
        var (directory, prefix) = ResolveListing(token, string.IsNullOrEmpty(cwd) ? RemotePaths.Home : cwd, style);
        RemoteDirectoryListing listing;
        try
        {
            listing = await files.ListDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or JsonRpcException or StreamJsonRpc.RemoteRpcException)
        {
            return [];
        }
        var directories = listing.Entries
            .Where(entry => entry.IsDirectory && entry.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => DisplayPath(cwd, entry.Path, style));
        var filesInDirectory = listing.Entries
            .Where(entry => !entry.IsDirectory && entry.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => DisplayPath(cwd, entry.Path, style));
        return [.. directories, .. filesInDirectory];
    }

    /** 空 token 或结尾分隔符 → 列 cwd / 该目录的子项; 否则在该路径的父目录里按最后一段前缀过滤。 */
    private static (string Directory, string Prefix) ResolveListing(string token, string cwd, RemotePathStyle style)
    {
        if (token.Length == 0)
            return (cwd, "");
        var separator = style == RemotePathStyle.Windows ? '\\' : '/';
        var normalized = style == RemotePathStyle.Windows
            ? token.Replace('/', '\\')
            : token.Replace('\\', '/');
        var resolved = RemotePaths.Resolve(cwd, normalized, style);
        if (normalized.EndsWith(separator))
            return (resolved, "");
        var prefix = RemotePaths.FileName(resolved, style);
        var directory = RemotePaths.DirectoryName(resolved, style);
        if (style == RemotePathStyle.Windows && directory.Length == 2 && char.IsLetter(directory[0]) && directory[1] == ':')
            directory += separator;
        return (directory.Length == 0 ? cwd : directory, prefix);
    }

    /** 会话内引用的显示形式与本地一致: 落在 cwd 下给相对路径(统一用 '/'), 否则保留远端绝对路径。 */
    private static string DisplayPath(string cwd, string path, RemotePathStyle style)
    {
        if (string.IsNullOrEmpty(cwd))
            return path;
        var comparison = style == RemotePathStyle.Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var basePath = style == RemotePathStyle.Windows ? cwd.TrimEnd('/', '\\') : cwd.TrimEnd('/');
        if (path.Length <= basePath.Length || !path.StartsWith(basePath, comparison))
            return path;
        if (path[basePath.Length] is not ('/' or '\\'))
            return path;
        return path[(basePath.Length + 1)..].Replace('\\', '/');
    }
}
