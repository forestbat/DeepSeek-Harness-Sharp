using System.Text.Json;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Client;

namespace Dsh.Tests;

/** 加载期等待与语言族开关: 进度等待不靠轮询, 外部分析器的堆栈不会塞进 metadata.missing。 */
public sealed class LspLoadAndLanguageContractTests
{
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
        using var surface = LspTestSurface.ForPlugin();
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
