using System.Text.Json.Nodes;
using Dsh.Lsp.Client;
using Dsh.Lsp.Tools;

namespace Dsh.Tests;

/**
 * Rust 夹具: 一个 crate 工作区加一份工具面, 类级共享。
 *
 * 这里真的起一个 rust-analyzer 并走完整的 LSP 会话: 同一会话跑多次请求,
 * 每次都重开会把服务器反复杀掉, 它永远装不完 crate 图。
 */
public sealed class LspRustFixture : IDisposable
{
    /** 一份最小的 crate: 一个结构体、一个方法、一个函数与一次宏调用。 */
    public const string Crate = """
        struct Point {
            x: i32,
            y: i32,
        }

        impl Point {
            fn move_by(&self, dx: i32, dy: i32) -> Point {
                let next = Point { x: self.x + dx, y: self.y + dy };
                if dx > 0 {
                    return Point { x: next.x + 1, y: next.y };
                }
                next
            }
        }

        fn classify(n: i32) -> &'static str {
            if n < 0 {
                "negative"
            } else {
                "non-negative"
            }
        }

        macro_rules! twice {
            ($value:expr) => {
                $value * 2
            };
        }

        fn main() {
            let p = Point { x: 1, y: 2 };
            let moved = p.move_by(3, 4);
            println!("{} {} {}", moved.x, classify(1), twice!(21));
        }
        """;

    private const string Manifest = """
        [package]
        name = "rust_fixture"
        version = "0.1.0"
        edition = "2021"
        """;

    /** rust-analyzer 装完 crate 图之前只回空数组: 首轮等待按分钟计, 轮询取同一量级的粗粒度。 */
    private static readonly TimeSpan LoadBudget = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    private readonly LspTestSurface _surface;
    private readonly TestLspWorkspace _workspace;

    public LspRustFixture()
    {
        _workspace = TestLspWorkspace.Create("lsp-rust", "src/main.rs", Crate, ("Cargo.toml", Manifest));
        _surface = LspTestSurface.ForPlugin();
    }

    public LspTestSurface Surface => _surface;

    public string Root => _workspace.Root;

    /** crate 主源码的文档对象: 锚点定位走它。 */
    public LspDocument Document() => _workspace.Document("rust");

    /** 等结果里的字段有值。 */
    public Task<JsonNode> WaitForAsync(string tool, int line, int character, string field)
        => WaitForAsync(tool, line, character, last => last[field] is not null);

    /** 等结果里的数组不为空: 服务器加载 crate 之前会先回空数组。 */
    public Task<JsonNode> WaitForItemsAsync(string tool, int line, int character, string field)
        => WaitForAsync(tool, line, character, last => last[field] is JsonArray items && items.Count > 0);

    private async Task<JsonNode> WaitForAsync(
        string tool,
        int line,
        int character,
        Func<JsonNode, bool> ready)
    {
        var deadline = DateTime.UtcNow.Add(LoadBudget);
        JsonNode last;
        do
        {
            last = await RunAsync(tool, line, character);
            if (ready(last))
                return last;
            await Task.Delay(PollInterval, TestContext.Current.CancellationToken);
        }
        while (DateTime.UtcNow < deadline);

        return last;
    }

    private async Task<JsonNode> RunAsync(string tool, int line, int character)
    {
        var result = await _surface.CallAsync(tool, new { path = "src/main.rs", root = _workspace.Root, line, character });
        Assert.NotNull(result);
        return result;
    }

    public void Dispose()
    {
        _surface.Dispose();
        _workspace.Dispose();
    }
}
