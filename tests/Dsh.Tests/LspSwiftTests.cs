using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Swift;
using Dsh.Runtime;

namespace Dsh.Tests;

/** Swift adapter: 先用手写 dump 守住解析与语义形状, 再用真实 swiftc 跑一遍跨文件解析。 */
public sealed class LspSwiftTests
{
    private const string Dump = """
        (source_file "C:\work\Sample.swift"
          (struct_decl range=[C:\work\Sample.swift:1:1 - line:1:60] "Point" interface_type="Point.Type" access=internal
            (pattern_binding_decl range=[C:\work\Sample.swift:1:16 - line:1:23]
              (pattern_entry
                (pattern_typed type="Int"
                  (pattern_named type="Int" "x"))))
            (var_decl range=[C:\work\Sample.swift:1:20 - line:1:20] "x" interface_type="Int" access=internal
              (accessor_decl implicit range=[C:\work\Sample.swift:1:20 - line:1:20] <anonymous @ 0x1> interface_type="(Point) -> () -> Int" access=internal get for="x"
                (parameter "self" interface_type="Point")
                (parameter_list)
                (brace_stmt implicit range=[C:\work\Sample.swift:1:20 - line:1:20]
                  (return_stmt implicit
                    (member_ref_expr implicit type="Int" decl="Sample.(file).Point.x@C:\work\Sample.swift:1:20"
                      (declref_expr implicit type="Point" decl="Sample.(file).Point.<anonymous>.self@C:\work\Sample.swift:1:20"))))))
            (func_decl range=[C:\work\Sample.swift:1:28 - line:1:53] "sum()" interface_type="(Point) -> () -> Int" access=internal
              (parameter "self" interface_type="Point") result="Int"
              (parameter_list range=[C:\work\Sample.swift:1:39 - line:1:40])
              (brace_stmt range=[C:\work\Sample.swift:1:49 - line:1:53]
                (return_stmt implicit range=[C:\work\Sample.swift:1:51 - line:1:51]
                  (member_ref_expr type="Int" location=C:\work\Sample.swift:1:51 range=[C:\work\Sample.swift:1:51 - line:1:51] decl="Sample.(file).Point.x@C:\work\Sample.swift:1:20"
                    (declref_expr implicit type="Point" location=C:\work\Sample.swift:1:51 decl="Sample.(file).Point.sum().self@C:\work\Sample.swift:1:33"))))))
        (var_decl range="C:\work\Sample.swift:3:5-3:19" "total" interface_type="Int" access=internal))
        """;

    [Fact]
    public void Parser_KeepsKindsTypesAndDeclarationTargets()
    {
        var root = SwiftDumpParser.Parse(Dump);

        Assert.NotNull(root);
        Assert.Equal("source_file", root.Kind);
        var point = Assert.Single(root.Children.Where(node => node.Kind == "struct_decl"));
        Assert.Equal("Point", point.Name);
        Assert.Equal("Point.Type", point.InterfaceType);
        Assert.Equal("internal", point.Access);

        Assert.Equal(["x", "sum()"], point.Children.Where(child => child.IsDeclaration).Select(child => child.Name));

        var member = point.Children.Single(child => child.Kind == "var_decl");
        Assert.Equal("Int", member.InterfaceType);
        Assert.Equal(new SwiftPoint(@"C:\work\Sample.swift", 1, 20), member.Start);
        Assert.Equal(new SwiftPoint(@"C:\work\Sample.swift", 1, 20), member.End);

        // 引用目标从 decl 的 @ 之后取; 声明本身没有 decl 属性。
        var reference = SwiftSemantics.Descendants(root).First(node => node.Kind == "member_ref_expr" && !node.IsImplicit);
        Assert.Equal(@"C:\work\Sample.swift:1:20", reference.DeclTarget);
        Assert.Null(point.DeclTarget);
    }

    [Fact]
    public void Locations_ReadBothRangeFormsAndDeclTargets()
    {
        Assert.True(SwiftLocations.TryParse(@"[C:\work\Sample.swift:1:1 - line:1:60]", out var start, out var end));
        Assert.Equal(new SwiftPoint(@"C:\work\Sample.swift", 1, 1), start);
        Assert.Equal(new SwiftPoint(@"C:\work\Sample.swift", 1, 60), end);

        Assert.True(SwiftLocations.TryParse(@"""C:\work\Sample.swift:3:5-3:19""", out var quotedStart, out var quotedEnd));
        Assert.Equal(new SwiftPoint(@"C:\work\Sample.swift", 3, 5), quotedStart);
        Assert.Equal(new SwiftPoint(@"C:\work\Sample.swift", 3, 19), quotedEnd);

        Assert.Equal(
            @"C:\work\Sample.swift:1:33",
            SwiftLocations.Target(@"Sample.(file).Point.sum().self@C:\work\Sample.swift:1:33"));
        Assert.Null(SwiftLocations.Target("Sample.(file).Point"));

        // 路径本身带连字符时不能被当成区间拆开。
        Assert.Equal(
            @"C:\work\my-app\Sample.swift:4:17",
            SwiftLocations.Target(@"Sample.(file).Point.sum()@C:\work\my-app\Sample.swift:4:17"));

        Assert.True(SwiftPoint.Compare(start, new SwiftPoint(@"C:\work\Sample.swift", 1, 30)) <= 0);
        Assert.True(SwiftPoint.Compare(start, new SwiftPoint(@"C:\work\Sample.swift", 2, 1)) < 0);
    }

    [Fact]
    public void Semantics_ResolveTheTypeAndTheEnclosingRecord()
    {
        var root = SwiftDumpParser.Parse(Dump)!;
        var inside = new SwiftPoint(@"C:\work\Sample.swift", 1, 51);

        var typed = SwiftSemantics.Typed(root, inside);
        Assert.NotNull(typed);
        Assert.Equal("Int", typed.AnyType);
        Assert.Equal(TypeExpressionKind.Primitive, SwiftSemantics.Type(typed, false)!.Kind);

        var record = SwiftSemantics.Record(root, inside);
        Assert.NotNull(record);
        Assert.Equal("Point", record.Name);
        var members = SwiftSemantics.Members(record);
        Assert.Equal(["x", "sum()"], members.Select(member => member.Name));
        Assert.Equal(["Property", "Method"], members.Select(member => member.Kind));
    }

    [Fact]
    public async Task Compiler_ResolvesTypesAcrossFilesAndFindsReferences()
    {
        var fixture = new Fixture();
        using (fixture)
        {
            var analyzer = new SwiftAnalyzer(new SwiftOptions());
            if (!analyzer.IsAvailable)
                Assert.Skip($"swiftc is unavailable: {analyzer.Unavailable()}");

            // 引用点: `let n = p.sum()` 里的 `p`, 它的类型定义在另一个文件里。
            var point = PositionOf(fixture.Document.Text, "p.sum");
            var range = new LspRange(point, point);
            var expression = await new SwiftTypeProvider(analyzer)
                .ResolveAsync(fixture.Document, range, TestContext.Current.CancellationToken);
            Assert.NotNull(expression);
            Assert.Equal("Point", expression.Display);
            Assert.Equal(["x", "y", "sum()"], expression.Members?.Select(member => member.Name));

            var declarations = await new SwiftDeclarationProvider(analyzer).ExtractAsync(
                fixture.Document,
                null,
                new SymbolGraph(fixture.Document.Uri, fixture.Document.Version, [], []),
                TestContext.Current.CancellationToken);
            Assert.Contains(declarations, entry => entry.Name == "demo()" && entry.Kind == "func_decl");

            // 引用点: `sum()` 的成员引用, 声明在 Model.swift 里 —— 定义边必须指到那个文件。
            var memberPoint = PositionOf(fixture.Document.Text, "sum()");
            var memberRange = new LspRange(memberPoint, new LspPosition(memberPoint.Line, memberPoint.Character + 5));
            var edges = await new SwiftReferenceProvider(analyzer)
                .ResolveAsync(fixture.Root, fixture.Document, memberRange, TestContext.Current.CancellationToken);
            var definition = Assert.Single(edges.Where(edge => edge.Kind == SymbolEdgeKind.Definition));
            Assert.Equal(LspDocumentUri.FromPath(fixture.ModelPath), definition.Target.Uri);
            Assert.Contains(edges, edge => edge.Kind == SymbolEdgeKind.Reference);
        }
    }

    [Fact]
    public async Task Tools_AreRegisteredOnlyWithACompiler()
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var runtime = new ToolRuntime(ctx);
        using var registration = new Dsh.Lsp.Plugin().Apply(ctx, null);
        var names = runtime.All()
            .Select(tool => tool.Name)
            .Where(name => name.StartsWith("swift_", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        var analyzer = new SwiftAnalyzer(new SwiftOptions());
        if (!analyzer.IsAvailable)
        {
            // 没有 swiftc 就没有编译期语义: 只剩服务器档 profile 那个通用工具, 且报告必须明说没有编译器。
            Assert.Equal(["swift_type_system"], names);
            var fallback = await CapabilitiesAsync(runtime);
            Assert.Equal("server", fallback["semantics"]!["value"]!.GetValue<string>());
            var absent = Assert.Single(fallback["toolchains"]!.AsArray());
            Assert.Equal("swiftc-ast", absent!["role"]!.GetValue<string>());
            Assert.False(absent["available"]!.GetValue<bool>());
            return;
        }

        Assert.Equal(["swift_declarations", "swift_type_members", "swift_types"], names);
        var report = await CapabilitiesAsync(runtime);
        Assert.Equal("compiler", report["semantics"]!["value"]!.GetValue<string>());
        var toolchain = Assert.Single(report["toolchains"]!.AsArray());
        Assert.Equal("swiftc-ast", toolchain!["role"]!.GetValue<string>());
        Assert.True(toolchain["available"]!.GetValue<bool>());
        Assert.False(string.IsNullOrWhiteSpace(toolchain["version"]!.GetValue<string>()));
    }

    private static async Task<JsonNode> CapabilitiesAsync(ToolRuntime runtime)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "swift-fixtures");
        Directory.CreateDirectory(root);
        var args = System.Text.Json.JsonSerializer.Serialize(new { language = "swift", root });
        var result = await runtime.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = "lsp_capabilities",
            Arguments = System.Text.Json.JsonDocument.Parse(args).RootElement,
            Signal = TestContext.Current.CancellationToken,
        });
        var text = string.Concat(result.Content?.OfType<TextBlock>().Select(block => block.Text) ?? []);
        Assert.False(string.IsNullOrWhiteSpace(text), "lsp_capabilities returned no content");
        return JsonNode.Parse(text)!;
    }

    /** 锚点所在行列: 行 0 起始, 列按 UTF-16 计, 与 LSP 一致。 */
    private static LspPosition PositionOf(string text, string anchor)
    {
        var index = text.IndexOf(anchor, StringComparison.Ordinal);
        Assert.True(index >= 0, $"anchor '{anchor}' is missing from the fixture");
        var lineStart = text.LastIndexOf('\n', index) + 1;
        var line = text.AsSpan(0, index).Count('\n');
        return new LspPosition(line, index - lineStart);
    }

    /** 两个文件的模块: Use.swift 引用 Model.swift 里的类型。 */
    private sealed class Fixture : IDisposable
    {
        private readonly string _root;

        public Fixture()
        {
            _root = Path.Combine(AppContext.BaseDirectory, "swift-fixtures", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            ModelPath = Path.Combine(_root, "Model.swift");
            File.WriteAllText(
                ModelPath,
                "public struct Point {\n    public var x: Int\n    public var y: Int\n    public func sum() -> Int { x + y }\n}\n");
            var use = Path.Combine(_root, "Use.swift");
            File.WriteAllText(use, "func demo() {\n    let p = Point(x: 1, y: 2)\n    let n = p.sum()\n}\n");
            Document = LspDocument.Create(LspDocumentUri.FromPath(use), "swift", File.ReadAllText(use));
        }

        public string Root => _root;

        public string ModelPath { get; }

        public LspDocument Document { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
