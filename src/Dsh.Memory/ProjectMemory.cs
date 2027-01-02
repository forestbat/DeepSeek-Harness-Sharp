using System.Text;
using System.Text.Json;
using Dsh.Llm;
using Dsh.Core;
using Dsh.Agent;
using Dsh.Safety;

namespace Dsh.Memory;

public sealed record MemoryOpResult(string Action, string Key, string Section, bool Replaced);

public sealed record SessionDigest(SessionId Id, string Topic, string Summary, DateTimeOffset? UpdatedAt);

public sealed record MemoryAuditEntry(string At, string Action, string Key, string Section, string? Text, string Source);

public sealed record MemoryForgetRequest(IReadOnlyList<string>? Keys, string? Query, string? Section, bool DryRun);

public sealed record MemoryForgetResult(string Action, IReadOnlyList<string> Keys, IReadOnlyList<string> Sections, int Count, bool DryRun);

public sealed record MemoryMatch(string Key, string Section, string Text, DateTimeOffset? UpdatedAt);

/** 捕获批量操作:upsert 写一条记录(同节同 key 就地替换),remove 按 key 删除。 */
public sealed record MemoryOp(string Op, string? Section, string? Key, string? Text);

public sealed record MemorySectionSummary(string Section, int Count, IReadOnlyList<MemoryMatch> Recent);

public sealed record MemoryCatalog(int TotalRecords, IReadOnlyList<MemorySectionSummary> Sections, IReadOnlyList<SessionDigest> Digests);

/**
 * 项目记忆的记录级视图:在 IMemoryStore 的整段文本之上提供 remember/correct/forget、注入索引、会话摘要与审计。
 * 本类的每个 await 都必须 ConfigureAwait(false): 注入索引会被同步的 prompt 提供者以 GetAwaiter().GetResult()
 * 在 UI 线程上阻塞调用, 续体一旦回到那个被阻塞的 dispatcher, 提示词组装就永久卡死(表现为会话发不出消息)。
 */
public sealed class ProjectMemory
{
    public const string FactsSection = "Facts";
    public const string CorrectionsSection = "Corrections";
    public const string SidecarDirName = ".dsh-memory";

    /** 注入索引与目录的节次序:纠正先于决策,环境/命令先于普通事实(命令与约束是当下最可执行的记忆)。 */
    private static readonly MemoryKind[] KindPriority =
    [
        MemoryKind.Correction,
        MemoryKind.Decision,
        MemoryKind.Constraint,
        MemoryKind.Environment,
        MemoryKind.Fact,
    ];

    private readonly IMemoryStore _store;
    private readonly string _sidecarDir;
    private readonly MemoryLimits _limits;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool? _enabled;
    private string? _cachedText;
    private MemoryDocument? _cachedDoc;

    public ProjectMemory(IMemoryStore store, string sidecarDir, MemoryLimits? limits = null)
    {
        _store = store;
        _sidecarDir = sidecarDir;
        _limits = limits ?? MemoryLimits.Default;
    }

    public string Description => _store.Description;

    public IMemoryStore Store => _store;

    /** 本实例生效的阈值面(注入预算、摘要条数、最短查询长度等), 来自插件配置。 */
    public MemoryLimits Limits => _limits;

    public bool IsEnabled => _enabled ??= !File.Exists(DisabledMarker);

    public static string SidecarDirFor(string projectRoot) => Path.Combine(projectRoot, SidecarDirName);

    private string DisabledMarker => Path.Combine(_sidecarDir, "disabled");

    public async Task SetEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (enabled)
        {
            if (File.Exists(DisabledMarker))
                File.Delete(DisabledMarker);
        }
        else
        {
            Directory.CreateDirectory(_sidecarDir);
            await File.WriteAllTextAsync(DisabledMarker, "", cancellationToken).ConfigureAwait(false);
        }
        _enabled = enabled;
    }

    private string SessionsDir => Path.Combine(_sidecarDir, "sessions");

    private string AuditPath => Path.Combine(_sidecarDir, "decisions.jsonl");

    public Task<MemoryOpResult> RememberAsync(string key, string text, string? section, string source, CancellationToken cancellationToken = default, ToolRunContext? run = null)
        => UpsertAsync("remember", key, text, string.IsNullOrWhiteSpace(section) ? FactsSection : section.Trim(), source, cancellationToken, run);

    public Task<MemoryOpResult> CorrectAsync(string key, string text, string source, CancellationToken cancellationToken = default, ToolRunContext? run = null)
        => UpsertAsync("correct", key, text, CorrectionsSection, source, cancellationToken, run);

    public async Task<MemoryOpResult> ForgetAsync(string key, string source, CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("memory forget requires a non-empty key");
        var result = await ForgetAsync(new MemoryForgetRequest([key.Trim()], null, null, false), source, cancellationToken, run).ConfigureAwait(false);
        return new MemoryOpResult("forget", key.Trim(), result.Sections.Count > 0 ? result.Sections[0] : "", true);
    }

    /** 批量/条件删除:按 keys 精确匹配 key,或按 query 在正文中做大小写不敏感子串匹配;`section` 为可选节过滤;`dryRun` 只返回命中不落盘。 */
    public async Task<MemoryForgetResult> ForgetAsync(MemoryForgetRequest request, string source, CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        var keys = NormalizeKeys(request.Keys);
        var query = string.IsNullOrWhiteSpace(request.Query) ? null : request.Query.Trim();
        if (keys.Count == 0 && query is null)
            throw new InvalidOperationException("memory forget requires keys or a query");
        if (query is not null && query.Length < _limits.MinQueryLength)
            throw new InvalidOperationException($"memory forget query must be at least {_limits.MinQueryLength} characters");
        var section = string.IsNullOrWhiteSpace(request.Section) ? null : request.Section.Trim();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(cancellationToken, run).ConfigureAwait(false);
            InvalidateCache();
            var removed = doc.RemoveWhere(section, record => Matches(record, keys, query));
            if (removed.Count == 0 && !request.DryRun)
                throw new InvalidOperationException(DescribeMiss(keys, query, section));
            if (!request.DryRun && removed.Count > 0)
            {
                await SaveAsync(doc, cancellationToken, run).ConfigureAwait(false);
                foreach (var (removedSection, record) in removed)
                    await AuditAsync(new MemoryAuditEntry(Now(), "forget", record.Key, removedSection, null, source), cancellationToken, run).ConfigureAwait(false);
            }
            return new MemoryForgetResult(
                "forget",
                [.. removed.Select(entry => entry.Record.Key)],
                [.. removed.Select(entry => entry.Section).Distinct(StringComparer.OrdinalIgnoreCase)],
                removed.Count,
                request.DryRun);
        }
        finally
        {
            _gate.Release();
        }
    }

    /** 朴素检索:query 按空白切词,每个词都要出现在 key 或正文里(不区分大小写);按新到旧返回,不修改文件。 */
    public async Task<IReadOnlyList<MemoryMatch>> FindAsync(
        string query,
        string? section,
        CancellationToken cancellationToken = default,
        ToolRunContext? run = null,
        int? limit = null)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < _limits.MinQueryLength)
            throw new InvalidOperationException($"memory find query must be at least {_limits.MinQueryLength} characters");
        if (limit is < 1)
            throw new InvalidOperationException("memory find limit must be a positive integer");
        var terms = SplitTerms(query);
        var sectionFilter = string.IsNullOrWhiteSpace(section) ? null : section.Trim();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(cancellationToken, run).ConfigureAwait(false);
            var ordered = RecordsOf(doc, sectionFilter)
                .Where(entry => terms.All(term => Contains(entry.Record, term)))
                .OrderByDescending(entry => entry.Record.UpdatedAt ?? DateTimeOffset.MinValue)
                .Select(entry => ToMatch(entry.Section, entry.Record))
                .ToList();
            return limit is { } max ? [.. ordered.Take(max)] : ordered;
        }
        finally
        {
            _gate.Release();
        }
    }

    /** 按 key 精确取记录(不区分大小写),跨节同名全部返回,新到旧。 */
    public async Task<IReadOnlyList<MemoryMatch>> ReadKeyAsync(string key, CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("memory read requires a non-empty key");
        var trimmed = key.Trim();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(cancellationToken, run).ConfigureAwait(false);
            return [.. RecordsOf(doc)
                .Where(entry => string.Equals(entry.Record.Key, trimmed, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(entry => entry.Record.UpdatedAt ?? DateTimeOffset.MinValue)
                .Select(entry => ToMatch(entry.Section, entry.Record))];
        }
        finally
        {
            _gate.Release();
        }
    }

    /** 目录:各节记录数 + 每节最近若干条记录(按新到旧),外加最近的会话摘要。 */
    public async Task<MemoryCatalog> CatalogAsync(int recentPerSection, int recentDigests, CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        if (recentPerSection < 0 || recentDigests < 0)
            throw new InvalidOperationException("memory catalog sizes must not be negative");
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(cancellationToken, run).ConfigureAwait(false);
            var sections = OrderedSections(doc)
                .Select(section =>
                {
                    var records = section.Records.ToList();
                    return new MemorySectionSummary(
                        section.Name,
                        records.Count,
                        [.. records
                            .OrderByDescending(record => record.UpdatedAt ?? DateTimeOffset.MinValue)
                            .Take(recentPerSection)
                            .Select(record => ToMatch(section.Name, record))]);
                })
                .ToList();
            return new MemoryCatalog(
                sections.Sum(summary => summary.Count),
                sections,
                recentDigests > 0 ? RecentDigests(recentDigests) : []);
        }
        finally
        {
            _gate.Release();
        }
    }

    /** 按会话 id 读取单个会话摘要;不存在返回 null。 */
    public SessionDigest? FindDigest(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;
        var path = Path.Combine(SessionsDir, $"{SafeFileName(sessionId.Trim())}.md");
        return File.Exists(path) ? ParseDigest(path) : null;
    }

    private static IEnumerable<(string Section, MemoryRecord Record)> RecordsOf(MemoryDocument doc, string? sectionFilter = null)
    {
        foreach (var current in doc.Sections)
        {
            if (sectionFilter is not null && !string.Equals(current.Name, sectionFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var record in current.Records)
                yield return (current.Name, record);
        }
    }

    private static string[] SplitTerms(string query)
        => query.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static bool Contains(MemoryRecord record, string term)
        => record.Key.Contains(term, StringComparison.OrdinalIgnoreCase)
           || record.Text.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static MemoryMatch ToMatch(string section, MemoryRecord record)
        => new(record.Key, section, record.Text, record.UpdatedAt);

    private static List<string> NormalizeKeys(IReadOnlyList<string>? keys)
        => keys is null
            ? []
            : [.. keys.Where(key => !string.IsNullOrWhiteSpace(key)).Select(key => key.Trim())];

    private static bool Matches(MemoryRecord record, IReadOnlyList<string> keys, string? query)
        => keys.Count > 0
            ? keys.Any(key => string.Equals(key, record.Key, StringComparison.OrdinalIgnoreCase))
            : Contains(record, query!);

    private static string DescribeMiss(IReadOnlyList<string> keys, string? query, string? section)
    {
        var selector = keys.Count > 0 ? $"key \"{string.Join(", ", keys)}\"" : $"query \"{query}\"";
        return section is null
            ? $"no memory record matching {selector}"
            : $"no memory record matching {selector} in section \"{section}\"";
    }

    /** 构建注入索引; `budgetBytes` 缺省取配置的 IndexBudgetBytes。 */
    public async Task<string> BuildIndexAsync(int? budgetBytes = null, CancellationToken cancellationToken = default)
    {
        MemoryDocument doc;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            doc = await LoadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        var digests = RecentDigests(_limits.RecentDigests);
        if (doc.Sections.All(section => !section.Records.Any()) && digests.Count == 0)
            return $"Project memory ({Description}) is empty; record project knowledge with memory_save when you learn it.";
        var groups = IndexGroups(doc, digests);
        return RenderIndex($"Project memory ({Description}):", groups, budgetBytes ?? _limits.IndexBudgetBytes);
    }

    public async Task<string> ShowAsync(CancellationToken cancellationToken = default)
    {
        string? text;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            text = await ReadStoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        var builder = new StringBuilder();
        builder.Append("# ").AppendLine(Description);
        builder.AppendLine(string.IsNullOrWhiteSpace(text) ? "(empty)" : text.TrimEnd());
        var digests = RecentDigests(_limits.ShowDigestsLimit);
        if (digests.Count > 0)
        {
            builder.AppendLine().AppendLine("## Session digests");
            foreach (var digest in digests)
                builder.AppendLine($"- {digest.Id.Value}: [{digest.Topic}] {digest.Summary} ({digest.UpdatedAt:yyyy-MM-dd})");
        }
        return builder.ToString();
    }

    public async Task WriteDigestAsync(SessionId id, string topic, string summary, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var doc = new MemoryDocument();
        doc.Preamble.Add($"# Session {id.Value}");
        doc.Upsert("Digest", new MemoryRecord("topic", topic, now));
        doc.Upsert("Digest", new MemoryRecord("summary", summary, now));
        Directory.CreateDirectory(SessionsDir);
        var path = DigestPath(id);
        var temporary = $"{path}.tmp";
        await File.WriteAllTextAsync(temporary, doc.Render(), cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    public IReadOnlyList<SessionDigest> RecentDigests(int max)
    {
        if (!Directory.Exists(SessionsDir))
            return [];
        return Directory.EnumerateFiles(SessionsDir, "*.md")
            .Select(path => (Path: path, WrittenAt: File.GetLastWriteTimeUtc(path)))
            .OrderByDescending(entry => entry.WrittenAt)
            .Take(max)
            .Select(entry => ParseDigest(entry.Path))
            .OfType<SessionDigest>()
            .ToList();
    }

    private async Task<MemoryOpResult> UpsertAsync(string action, string key, string text, string section, string source, CancellationToken cancellationToken, ToolRunContext? run)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"memory {action} requires a non-empty key");
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"memory {action} requires non-empty text");
        var trimmedKey = key.Trim();
        if (trimmedKey.Contains("::"))
            throw new InvalidOperationException("memory key must not contain \"::\"");
        var record = new MemoryRecord(trimmedKey, FirstLine(text), DateTimeOffset.UtcNow);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(cancellationToken, run).ConfigureAwait(false);
            InvalidateCache();
            var replaced = doc.Upsert(section, record);
            await SaveAsync(doc, cancellationToken, run).ConfigureAwait(false);
            await AuditAsync(new MemoryAuditEntry(Now(), action, record.Key, section, record.Text, source), cancellationToken, run).ConfigureAwait(false);
            return new MemoryOpResult(action, record.Key, section, replaced);
        }
        finally
        {
            _gate.Release();
        }
    }

    /** 批量应用捕获操作: 一次读、一次写; 非法或匹配不到的操作跳过, 返回实际生效的操作数。 */
    public async Task<int> ApplyAsync(IReadOnlyList<MemoryOp> ops, string source, CancellationToken cancellationToken = default, ToolRunContext? run = null)
    {
        if (ops.Count == 0)
            return 0;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var doc = await LoadAsync(cancellationToken, run).ConfigureAwait(false);
            InvalidateCache();
            var audits = new List<MemoryAuditEntry>();
            var applied = 0;
            foreach (var op in ops)
            {
                switch (op)
                {
                    case { Op: "upsert", Key: { } key, Text: { } text } when IsValidKey(key) && !string.IsNullOrWhiteSpace(text):
                        var section = string.IsNullOrWhiteSpace(op.Section) ? FactsSection : op.Section.Trim();
                        var record = new MemoryRecord(key.Trim(), FirstLine(text), DateTimeOffset.UtcNow);
                        doc.Upsert(section, record);
                        audits.Add(new MemoryAuditEntry(Now(), "remember", record.Key, section, record.Text, source));
                        applied++;
                        break;
                    case { Op: "remove", Key: { } key } when IsValidKey(key):
                        var removed = doc.RemoveWhere(null, candidate => string.Equals(candidate.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));
                        if (removed.Count == 0)
                            break;
                        audits.AddRange(removed.Select(entry => new MemoryAuditEntry(Now(), "forget", entry.Record.Key, entry.Section, null, source)));
                        applied++;
                        break;
                }
            }
            if (applied == 0)
                return 0;
            await SaveAsync(doc, cancellationToken, run).ConfigureAwait(false);
            await AuditManyAsync(audits, cancellationToken, run).ConfigureAwait(false);
            return applied;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsValidKey(string? key)
        => !string.IsNullOrWhiteSpace(key) && !key.Trim().Contains("::", StringComparison.Ordinal);

    private async Task<string?> ReadStoreAsync(CancellationToken cancellationToken, ToolRunContext? run = null)
    {
        using var fused = FusedSignal.Fuse(run?.Signal ?? default, cancellationToken);
        fused.Token.ThrowIfCancellationRequested();
        return await _store.GetAsync(fused.Token, run).ConfigureAwait(false);
    }

    /** 解析结果按存储文本缓存: 注入索引每一步都会重建, 文本没变就不该再解析 1.9MB 的文件。 */
    private async Task<MemoryDocument> LoadAsync(CancellationToken cancellationToken, ToolRunContext? run = null)
    {
        var text = await ReadStoreAsync(cancellationToken, run).ConfigureAwait(false);
        if (_cachedDoc is not null && string.Equals(_cachedText, text, StringComparison.Ordinal))
            return _cachedDoc;
        var doc = MemoryDocument.Parse(text);
        _cachedText = text;
        _cachedDoc = doc;
        return doc;
    }

    /** 改文档之前先把缓存摘掉: 写失败时下一次读会重新解析磁盘上的旧文本, 不会拿到改到一半的文档。 */
    private void InvalidateCache()
    {
        _cachedText = null;
        _cachedDoc = null;
    }

    private async Task SaveAsync(MemoryDocument doc, CancellationToken cancellationToken, ToolRunContext? run = null)
    {
        using var fused = FusedSignal.Fuse(run?.Signal ?? default, cancellationToken);
        fused.Token.ThrowIfCancellationRequested();
        var text = doc.Render();
        await _store.SetAsync(text, fused.Token, run).ConfigureAwait(false);
        _cachedText = text;
        _cachedDoc = doc;
    }

    private Task AuditAsync(MemoryAuditEntry entry, CancellationToken cancellationToken, ToolRunContext? run = null)
        => AuditManyAsync([entry], cancellationToken, run);

    private async Task AuditManyAsync(IReadOnlyList<MemoryAuditEntry> entries, CancellationToken cancellationToken, ToolRunContext? run = null)
    {
        if (entries.Count == 0)
            return;
        var builder = new StringBuilder();
        foreach (var entry in entries)
            builder.Append(JsonSerializer.Serialize(entry, DshMemoryJsonContext.Default.MemoryAuditEntry)).Append('\n');
        var text = builder.ToString();
        if (run is not null)
        {
            await SettingsMutation.WriteTextAsync(AuditPath, null, text, run,
                FileMode.Append, cancellationToken).ConfigureAwait(false);
            return;
        }
        Directory.CreateDirectory(_sidecarDir);
        await File.AppendAllTextAsync(AuditPath, text, cancellationToken).ConfigureAwait(false);
    }

    private SessionDigest? ParseDigest(string path)
    {
        var doc = MemoryDocument.Parse(File.ReadAllText(path));
        var records = doc.FindSection("Digest")?.Records.ToList();
        var topic = records?.FirstOrDefault(record => record.Key == "topic");
        var summary = records?.FirstOrDefault(record => record.Key == "summary");
        if (topic is null || summary is null)
            return null;
        var id = Path.GetFileNameWithoutExtension(path);
        return new SessionDigest(SessionId.Create(id), topic.Text, summary.Text, summary.UpdatedAt ?? topic.UpdatedAt);
    }

    private string DigestPath(SessionId id) => Path.Combine(SessionsDir, $"{SafeFileName(id.Value)}.md");

    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string([.. value.Select(c => invalid.Contains(c) ? '_' : c)]);
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var newline = trimmed.IndexOf('\n');
        return (newline < 0 ? trimmed : trimmed[..newline]).TrimEnd('\r');
    }

    private static string Now() => DateTimeOffset.UtcNow.ToString(MemoryRecord.TimestampFormat, System.Globalization.CultureInfo.InvariantCulture);

    private static IEnumerable<MemoryDocument.Section> OrderedSections(MemoryDocument doc)
        => doc.Sections
            .Where(section => section.Records.Any())
            .OrderBy(section =>
            {
                var kind = MemoryDocument.KindOf(section.Name);
                var priority = Array.IndexOf(KindPriority, kind);
                return priority < 0 ? KindPriority.Length : priority;
            });

    /** 索引分组: 行内容按需渲染, 只有真正进预算的记录才会被拼成字符串。 */
    private sealed record IndexGroup(string Heading, int Count, Func<int, string> Line);

    /** 按节优先级排, 节内新到旧; 最近会话摘要作为最后一组一起参与轮转。 */
    private static IReadOnlyList<IndexGroup> IndexGroups(MemoryDocument doc, IReadOnlyList<SessionDigest> digests)
    {
        var groups = new List<IndexGroup>();
        foreach (var section in OrderedSections(doc))
        {
            var records = section.Records
                .OrderByDescending(record => record.UpdatedAt ?? DateTimeOffset.MinValue)
                .ToList();
            groups.Add(new IndexGroup($"## {section.Name} ({records.Count})", records.Count, index => records[index].Render()));
        }
        if (digests.Count > 0)
            groups.Add(new IndexGroup(
                "## Session digests",
                digests.Count,
                index => $"- [{digests[index].Topic}] {digests[index].Summary} ({digests[index].UpdatedAt:yyyy-MM-dd})"));
        return groups;
    }

    /**
     * 按节优先级轮转取各组的下一条记录, 直到预算用尽: 不给任何节固定配额, 也不让一个节独占预算。
     * 放不下的行跳过并换下一组; 整轮都放不下时把剩余预算用于截断下一条记录, 末尾留一行"还剩多少条 + 用 memory_read"。
     */
    private static string RenderIndex(string header, IReadOnlyList<IndexGroup> groups, int budgetBytes)
    {
        var totalRecords = groups.Sum(group => group.Count);
        var footerReserve = Encoding.UTF8.GetByteCount(TruncatedFooter(totalRecords)) + 1;
        var reserveFooter = budgetBytes > footerReserve;
        var bodyBudget = reserveFooter ? budgetBytes - footerReserve : budgetBytes;
        var headerCost = Encoding.UTF8.GetByteCount(header) + 1;
        if (headerCost > bodyBudget)
            return bodyBudget > 0 ? TruncateToBytes(header, bodyBudget) : "";
        var builder = new StringBuilder();
        var used = 0;
        var cursors = new int[groups.Count];
        var headingsShown = new bool[groups.Count];
        var emitted = 0;
        void Append(string line)
        {
            builder.Append(line).Append('\n');
            used += Encoding.UTF8.GetByteCount(line) + 1;
        }
        int HeadingCost(int index)
            => headingsShown[index] ? 0 : Encoding.UTF8.GetByteCount(groups[index].Heading) + 2;
        void AppendHeading(int index)
        {
            if (headingsShown[index])
                return;
            headingsShown[index] = true;
            Append("");
            Append(groups[index].Heading);
        }
        Append(header);
        while (true)
        {
            var progressed = false;
            for (var index = 0; index < groups.Count; index++)
            {
                if (cursors[index] >= groups[index].Count)
                    continue;
                var line = groups[index].Line(cursors[index]);
                if (used + HeadingCost(index) + Encoding.UTF8.GetByteCount(line) + 1 > bodyBudget)
                    continue;
                AppendHeading(index);
                Append(line);
                cursors[index]++;
                emitted++;
                progressed = true;
            }
            if (!progressed)
                break;
        }
        var remaining = totalRecords - emitted;
        if (remaining > 0)
        {
            for (var index = 0; index < groups.Count; index++)
            {
                if (cursors[index] >= groups[index].Count)
                    continue;
                var available = bodyBudget - used - HeadingCost(index) - 1;
                if (available <= 0)
                    break;
                var cut = TruncateToBytes(groups[index].Line(cursors[index]), available);
                if (cut.Length == 0)
                    break;
                AppendHeading(index);
                Append(cut);
                emitted++;
                remaining = totalRecords - emitted;
                break;
            }
            if (remaining > 0 && reserveFooter)
                Append(TruncatedFooter(remaining));
        }
        return builder.ToString().TrimEnd();
    }

    private static string TruncatedFooter(int remaining)
        => $"… (truncated; {remaining} more record(s); use memory_read to search or read them)";

    /** 把一行截到不超过 maxBytes 个 UTF-8 字节, 末尾补省略号; 预算连省略号都放不下时返回空串。 */
    internal static string TruncateToBytes(string line, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(line) <= maxBytes)
            return line;
        const string mark = "…";
        var budget = maxBytes - Encoding.UTF8.GetByteCount(mark);
        if (budget <= 0)
            return "";
        var builder = new StringBuilder();
        var used = 0;
        foreach (var rune in line.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > budget)
                break;
            builder.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        return builder.Append(mark).ToString();
    }
}
