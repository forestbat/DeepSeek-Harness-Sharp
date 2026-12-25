using System.Text;
using System.Text.RegularExpressions;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Plugins;
using Dsh.RemoteHost;

namespace Dsh.Interaction;

public sealed record MentionSessionInfo(string Id, string? Title, string? Summary, long CreatedAt = 0)
{
    public static MentionSessionInfo FromSnapshot(SessionPersistenceSnapshot snapshot)
        => new(snapshot.Header.Id.Value, snapshot.Header.Title, null, snapshot.Header.CreatedAt);
}

public sealed record MentionPluginInfo(string Package, string? Description, bool Enabled, bool Installed = true)
{
    public static IReadOnlyList<MentionPluginInfo> FromManager(HarnessPluginManager manager, CancellationToken cancellationToken = default)
        => [.. manager.GetPluginSummaries(cancellationToken).Select(summary => new MentionPluginInfo(summary.Package, summary.Description, summary.Enabled, summary.Installed))];

    public static MentionPluginInfo FromRemote(RemotePluginInfo plugin)
        => new(plugin.Package, plugin.Description, plugin.Enabled, plugin.Installed);

    public static IReadOnlyList<MentionPluginInfo> FromSettings(IReadOnlyDictionary<string, PluginSetting> plugins)
        => [.. plugins
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new MentionPluginInfo(
                entry.Key,
                entry.Value.Enabled ? "configured (enabled)" : "configured (disabled)",
                entry.Value.Enabled,
                Installed: false))];
}

/** Thread-safe TTL, state-version, and failure-cooldown cache for plugin mention candidates shared by GUI and TUI, bucketed per scope. */
public sealed class MentionPluginCache
{
    public const long DefaultTtlMs = 2000;
    public const long DefaultFailureCooldownMs = 5000;
    private sealed record CacheEntry(IReadOnlyList<MentionPluginInfo>? Items, long Version, long UpdatedAt, long CooldownUntil);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private long _epoch;

    private static string BucketKey(string? scope) => scope is null ? "\0" : $"s:{scope}";

    public (IReadOnlyList<MentionPluginInfo>? Items, IReadOnlyList<MentionPluginInfo>? StaleItems, long Epoch, bool Stale, bool CoolingDown) Read(
        string? scope = null, long version = -1, bool enforceTtl = true)
    {
        lock (_gate)
        {
            var now = Environment.TickCount64;
            if (!_entries.TryGetValue(BucketKey(scope), out var entry))
                return (null, null, _epoch, true, false);
            var coolingDown = entry.CooldownUntil > now;
            if (entry.Items is null)
                return (null, null, _epoch, !coolingDown, coolingDown);
            var expired = enforceTtl && now - entry.UpdatedAt >= DefaultTtlMs;
            var versionMatches = version < 0 || entry.Version == version;
            var valid = !expired && versionMatches;
            var stale = expired || !versionMatches;
            return (valid ? entry.Items : null, entry.Items, _epoch, stale, coolingDown);
        }
    }

    public IReadOnlyList<MentionPluginInfo> GetOrRefresh(HarnessPluginManager manager, CancellationToken cancellationToken = default)
    {
        var version = manager.StateVersion;
        var (cached, _, epoch, _, _) = Read(version: version, enforceTtl: false);
        if (cached is not null)
            return cached;
        var loaded = MentionPluginInfo.FromManager(manager, cancellationToken);
        Store(loaded, version: version, epoch: epoch);
        return loaded;
    }

    public void Store(IReadOnlyList<MentionPluginInfo> items, string? scope = null, long version = -1, long? epoch = null)
    {
        lock (_gate)
        {
            if (epoch is { } expected && _epoch != expected)
                return;
            _entries[BucketKey(scope)] = new CacheEntry(items, version, Environment.TickCount64, 0);
        }
    }

    public bool RecordFailure(string? scope = null, long? epoch = null, long cooldownMs = DefaultFailureCooldownMs)
    {
        lock (_gate)
        {
            if (epoch is { } expected && _epoch != expected)
                return false;
            var key = BucketKey(scope);
            var existing = _entries.GetValueOrDefault(key);
            var now = Environment.TickCount64;
            var wasCoolingDown = existing is not null && existing.CooldownUntil > now;
            _entries[key] = new CacheEntry(existing?.Items, existing?.Version ?? -1, existing?.UpdatedAt ?? 0, now + cooldownMs);
            return !wasCoolingDown;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _epoch++;
            _entries.Clear();
        }
    }
}

public sealed record MentionCandidate(
    string Label,
    string Description,
    string InsertText);

/**
 * `@` 引用的解析: 会话 id/标题与已安装插件优先, 否则按 cwd 匹配文件系统条目。
 * 展开时只把**会话**引用换成元信息块; 文件/目录与规范插件引用保留用户输入的文本。
 */
public static partial class MentionResolver
{
    [GeneratedRegex(@"@([^\s@]+)", RegexOptions.Compiled)]
    private static partial Regex MentionPattern();

    public static Task<IReadOnlyList<MentionCandidate>> ResolveCandidateItemsAsync(
        string token,
        string cwd,
        IReadOnlyList<MentionSessionInfo> sessions,
        IReadOnlyList<MentionPluginInfo>? plugins = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() => ResolveCandidateItems(token, cwd, sessions, plugins), cancellationToken);

    public static IReadOnlyList<MentionCandidate> ResolveCandidateItems(
        string token,
        string cwd,
        IReadOnlyList<MentionSessionInfo> sessions,
        IReadOnlyList<MentionPluginInfo>? plugins = null)
        => CombineCandidateItems(
            token,
            sessions,
            plugins,
            ResolveFileSystemCandidates(token, cwd).Select(path => new MentionCandidate($"@{path}", "", path)));

    public static IReadOnlyList<MentionCandidate> CombineCandidateItems(
        string token,
        IReadOnlyList<MentionSessionInfo> sessions,
        IReadOnlyList<MentionPluginInfo>? plugins,
        IEnumerable<MentionCandidate> fileItems)
    {
        var pluginItems = ResolvePluginCandidates(token, plugins);
        if (string.IsNullOrEmpty(token))
            return [.. pluginItems, .. fileItems];
        var sessionItems = SessionCandidates(token, sessions)
            .Select(sessionId =>
            {
                var description = sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal))?.Title ?? "";
                return new MentionCandidate($"@{sessionId}", description, sessionId);
            });
        return [.. sessionItems, .. pluginItems, .. fileItems];
    }

    /** 会话候选: 按 id 或标题前缀匹配; 空 token 不列会话(与文件候选的规则一致)。 */
    public static IReadOnlyList<string> SessionCandidates(string token, IReadOnlyList<MentionSessionInfo> sessions)
        => token.Length == 0
            ? []
            : [.. sessions
                .Where(session => session.Id.StartsWith(token, StringComparison.OrdinalIgnoreCase)
                    || (session.Title?.StartsWith(token, StringComparison.OrdinalIgnoreCase) ?? false))
                .Select(session => session.Id)];

    /** 仅当光标落在未完成的「@token」区间内或紧邻末尾时才算活跃引用; 规范插件引用与后续提示词不触发补全。 */
    public static bool TryGetActiveToken(string text, int caret, out int start, out int end)
    {
        start = 0;
        end = 0;
        if (string.IsNullOrEmpty(text) || caret <= 0)
            return false;
        var searchStart = Math.Min(caret, text.Length) - 1;
        var at = text.LastIndexOf('@', searchStart);
        if (at < 0)
            return false;
        var tokenStart = at + 1;
        if (at > 0 && text[at - 1] == '@' && (at == 1 || char.IsWhiteSpace(text[at - 2])))
            at--;
        var canonical = PluginMentionCodec.CollectCanonicalSpans(text);
        if (PluginMentionCodec.IsInsideCanonicalSpan(canonical, at)
            || PluginMentionCodec.IsInsideCanonicalSpan(canonical, tokenStart - 1))
            return false;
        var tokenEnd = tokenStart;
        while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]) && text[tokenEnd] != '@')
            tokenEnd++;
        start = at;
        end = tokenEnd;
        return caret > at && caret <= tokenEnd;
    }

    /** 只替换引用 token 区间并补尾随空格, token 之后已输入的提示词原样保留; 返回新文本与光标位置。 */
    public static (string Text, int Caret) ReplaceActiveToken(string text, int start, int end, string candidate)
        => ($"{text[..start]}@{candidate} {text[end..]}", start + candidate.Length + 2);

    /**
     * 只展开会话引用(`@会话id/标题` → 一段元信息); 文件与目录引用原样留在文本里。
     *
     * 旧做法把被引用文件的正文(或目录清单)抄进用户消息: 每次引用都是几十 KB 的不可回收文本,
     * 压缩要为它重写摘要, 保留尾部也被它占满; 而模型要内容时用 read/grep 自己取, 又快又不带无关行。
     */
    public static string ExpandMentions(string text, IReadOnlyList<MentionSessionInfo> sessions)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        var canonical = PluginMentionCodec.CollectCanonicalSpans(text);
        return MentionPattern().Replace(text, match =>
        {
            if (PluginMentionCodec.IsInsideCanonicalSpan(canonical, match.Index))
                return match.Value;
            var session = FindSession(match.Groups[1].Value, sessions);
            return session is null ? match.Value : FormatSession(session);
        });
    }

    private static MentionSessionInfo? FindSession(string token, IReadOnlyList<MentionSessionInfo> sessions)
        => sessions.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, token, StringComparison.OrdinalIgnoreCase)
            || string.Equals(candidate.Title, token, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> ResolveFileSystemCandidates(string token, string cwd)
    {
        try
        {
            var (directory, prefix) = ResolveListing(token, cwd);
            if (directory is null || !Directory.Exists(directory))
                return [];
            var directories = Directory.EnumerateDirectories(directory)
                .Select(Path.GetFileName)
                .Where(name => name is not null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
            var files = Directory.EnumerateFiles(directory)
                .Select(Path.GetFileName)
                .Where(name => name is not null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase);
            return [.. directories.Concat(files)
                .Select(name => Slash(Path.GetRelativePath(cwd, Path.Combine(directory, name!))))];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /** 空 token 或结尾分隔符 → 列 cwd / 该目录的子项; 否则在 token 的父目录里按最后一段前缀过滤。 */
    private static (string? Directory, string Prefix) ResolveListing(string token, string cwd)
    {
        if (string.IsNullOrEmpty(token))
            return (cwd, "");
        var normalized = token.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        if (normalized.EndsWith(Path.DirectorySeparatorChar))
            return (Path.GetFullPath(Path.Combine(cwd, normalized)), "");
        var fullPath = Path.GetFullPath(Path.Combine(cwd, token));
        return (Path.GetDirectoryName(fullPath), Path.GetFileName(fullPath));
    }

    private static string FormatSession(MentionSessionInfo session)
    {
        var builder = new StringBuilder();
        builder.AppendLine();
        builder.AppendLine($"[session {session.Id}]");
        if (!string.IsNullOrWhiteSpace(session.Title))
            builder.AppendLine($"Title: {session.Title}");
        if (!string.IsNullOrWhiteSpace(session.Summary))
            builder.AppendLine($"Summary: {session.Summary}");
        return builder.ToString().TrimEnd();
    }

    public static IReadOnlyList<MentionCandidate> ResolvePluginCandidates(
        string token,
        IReadOnlyList<MentionPluginInfo>? plugins)
    {
        if (plugins is null or { Count: 0 })
            return [];
        return
        [
            .. plugins
                .Select(plugin => (Plugin: plugin, Rank: PluginMatchRank(token, plugin)))
                .Where(item => item.Rank >= 0)
                .OrderBy(item => item.Rank)
                .ThenByDescending(item => item.Plugin.Installed && item.Plugin.Enabled)
                .ThenByDescending(item => item.Plugin.Installed)
                .ThenBy(item => item.Plugin.Package, StringComparer.OrdinalIgnoreCase)
                .Select(item => FormatPluginCandidate(item.Plugin)),
        ];
    }

    private static int PluginMatchRank(string token, MentionPluginInfo plugin)
    {
        if (string.IsNullOrEmpty(token))
            return 0;
        var trimmed = token.TrimStart('@');
        if (trimmed.Length == 0)
            return 0;
        if (plugin.Package.StartsWith(token, StringComparison.OrdinalIgnoreCase)
            || plugin.Package.TrimStart('@').StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            return 0;
        var slash = plugin.Package.IndexOf('/');
        if (slash >= 0 && plugin.Package[(slash + 1)..].StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
            return 1;
        if (trimmed.Length >= 2 && plugin.Package.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            return 2;
        return -1;
    }

    private static MentionCandidate FormatPluginCandidate(MentionPluginInfo plugin)
    {
        var displayName = PluginMentionCodec.FormatLabel(plugin.Package);
        var label = displayName.StartsWith('@') ? displayName : $"@{displayName}";
        var description = FormatPluginStateDescription(plugin.Enabled, plugin.Installed, plugin.Description);
        var insertText = PluginMentionCodec.FormatToken(plugin.Package);
        return new MentionCandidate(label, description, insertText);
    }

    private static string FormatPluginStateDescription(bool enabled, bool installed, string? rawDescription)
    {
        var clean = rawDescription?.Trim();
        if (!installed)
        {
            if (string.IsNullOrEmpty(clean))
                return "not-installed";
            return clean.StartsWith("not-installed", StringComparison.OrdinalIgnoreCase) ? clean : $"not-installed · {clean}";
        }
        if (string.IsNullOrEmpty(clean))
            return enabled ? "enabled" : "disabled";
        if (!enabled)
            return clean.StartsWith("disabled", StringComparison.OrdinalIgnoreCase) ? clean : $"disabled · {clean}";
        return clean.StartsWith("enabled", StringComparison.OrdinalIgnoreCase) ? clean : $"enabled · {clean}";
    }

    private static string Slash(string path)
        => Path.DirectorySeparatorChar == '/'
            ? path
            : path.Replace(Path.DirectorySeparatorChar, '/');
}
