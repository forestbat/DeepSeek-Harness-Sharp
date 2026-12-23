using System.Text.Json;
using System.Text.Json.Serialization;
using Dsh.Agent;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Runtime.Events;
using Dsh.Sdk;
using Dsh.Transport;
using Dsh.Workspace;
using StreamJsonRpc;

namespace Dsh.Tui;

/**
 * 会话目录与跨会话动作从哪来: 本进程拥有会话时直接读本地库, 客户端时全部走宿主。
 *
 * TUI 只剩两种形态, 这个接口就是它们的分界: 会话列表、删除、改名、分叉与"删掉某个会话"都要
 * 落到真正的持有者身上 —— 客户端在本进程读库只会读到空目录, 因为它根本没有库。
 */
public interface ITuiSessions
{
    /** `/session`、`@` 引用与总览用的会话目录(不含子代理会话)。 */
    Task<IReadOnlyList<MentionSessionInfo>> ListAsync(CancellationToken cancellationToken);

    /** Returns full session summaries including read/unread and failure completion metadata. */
    Task<IReadOnlyList<RemoteSessionSummary>> ListSummariesAsync(CancellationToken cancellationToken);

    Task<RemoteInboxMutationResult?> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken);

    Task<RemoteInboxMutationResult?> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken);

    Task<RemoteSessionSummary?> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn, bool? manualUnread, CancellationToken cancellationToken);

    /** Records a local turn completion so standalone TUI mode tracks unread completion indicators. */
    void RecordLocalCompletion(string sessionId, bool failed, bool acknowledgeIfNotManualUnread = false);

    event Action? SummariesChanged;

    Task DeleteAsync(string sessionId, CancellationToken cancellationToken);

    Task RenameAsync(string sessionId, string title, CancellationToken cancellationToken);

    /** 从某条用户消息所属回合之前分叉; 返回新会话 id。 */
    Task<string> ForkAsync(string sessionId, long seq, CancellationToken cancellationToken, string? cwd = null);

    /** 子代理树: 客户端要从宿主拿, 本地进程只认自己的注册表。 */
    Task<IReadOnlyList<SubagentNode>> SubagentsAsync(SessionId rootSessionId, CancellationToken cancellationToken);

    /**
     * 整段用户消息时间线。客户端问宿主一次拿全(它不必按页把日志读一遍, 与 GUI 的时间轴同一条路径);
     * 本进程拥有会话时返回 null —— 窗格自己的增量索引比它更细, 也已经是同一份数据。
     */
    Task<IReadOnlyList<SessionTimeline.Entry>?> TimelineAsync(string sessionId, CancellationToken cancellationToken);

    /**
     * 回退到该消息所属回合之前。客户端交给宿主执行(它才是会话持有者: 检查点恢复与会话截断都在那边);
     * 本进程拥有会话时返回 null, 由调用方就地做。
     */
    Task<string?> RevertAsync(string sessionId, long seq, CancellationToken cancellationToken);

    /**
     * 打开一个会话的只读视图(子代理窗格渲染用): 视图持续跟随该会话的事件, 释放即停止跟随。
     * 本地进程直接交出已注册的会话, 客户端则建一条到宿主的投影。
     */
    Task<TuiSessionView> OpenSessionAsync(SessionId sessionId, CancellationToken cancellationToken);

    /**
     * 子代理树变了(某个子会话开跑/收尾)。
     *
     * 本地进程听运行时的全局通知, 客户端听宿主推来的那条流 —— 两者都只负责"该重新问一次了",
     * 具体子树仍按 `SubagentsAsync` 去问。
     */
    event Action? SubagentsChanged;
}

/** 一个会话视图: `Lifetime` 释放后不再跟随事件(会话本身不受影响)。 */
public readonly record struct TuiSessionView(Session Session, IDisposable Lifetime);

internal sealed record LocalReadState(int CompletedTurn, bool LastFailed, int ReadTurn, bool ManualUnread, long LastActivityAt);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(Dictionary<string, LocalReadState>))]
internal partial class LocalReadStateJsonContext : JsonSerializerContext;

/** 本进程就是 harness: 会话目录与动作都在本地库上。 */
public sealed class LocalTuiSessions(ISessionPersistence? persistence, AgentRegistry registry, Context ctx, HarnessHome? home = null) : ITuiSessions
{
    private readonly string? _statePath = home is null ? null : Path.Combine(home.HostPath, "tui-read-states.json");
    private readonly Dictionary<string, LocalReadState> _readStates = LoadStates(home);
    private readonly Lock _stateGate = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private Action? _changed;
    private Action? _summariesChanged;

    /** 本地进程自己跑着这些子代理: 第一次有人订阅时挂上运行时的全局"树变了"通知(登记随组合释放)。 */
    private Func<bool>? _treeChanges;

    public event Action? SummariesChanged
    {
        add => _summariesChanged += value;
        remove => _summariesChanged -= value;
    }

    public event Action? SubagentsChanged
    {
        add
        {
            _treeChanges ??= ctx.On<SubagentTreeChangedNotification>(
                _ => _changed?.Invoke(), new EventOptions { Global = true });
            _changed += value;
        }
        remove => _changed -= value;
    }

    public Task<IReadOnlyList<MentionSessionInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var result = new List<MentionSessionInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var snapshot in persistence?.List() ?? [])
        {
            // 子代理会话不出现在会话选择浮层里(与 GUI 侧栏一致); 没写过任何事件的空会话同样不算历史。
            if (snapshot.Header.IsSubagent || snapshot.EventCount == 0)
                continue;
            var info = MentionSessionInfo.FromSnapshot(snapshot);
            if (seen.Add(info.Id))
                result.Add(info);
        }
        foreach (var agent in registry.List())
        {
            if (agent.Session.Header.IsSubagent)
                continue;
            var info = new MentionSessionInfo(agent.Id.ToString(), agent.Session.Header.Title, null, agent.Session.Header.CreatedAt);
            if (seen.Add(info.Id))
                result.Add(info);
        }
        return Task.FromResult<IReadOnlyList<MentionSessionInfo>>(result);
    }

    public Task<IReadOnlyList<RemoteSessionSummary>> ListSummariesAsync(CancellationToken cancellationToken)
        => Task.Run<IReadOnlyList<RemoteSessionSummary>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var byId = new Dictionary<string, RemoteSessionSummary>(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in persistence?.List() ?? [])
            {
                if (snapshot.Header.IsSubagent || snapshot.EventCount == 0)
                    continue;
                byId[snapshot.Header.Id.Value] = WithLocalState(new RemoteSessionSummary(
                    snapshot.Header.Id.Value, HostSessionKinds.Harness, HostAgentKinds.Dsharp,
                    snapshot.Header.Cwd, snapshot.Header.Title, HostSessionStatuses.Exited,
                    snapshot.Header.CreatedAt, snapshot.Header.CreatedAt, 0, null));
            }
            foreach (var agent in registry.List())
            {
                if (agent.Session.Header.IsSubagent)
                    continue;
                var header = agent.Session.Header;
                var activity = Math.Max(header.CreatedAt, agent.Session.LastResidentEventWhere(IsUserActivity)?.Time ?? header.CreatedAt);
                byId[agent.Id.Value] = WithLocalState(new RemoteSessionSummary(
                    agent.Id.Value, HostSessionKinds.Harness, HostAgentKinds.Dsharp,
                    header.Cwd, header.Title,
                    agent.Status == AgentStatus.Running ? HostSessionStatuses.Running : HostSessionStatuses.Idle,
                    header.CreatedAt, activity, 0, null));
            }
            return [.. byId.Values.OrderByDescending(item => item.LastActivityAt)];
        }, cancellationToken);

    private static bool IsUserActivity(SessionEvent sessionEvent)
        => sessionEvent.Type is SessionEventTypes.UserMessage or SessionEventTypes.TurnStart;

    public Task<RemoteInboxMutationResult?> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("queued message text cannot be empty", nameof(text));
        if (registry.Get(SessionId.Create(sessionId)) is not AgentLoopAgent loop)
            return Task.FromResult<RemoteInboxMutationResult?>(new RemoteInboxMutationResult(false, "unavailable"));
        var updated = loop.Inbox.ReplaceText(MessageId.Create(messageId), text);
        return Task.FromResult<RemoteInboxMutationResult?>(new RemoteInboxMutationResult(updated, updated ? "edited" : "consumed"));
    }

    public Task<RemoteInboxMutationResult?> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken)
    {
        if (registry.Get(SessionId.Create(sessionId)) is not AgentLoopAgent loop)
            return Task.FromResult<RemoteInboxMutationResult?>(new RemoteInboxMutationResult(false, "unavailable"));
        var removed = loop.Inbox.Remove(MessageId.Create(messageId));
        return Task.FromResult<RemoteInboxMutationResult?>(new RemoteInboxMutationResult(removed, removed ? "canceled" : "consumed"));
    }

    public Task<RemoteSessionSummary?> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn, bool? manualUnread, CancellationToken cancellationToken)
    {
        RemoteSessionSummary? summary;
        string? snapshotJson = null;
        var changed = false;
        lock (_stateGate)
        {
            var current = _readStates.GetValueOrDefault(sessionId) ?? new LocalReadState(0, false, 0, false, 0);
            var readTurn = acknowledgeThroughTurn is { } through
                ? Math.Max(current.ReadTurn, Math.Min(through, current.CompletedTurn))
                : current.ReadTurn;
            var unread = manualUnread ?? (acknowledgeThroughTurn is not null ? false : current.ManualUnread);
            var next = current with { ReadTurn = readTurn, ManualUnread = unread };
            if (next != current)
            {
                _readStates[sessionId] = next;
                changed = true;
                snapshotJson = SerializeStatesLocked();
            }
            var agent = registry.Get(SessionId.Create(sessionId));
            var header = agent?.Session.Header ?? persistence?.Stat(SessionId.Create(sessionId))?.Header;
            var baseActivity = agent?.Session.LastResidentEventWhere(IsUserActivity)?.Time ?? header?.CreatedAt ?? 0;
            summary = header is null ? null : WithLocalStateLocked(new RemoteSessionSummary(
                header.Id.Value, HostSessionKinds.Harness, HostAgentKinds.Dsharp,
                header.Cwd, header.Title,
                agent is null ? HostSessionStatuses.Exited : (agent.Status == AgentStatus.Running ? HostSessionStatuses.Running : HostSessionStatuses.Idle),
                header.CreatedAt, Math.Max(header.CreatedAt, baseActivity), 0, null));
        }
        if (snapshotJson is not null)
            PersistStates(snapshotJson);
        if (changed)
            _summariesChanged?.Invoke();
        return Task.FromResult(summary);
    }

    public void RecordLocalCompletion(string sessionId, bool failed, bool acknowledgeIfNotManualUnread = false)
    {
        string? snapshotJson;
        lock (_stateGate)
        {
            var current = _readStates.GetValueOrDefault(sessionId) ?? new LocalReadState(0, false, 0, false, 0);
            var completedTurn = current.CompletedTurn + 1;
            var readTurn = acknowledgeIfNotManualUnread && !current.ManualUnread
                ? Math.Max(current.ReadTurn, completedTurn)
                : current.ReadTurn;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var next = new LocalReadState(
                completedTurn,
                failed,
                readTurn,
                current.ManualUnread,
                Math.Max(current.LastActivityAt, now));
            _readStates[sessionId] = next;
            snapshotJson = SerializeStatesLocked();
        }
        if (snapshotJson is not null)
            PersistStates(snapshotJson);
        _summariesChanged?.Invoke();
    }

    private RemoteSessionSummary WithLocalState(RemoteSessionSummary summary)
    {
        lock (_stateGate)
            return WithLocalStateLocked(summary);
    }

    private RemoteSessionSummary WithLocalStateLocked(RemoteSessionSummary summary)
    {
        if (!_readStates.TryGetValue(summary.SessionId, out var state))
            return summary;
        return summary with
        {
            CompletedTurn = state.CompletedTurn,
            LastCompletionFailed = state.LastFailed,
            ReadTurn = state.ReadTurn,
            ManualUnread = state.ManualUnread,
            LastActivityAt = Math.Max(summary.LastActivityAt, state.LastActivityAt),
        };
    }

    private static Dictionary<string, LocalReadState> LoadStates(HarnessHome? home)
    {
        var result = new Dictionary<string, LocalReadState>(StringComparer.Ordinal);
        var statePath = home is null ? null : Path.Combine(home.HostPath, "tui-read-states.json");
        if (statePath is null || !File.Exists(statePath))
            return result;
        try
        {
            var json = File.ReadAllText(statePath);
            var loaded = JsonSerializer.Deserialize(json, LocalReadStateJsonContext.Default.DictionaryStringLocalReadState);
            if (loaded is null)
                return result;
            foreach (var (id, state) in loaded)
                result[id] = state;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return result;
    }

    private string? SerializeStatesLocked()
        => _statePath is null ? null : JsonSerializer.Serialize(_readStates, LocalReadStateJsonContext.Default.DictionaryStringLocalReadState);

    private void PersistStates(string json)
    {
        if (_statePath is null)
            return;
        _saveGate.Wait();
        try
        {
            var directory = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var temp = $"{_statePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, _statePath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            _saveGate.Release();
        }
    }

    public Task DeleteAsync(string sessionId, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        registry.Get(id)?.Cancel(new AgentCancelCause.Disposed());
        registry.Remove(id);
        persistence?.Delete(id);
        string? snapshotJson = null;
        lock (_stateGate)
        {
            if (_readStates.Remove(sessionId))
                snapshotJson = SerializeStatesLocked();
        }
        if (snapshotJson is not null)
            PersistStates(snapshotJson);
        return Task.CompletedTask;
    }

    public Task RenameAsync(string sessionId, string title, CancellationToken cancellationToken)
    {
        var id = SessionId.Create(sessionId);
        persistence?.Rename(id, title);
        registry.Get(id)?.Session.Rename(title);
        return Task.CompletedTask;
    }

    public Task<string> ForkAsync(string sessionId, long seq, CancellationToken cancellationToken, string? cwd = null)
    {
        var store = persistence ?? throw new InvalidOperationException("session persistence is unavailable");
        var agent = registry.Get(SessionId.Create(sessionId))
            ?? throw new InvalidOperationException($"session is not live here: {sessionId}");
        var session = agent.Session;
        var boundary = SessionTimeline.TurnStartOf(session.SnapshotEvents(), seq);
        var forked = SessionFork.Fork(store, session, boundary, SessionFork.ForkTitle(session, seq), cwd ?? session.Header.Cwd);
        return Task.FromResult(forked.Value);
    }

    public Task<IReadOnlyList<SubagentNode>> SubagentsAsync(SessionId rootSessionId, CancellationToken cancellationToken)
    {
        var directory = ctx.Get<ISubagentService>(ISubagentService.ServiceName, false);
        if (directory is null)
            return Task.FromResult<IReadOnlyList<SubagentNode>>([]);
        var entries = directory.ListDescendantsAsync(rootSessionId, signal: cancellationToken).GetAwaiter().GetResult();
        return Task.FromResult<IReadOnlyList<SubagentNode>>([.. entries.OfType<SubagentListEntry.Child>()
            .Select(child => new SubagentNode(child.Id, child.Parent, child.Depth ?? 0, child.Mode, child.Label, child.HasChildren, directory.GetLive(child.Id) is not null, child.CreatedAt))]);
    }

    /** 本进程就有这些会话: 已注册的交已注册的, 没注册的从库里只读打开一份。 */
    public Task<TuiSessionView> OpenSessionAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        if (registry.Get(sessionId) is { } live)
            return Task.FromResult(new TuiSessionView(live.Session, NoopDisposable.Instance));
        if (ctx.Get<SessionStore>(SessionStore.ServiceName, false)?.Get(sessionId) is { } stored)
            return Task.FromResult(new TuiSessionView(stored, NoopDisposable.Instance));
        var store = persistence ?? throw new InvalidOperationException($"subagent session unavailable: {sessionId}");
        using var handle = store.Open(sessionId, SessionAccess.Read);
        var session = Session.FromRestore(sessionId, handle.Read(0, handle.Count), handle.Header, handle.InheritedEventCount);
        return Task.FromResult(new TuiSessionView(session, NoopDisposable.Instance));
    }

    /** 本进程自己就是会话持有者: 窗格自己的增量索引已经是最细的那份, 不必再算一遍整段。 */
    public Task<IReadOnlyList<SessionTimeline.Entry>?> TimelineAsync(string sessionId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SessionTimeline.Entry>?>(null);

    /** 会话与检查点都在本进程: 回退就地做, 由调用方执行。 */
    public Task<string?> RevertAsync(string sessionId, long seq, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);
}

/** 会话在 host 里: 目录与动作全部走 RPC, 本进程不碰库。 */
public sealed class RemoteTuiSessions(IWorkspaceHost host, Context ctx) : ITuiSessions
{
    private readonly Lock _cacheGate = new();
    private readonly Dictionary<string, RemoteSessionSummary> _cache = new(StringComparer.Ordinal);
    private bool _hasSnapshot;
    private Action? _changed;
    private Action? _summariesChanged;

    /** 宿主主动推"子代理树变了"的订阅任务; 由友好的启动点 `Start` 拉起(字段初始化器读不到 _changed)。 */
    private Task? _pushes;
    private Task? _summaryPushes;

    /**
     * 开始跟随宿主推来的"子代理树变了": 子代理跑在宿主里, 本地收不到它的开始/结束 ——
     * 只靠按键或切会话触发刷新的话, 别人开的子代理要很久之后才看得到。
     */
    public void Start() => StartSubagentPushes();

    private void StartSubagentPushes() => _pushes ??= Task.Run(async () =>
    {
        try
        {
            await foreach (var _ in host.SubagentChangesAsync())
                _changed?.Invoke();
        }
        catch (Exception error) when (IsTransientPushFailure(error))
        {
        }
    });

    private void StartSummaryPushes() => _summaryPushes ??= Task.Run(async () =>
    {
        try
        {
            await foreach (var change in host.HostSessionChangesAsync())
            {
                ApplyRemoteSessionChange(change);
                _summariesChanged?.Invoke();
            }
        }
        catch (Exception error) when (IsTransientPushFailure(error))
        {
        }
        finally
        {
            lock (_cacheGate)
                _hasSnapshot = false;
        }
    });

    private void ApplyRemoteSessionChange(RemoteSessionChange change)
    {
        lock (_cacheGate)
        {
            if (change.Snapshot is { } snapshot)
            {
                _cache.Clear();
                foreach (var item in snapshot)
                {
                    if (!item.Header.IsSubagent)
                        _cache[item.SessionId] = item;
                }
                _hasSnapshot = true;
            }
            else if (change.Session is { } session && !session.Header.IsSubagent)
            {
                if (session.Deleted)
                    _cache.Remove(session.SessionId);
                else
                    _cache[session.SessionId] = session;
            }
        }
    }

    private static bool IsTransientPushFailure(Exception error)
        => error is OperationCanceledException or IOException or ObjectDisposedException
            or RemoteRpcException or JsonRpcException or InvalidOperationException;

    public event Action? SummariesChanged
    {
        add
        {
            _summariesChanged += value;
            StartSummaryPushes();
        }
        remove => _summariesChanged -= value;
    }

    public event Action? SubagentsChanged
    {
        add
        {
            _changed += value;
            StartSubagentPushes();
        }
        remove => _changed -= value;
    }

    public async Task<IReadOnlyList<MentionSessionInfo>> ListAsync(CancellationToken cancellationToken)
    {
        var sessions = await host.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        return
        [
            .. sessions
                .Where(session => !session.Header.IsSubagent)
                .Select(session => new MentionSessionInfo(
                    session.SessionId, session.Title, session.Summary, session.CreatedAt)),
        ];
    }

    public async Task<IReadOnlyList<RemoteSessionSummary>> ListSummariesAsync(CancellationToken cancellationToken)
    {
        lock (_cacheGate)
        {
            if (_hasSnapshot)
                return [.. _cache.Values.OrderByDescending(item => item.LastActivityAt)];
        }
        var sessions = await host.ListSessionsAsync(cancellationToken).ConfigureAwait(false);
        lock (_cacheGate)
        {
            _cache.Clear();
            foreach (var session in sessions)
            {
                if (!session.Header.IsSubagent)
                    _cache[session.SessionId] = session;
            }
            _hasSnapshot = true;
            return [.. _cache.Values.OrderByDescending(item => item.LastActivityAt)];
        }
    }

    public async Task<RemoteInboxMutationResult?> EditQueuedMessageAsync(string sessionId, string messageId, string text, CancellationToken cancellationToken)
        => await host.SessionEditing.EditQueuedMessageAsync(sessionId, messageId, text, cancellationToken).ConfigureAwait(false);

    public async Task<RemoteInboxMutationResult?> CancelQueuedMessageAsync(string sessionId, string messageId, CancellationToken cancellationToken)
        => await host.SessionEditing.CancelQueuedMessageAsync(sessionId, messageId, cancellationToken).ConfigureAwait(false);

    public async Task<RemoteSessionSummary?> SetSessionReadStateAsync(string sessionId, int? acknowledgeThroughTurn, bool? manualUnread, CancellationToken cancellationToken)
    {
        var updated = await host.SessionEditing.SetSessionReadStateAsync(sessionId, acknowledgeThroughTurn, manualUnread, cancellationToken).ConfigureAwait(false);
        if (updated is not null && !updated.Header.IsSubagent)
        {
            lock (_cacheGate)
                _cache[updated.SessionId] = updated;
        }
        return updated;
    }

    public void RecordLocalCompletion(string sessionId, bool failed, bool acknowledgeIfNotManualUnread = false)
    {
    }

    public Task DeleteAsync(string sessionId, CancellationToken cancellationToken)
        => host.SessionEditing.DeleteSessionAsync(sessionId, cancellationToken);

    public Task RenameAsync(string sessionId, string title, CancellationToken cancellationToken)
        => host.SessionEditing.RenameSessionAsync(sessionId, title, cancellationToken);

    /** 分叉在宿主侧执行(`/timestamp fork` 认的是真正持有会话的那个进程); 结果里带回新会话 id。 */
    public async Task<string> ForkAsync(string sessionId, long seq, CancellationToken cancellationToken, string? cwd = null)
    {
        var result = await host.SessionEditing
            .ExecuteSessionCommandAsync(sessionId, $"/timestamp fork #{seq}", cancellationToken)
            .ConfigureAwait(false);
        if (!result.Known || result.Success != true)
            throw new InvalidOperationException(result.Text ?? "the host refused to fork this session");
        return ForkedId(result.Text ?? "")
            ?? throw new InvalidOperationException($"the host did not report the forked session: {result.Text}");
    }

    /** 宿主回答形如 `forked -> <会话 id>: ...`; 与 GUI 取同一个标记。 */
    private static string? ForkedId(string output)
    {
        const string marker = "forked -> ";
        var start = output.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return null;
        var rest = output[(start + marker.Length)..];
        var end = rest.IndexOfAny([':', ' ', '\n']);
        var id = end < 0 ? rest : rest[..end];
        return id.Length > 0 ? id : null;
    }

    public async Task<IReadOnlyList<SubagentNode>> SubagentsAsync(SessionId rootSessionId, CancellationToken cancellationToken)
    {
        var entries = await host.SessionEditing.ListSubagentsAsync(rootSessionId.Value, cancellationToken).ConfigureAwait(false);
        return
        [
            .. entries.Select(entry => new SubagentNode(
                SessionId.Create(entry.SessionId),
                entry.Parent is { Length: > 0 } parent ? SessionId.Create(parent) : null,
                entry.Depth, entry.Mode, entry.Label, entry.HasChildren, entry.IsLive, entry.CreatedAt)),
        ];
    }

    /** 子代理会话同样在宿主里: 建一条只读投影(快照 + 实时订阅), 窗格照常按事件渲染。 */
    public async Task<TuiSessionView> OpenSessionAsync(SessionId sessionId, CancellationToken cancellationToken)
    {
        var view = await RemoteSessionView.OpenAsync(ctx, host, sessionId.Value, cancellationToken).ConfigureAwait(false);
        return new TuiSessionView(view.Session, view);
    }

    /**
     * 时间线问宿主要一次: 它手里有整份日志, 算一遍就是全部用户消息; 客户端自己按页扫要几百个来回。
     * 只带预览(与 GUI 的时间轴同一份载荷); 回退/分叉要回填的全文由调用方按 seq 取回本地投影。
     */
    public async Task<IReadOnlyList<SessionTimeline.Entry>?> TimelineAsync(string sessionId, CancellationToken cancellationToken)
    {
        var entries = await host.SessionEditing.SessionTimelineAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return [.. entries.Select(entry => new SessionTimeline.Entry(entry.Seq, entry.Time, entry.Preview))];
    }

    /**
     * 回退交给宿主执行: 检查点恢复与"只追加一条回退事件"都在持有会话的那一侧做,
     * 客户端在自己的投影上截断只会得到一份宿主不认的日志。宿主回的话直接当作结果给用户看。
     */
    public async Task<string?> RevertAsync(string sessionId, long seq, CancellationToken cancellationToken)
    {
        var result = await host.SessionEditing
            .ExecuteSessionCommandAsync(sessionId, $"/timestamp revert #{seq}", cancellationToken)
            .ConfigureAwait(false);
        return result.Text ?? (result.Success == true ? "reverted" : "the host refused to revert this session");
    }
}





/** 不需要释放的视图(会话本身由别处持有)。 */
public sealed class NoopDisposable : IDisposable
{
    public static readonly NoopDisposable Instance = new();
    public void Dispose()
    {
    }
}
