using System.Text.Json;
using Dsh.Boot;
using Dsh.Lsp;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Catalog;
using Dsh.Lsp.Client;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;
using Dsh.Lsp.Workspace;

namespace Dsh.Tests;

/** 加载期等待与语言族开关: 进度等待不靠轮询, 外部分析器的堆栈不会塞进 metadata.missing。 */
[Collection(LspPluginSurfaceCollection.Name)]
public sealed class LspLoadAndLanguageContractTests(LspPluginSurfaceFixture plugin)
{
    /** 容量上限的键必须在 settings.yaml 模板里可配置, 改值后要经 LspLimits.From 生效。 */
    [Fact]
    public void SettingsTemplate_ExposesLspCapacityLimits()
    {
        var plugins = PluginSettingsSection.ParseDocument(File.ReadAllText(SettingsTemplate.DefaultPath));
        var parameters = plugins["@deepseek-ai/dsh-lsp"].Parameters;
        Assert.True(parameters.ContainsKey("max_live_workspaces"));
        Assert.True(parameters.ContainsKey("max_live_sessions"));

        var defaults = LspLimits.From(parameters);
        Assert.Equal(Convert.ToInt32(parameters["max_live_workspaces"]), defaults.MaxLiveWorkspaces);
        Assert.Equal(Convert.ToInt32(parameters["max_live_sessions"]), defaults.MaxLiveSessions);

        var configured = new Dictionary<string, object?>(parameters, StringComparer.Ordinal)
        {
            ["max_live_workspaces"] = 7L,
            ["max_live_sessions"] = 9,
        };
        var limits = LspLimits.From(configured);
        Assert.Equal(7, limits.MaxLiveWorkspaces);
        Assert.Equal(9, limits.MaxLiveSessions);
    }

    [Fact]
    public void Limits_ReadCapacityFromPluginSettingsAndFallBackWhenInvalid()
    {
        var defaults = LspLimits.From(null);
        Assert.Equal(LspLimits.DefaultMaxLiveWorkspaces, defaults.MaxLiveWorkspaces);
        Assert.Equal(LspLimits.DefaultMaxLiveSessions, defaults.MaxLiveSessions);

        var configured = LspLimits.From(new Dictionary<string, object?>
        {
            ["max_live_workspaces"] = 2,
            ["max_live_sessions"] = 3L,
        });
        Assert.Equal(2, configured.MaxLiveWorkspaces);
        Assert.Equal(3, configured.MaxLiveSessions);

        var invalid = LspLimits.From(new Dictionary<string, object?>
        {
            ["max_live_workspaces"] = 0,
            ["max_live_sessions"] = "many",
        });
        Assert.Equal(LspLimits.DefaultMaxLiveWorkspaces, invalid.MaxLiveWorkspaces);
        Assert.Equal(LspLimits.DefaultMaxLiveSessions, invalid.MaxLiveSessions);
    }

    /** 淘汰只在容量超限时按最久未用触发: 隔很久回来仍命中, 超限时保留最近用过的那一个。 */
    [Fact]
    public void WorkspaceCache_EvictsTheLeastRecentlyUsedOnlyWhenOverCapacity()
    {
        var roots = Enumerable.Range(0, 3)
            .Select(index => TempTree.CreateDirectory($"lsp-workspace-lru-{index}"))
            .ToArray();
        try
        {
            using var session = new LspToolSession(null, new LspLimits(MaxLiveWorkspaces: 2, MaxLiveSessions: 2));
            var first = session.WorkspaceFor(roots[0]);
            var second = session.WorkspaceFor(roots[1]);
            Assert.Same(first, session.WorkspaceFor(roots[0]));
            _ = session.WorkspaceFor(roots[2]);
            Assert.Same(first, session.WorkspaceFor(roots[0]));
            Assert.NotSame(second, session.WorkspaceFor(roots[1]));
        }
        finally
        {
            foreach (var root in roots)
                TempTree.Delete(root);
        }
    }

    /** 只有一个工作区时容量上限不会把它淘汰掉, 哪怕上限配成 1。 */
    [Fact]
    public void WorkspaceCache_KeepsTheOnlyWorkspaceEvenAtCapacityOne()
    {
        var root = TempTree.CreateDirectory("lsp-workspace-single");
        try
        {
            using var session = new LspToolSession(null, new LspLimits(MaxLiveWorkspaces: 1, MaxLiveSessions: 1));
            var only = session.WorkspaceFor(root);
            Assert.Same(only, session.WorkspaceFor(root));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    /** 服务器进程退出后连接已关闭: 下一次请求自动换一份新会话拉起新进程, 单会话也不被容量淘汰掉。 */
    [Fact]
    public async Task Workspace_RelaunchesAClosedSessionAndKeepsTheOnlyLiveOne()
    {
        var root = TempTree.CreateDirectory("lsp-workspace-relaunch");
        try
        {
            var profile = LanguageCatalog.FindByLanguageId("csharp")
                ?? throw new InvalidOperationException("the csharp profile is missing");
            await using var workspace = new LspWorkspace(
                root,
                limits: new LspLimits(MaxLiveWorkspaces: 1, MaxLiveSessions: 1),
                sessionStarter: (_, _) => Task.FromResult(FakeSession(root)));

            var first = await workspace.GetSessionAsync(profile, TestContext.Current.CancellationToken);
            Assert.Same(first, await workspace.GetSessionAsync(profile, TestContext.Current.CancellationToken));

            // 模拟服务器进程被杀: 连接关闭, 缓存里的会话不再是活的。
            await first.DisposeAsync();
            Assert.False(first.IsAlive);

            var second = await workspace.GetSessionAsync(profile, TestContext.Current.CancellationToken);
            Assert.NotSame(first, second);
            Assert.True(second.IsAlive);
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private static LspClientSession FakeSession(string root)
        => new(
            new LspMessageConnection(new MemoryStream(), new MemoryStream(), ownsStreams: true),
            new LspClientOptions(root));

    [Fact]
    public async Task ProgressTracker_WaitsUntilTheLastTokenEnds()
    {
        var tracker = new LspProgressTracker();
        Assert.True(tracker.WaitForIdleAsync(TestContext.Current.CancellationToken).IsCompleted);

        tracker.Apply(JsonSerializer.SerializeToElement(new { token = "1", value = new { kind = "begin", title = "正在加载项目" } }));
        Assert.True(tracker.IsWorking);
        var idle = tracker.WaitForIdleAsync(TestContext.Current.CancellationToken);
        Assert.False(idle.IsCompleted);

        tracker.Apply(JsonSerializer.SerializeToElement(new { token = "1", value = new { kind = "end" } }));
        await idle;

        Assert.False(tracker.IsWorking);
        Assert.Null(tracker.Detail);
    }

    /** 服务器自带就绪状态(serverStatus)与进度标题里的"正在加载 N 个项目"都要进入等待与结构化状态。 */
    [Fact]
    public async Task ProgressTracker_TreatsServerStatusAsReadinessAndParsesPendingProjects()
    {
        var tracker = new LspProgressTracker();
        tracker.Apply(JsonSerializer.SerializeToElement(new { token = "1", value = new { kind = "begin", title = "正在加载 93 个项目..." } }));
        Assert.True(tracker.IsWorking);
        Assert.Equal(93, tracker.PendingProjects);
        tracker.Apply(JsonSerializer.SerializeToElement(new { token = "1", value = new { kind = "end" } }));
        Assert.False(tracker.IsWorking);
        Assert.Null(tracker.PendingProjects);

        tracker.ApplyServerStatus(JsonSerializer.SerializeToElement(new { health = "warning", quiescent = false, message = "Loading 12 projects" }));
        Assert.True(tracker.IsWorking);
        Assert.Equal(12, tracker.PendingProjects);
        var idle = tracker.WaitForIdleAsync(TestContext.Current.CancellationToken);
        Assert.False(idle.IsCompleted);
        tracker.ApplyServerStatus(JsonSerializer.SerializeToElement(new { health = "ok", quiescent = true }));
        await idle;
        Assert.False(tracker.IsWorking);
        Assert.Null(tracker.PendingProjects);
    }

    /** 按语言等待与按文件等待走同一条进度: search 以语言作锚点时也要能等到加载结束。 */
    [Fact]
    public async Task WaitForLanguagePending_WaitsUntilTheServerFinishesLoading()
    {
        var root = TempTree.CreateDirectory("lsp-wait-language");
        try
        {
            var profile = LanguageCatalog.FindByLanguageId("csharp")
                ?? throw new InvalidOperationException("the csharp profile is missing");
            var session = new LspClientSession(
                new LspMessageConnection(new MemoryStream(), new MemoryStream(), ownsStreams: true),
                new LspClientOptions(root));
            await using var workspace = new LspWorkspace(root, sessionStarter: (_, _) => Task.FromResult(session));
            _ = await workspace.GetSessionAsync(profile, TestContext.Current.CancellationToken);
            session.Progress.Apply(JsonSerializer.SerializeToElement(new { token = "1", value = new { kind = "begin", title = "正在加载 3 个项目..." } }));
            Assert.Equal("正在加载 3 个项目...", workspace.PendingWorkFor("csharp"));

            var wait = workspace.WaitForLanguagePendingAsync("csharp", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(wait.IsCompleted);
            session.Progress.Apply(JsonSerializer.SerializeToElement(new { token = "1", value = new { kind = "end" } }));
            await wait;

            Assert.Null(workspace.PendingWorkFor("csharp"));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact]
    public void Diagnostics_AcceptsBatchAndPagingSwitches()
    {
        using var surface = LspTestSurface.ForLanguages();
        var diagnostics = surface.Tool("diagnostics").Parameters;
        var properties = diagnostics["properties"]!.AsObject();
        Assert.True(properties.ContainsKey("paths"));
        Assert.True(properties.ContainsKey("limit"));
        Assert.True(properties.ContainsKey("cursor"));
        var required = diagnostics["required"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray();
        Assert.DoesNotContain("path", required);
    }

    [Fact]
    public void AnalyzerSidecar_CondensesStackTraceIntoTheConclusion()
    {
        const string go = """
            runtime: goroutine stack exceeds 1000000000-byte limit
            fatal error: stack overflow

            runtime stack:
            runtime.throw({0x7ff6b7c6c956?, 0xa2a4fffd08?})
            	C:/Users/k6789/sdk/go1.26.4/src/runtime/panic.go:1229 +0x4d
            goroutine 1 gp=0xf2b0b008000 m=17 [running]:
            """;
        const string script = """
            RangeError: Maximum call stack size exceeded
                at pipelineEmitWithHintWorker (C:\npm\node_modules\typescript\lib\typescript.js:121490:38)
                at emitTypeArguments (C:\npm\node_modules\typescript\lib\typescript.js:124226:5)
            """;

        Assert.Equal(
            "runtime: goroutine stack exceeds 1000000000-byte limit\nfatal error: stack overflow",
            AnalyzerSidecar.Condense(go));
        Assert.Equal("RangeError: Maximum call stack size exceeded", AnalyzerSidecar.Condense(script));
    }

    /** 其他语言族和 C# 一样必须有 depth/detail/wait_ms 开关: 否则成员展开与整文件清单没有可控上限。 */
    [Fact]
    public void LanguageFamilies_ExposeDepthDetailAndWaitSwitches()
    {
        var surface = plugin.Surface;
        var checkedTools = 0;
        foreach (var (tool, property) in new (string Tool, string Property)[]
        {
            ("go_type_members", "depth"),
            ("java_type_members", "depth"),
            ("typescript_type_members", "depth"),
            ("go_project", "detail"),
            ("java_project", "detail"),
            ("typescript_project", "detail"),
            ("rust_types", "wait_ms"),
            ("rust_crates", "wait_ms"),
            ("rust_macro", "wait_ms"),
            ("go_type_members", "limit"),
            ("java_type_members", "limit"),
            ("typescript_type_members", "limit"),
            ("cpp_declarations", "limit"),
            ("swift_declarations", "limit"),
            ("go_type_members", "cursor"),
        })
        {
            if (!surface.Names.Contains(tool))
                continue;
            checkedTools++;
            Assert.True(
                surface.Tool(tool).Parameters["properties"]!.AsObject().ContainsKey(property),
                $"{tool} is missing the {property} parameter");
        }

        if (checkedTools == 0)
            Assert.Skip("no language adapter toolchains are installed");
    }
}
