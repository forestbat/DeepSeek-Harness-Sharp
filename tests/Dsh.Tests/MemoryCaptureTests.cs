using System.Runtime.CompilerServices;
using System.Text;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Memory;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class MemoryCaptureTests
{
    private const string Provider = "test-provider";
    private const string Model = "test-model";

    /** 记忆用例的脚本: 摘要请求(带 TOPIC:)、操作请求(返回 upsert JSON)、其余对话。 */
    private static IReadOnlyList<StreamChunk> CaptureResponse(GenerateOptions options)
    {
        var text = options.Purpose != GeneratePurpose.Memory
            ? "ok"
            : IsDigestRequest(options)
                ? "TOPIC: refactor\nSUMMARY: Restructured the memory layer."
                : """{"operations":[{"op":"upsert","section":"Facts","key":"repo.layout","text":"src holds the preset plugin packages"}]}""";
        return TestLlm.TextAnswer(text);
    }

    /** 摘要请求带 TOPIC: 提示; 其余 memory 请求是操作请求。 */
    private static bool IsDigestRequest(GenerateOptions options)
        => options.Purpose == GeneratePurpose.Memory
            && options.Messages[0].Content[0] is TextBlock prompt
            && prompt.Text.Contains("TOPIC:");

    [Fact]
    public async Task TurnEndCompleted_TriggersDigestAndConsolidation()
    {
        using var fixture = new Fixture(memoryEnabled: true);
        var session = fixture.NewSession("capture-1");

        fixture.AppendTurn(session);
        var digestPath = Path.Combine(fixture.SidecarDir, "sessions", "capture-1.md");
        var auditPath = Path.Combine(fixture.SidecarDir, "decisions.jsonl");
        // 摘要/consolidation/audit 各由异步链路落盘: 断言涉及的每个产物都就绪后再断言, 避免读到半成品。
        await WaitFor(() => File.Exists(fixture.MemoryPath)
            && ReadShared(fixture.MemoryPath).Contains("- repo.layout :: src holds the preset plugin packages (")
            && File.Exists(digestPath)
            && ReadShared(digestPath).Contains("- topic :: refactor")
            && File.Exists(auditPath)
            && ReadShared(auditPath).Contains("\"source\":\"capture\""));

        Assert.Equal(1, fixture.DigestCalls);
        Assert.Equal(1, fixture.OpsCalls);
        var digest = ReadShared(digestPath);
        Assert.Contains("- topic :: refactor", digest);
        var memoryText = ReadShared(fixture.MemoryPath);
        Assert.Contains("- repo.layout :: src holds the preset plugin packages (", memoryText);
        var audit = ReadShared(auditPath);
        Assert.Contains("\"source\":\"capture\"", audit);
    }

    [Fact]
    public async Task TurnEndCompleted_WhenDisabled_SkipsCapture()
    {
        using var fixture = new Fixture(memoryEnabled: false);
        var session = fixture.NewSession("capture-off");

        fixture.AppendTurn(session);
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.Equal(0, fixture.DigestCalls);
        Assert.False(File.Exists(fixture.MemoryPath));
        Assert.False(Directory.Exists(fixture.SidecarDir));
    }

    [Fact]
    public async Task TurnEndCompleted_WithinMinInterval_CapturesOnce()
    {
        using var fixture = new Fixture(memoryEnabled: true);
        var session = fixture.NewSession("capture-rate");

        fixture.AppendTurn(session);
        fixture.AppendTurn(session, turn: 2);
        await WaitFor(() => File.Exists(fixture.MemoryPath)
            && ReadShared(fixture.MemoryPath).Contains("repo.layout"));
        await Task.Delay(500, TestContext.Current.CancellationToken);

        Assert.Equal(1, fixture.DigestCalls);
    }

    /** 读产品正在异步追加写的产物: 必须允许共享写, 否则全量并行跑到这里会撞上"文件被另一个进程占用"而假失败。 */
    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static Task WaitFor(Func<bool> condition)
        => TestWait.ThrowOnTimeoutAsync(condition, TestContext.Current.CancellationToken, TimeSpan.FromSeconds(5),
            "condition was not met within 5 seconds", TimeSpan.FromMilliseconds(50));

    private sealed class Fixture : IDisposable
    {
        private readonly string _root;
        private readonly string _cwd;
        private readonly SessionStore _sessions;
        private readonly MemoryCapture _capture;

        public Fixture(bool memoryEnabled)
        {
            _root = TempTree.CreateDirectory("dsh-capture");
            _cwd = Path.Combine(_root, "project");
            Directory.CreateDirectory(_cwd);
            var home = new HarnessHome(Path.Combine(_root, "home"));
            Directory.CreateDirectory(home.Root);
            // 捕获开关现在挂在插件参数上:plugins."@deepseek-ai/dsh-memory".capture。
            File.WriteAllText(Path.Combine(home.Root, "settings.yaml"), memoryEnabled
                ? "global_default_model: fake/fake\n"
                : """
                  plugins:
                    "@deepseek-ai/dsh-memory":
                      enabled: true
                      capture: false
                  """);
            var ctx = new Context();
            _sessions = new SessionStore(ctx);
            var llm = new LlmRuntime(ctx);
            Adapter = new ScriptedLlmAdapter(Provider, respond: CaptureResponse);
            llm.RegisterAdapter([Provider], Adapter);
            MemoryPath = Path.Combine(_cwd, ".dsh-memory.md");
            SidecarDir = Path.Combine(_cwd, ".dsh-memory");
            var memory = new ProjectMemory(new FileMemoryStore(MemoryPath), SidecarDir);
            _capture = new MemoryCapture(ctx, _ => memory, new HarnessOptions(home, Cwd: _cwd));
        }

        public ScriptedLlmAdapter Adapter { get; }

        /** 摘要请求与操作请求各被叫了几次: 从适配器收到的请求里数。 */
        public int DigestCalls => Adapter.Requests.Count(IsDigestRequest);

        public int OpsCalls => Adapter.Requests.Count(request => request.Purpose == GeneratePurpose.Memory && !IsDigestRequest(request));

        public string MemoryPath { get; }

        public string SidecarDir { get; }

        public Session NewSession(string id)
        {
            var sessionId = SessionId.Create(id);
            var session = _sessions.Create(sessionId, null, new SessionHeader
            {
                Version = SessionHeader.SessionFormatVersion,
                Id = sessionId,
                CreatedAt = 0,
                Cwd = _cwd,
                IsSeeded = false,
            });
            session.Append(new RequestHeaderPayload(new EpochHeader(new LlmCallConfig(Provider, Model)), RequestHeaderReasons.Initial));
            return session;
        }

        public void AppendTurn(Session session, int turn = 1)
        {
            session.Append(new TurnStartPayload(turn));
            session.Append(new UserMessagePayload(MessageFactory.CreateUserText("restructure the memory layer")), new SurfaceOp.Append());
            session.Append(new AssistantMessagePayload(
                turn,
                1,
                MessageFactory.CreateAssistantMessage([new TextBlock("done")], Provider, Model)),
                new SurfaceOp.Append());
            session.Append(new TurnEndPayload(turn, new TurnEndReason.Completed()));
        }

        public void Dispose()
        {
            _capture.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, true);
        }
    }
}
