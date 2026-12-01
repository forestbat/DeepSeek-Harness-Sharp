using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Agent;
using Dsh.Llm;
using Dsh.Lsp.Analysis;
using Dsh.Lsp.Catalog;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.TreeSitter;
using Dsh.Lsp.Workspace;
using Dsh.Runtime;

namespace Dsh.Tests;

public sealed class LspStructuredTests
{
    [Fact]
    public void Catalog_HasThirtyProfilesWithUniqueIds()
    {
        Assert.Equal(30, LanguageCatalog.All.Count);
        Assert.Equal(30, LanguageCatalog.All.Select(profile => profile.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var profile in LanguageCatalog.All)
        {
            Assert.NotEmpty(profile.LanguageIds);
            Assert.NotEmpty(profile.Servers);
            Assert.NotEmpty(profile.Extensions.Concat(profile.FileNames));
        }
    }

    [Fact]
    public void Catalog_ResolvesCommonPaths()
    {
        Assert.Equal("typescript", LanguageCatalog.ResolveByPath("src/app.tsx").Id);
        Assert.Equal("csharp", LanguageCatalog.ResolveByPath("src/Program.cs").Id);
        Assert.Equal("cpp", LanguageCatalog.ResolveByPath("src/main.hpp").Id);
        Assert.Equal("c", LanguageCatalog.ResolveByPath("src/main.h").Id);
        Assert.Equal("markdown", LanguageCatalog.ResolveByPath("README.md").Id);
        Assert.Equal("json", LanguageCatalog.ResolveByPath("settings.jsonc").Id);
        Assert.Equal("ruby", LanguageCatalog.ResolveByPath("Gemfile").Id);
        Assert.Equal("powershell", LanguageCatalog.ResolveByPath("build.ps1").Id);
    }

    [Fact]
    public void TreeSitterCatalog_CoversEveryLanguageProfile()
    {
        Assert.Equal(30, TreeSitterGrammarCatalog.GrammarNames.Count);
        foreach (var profile in LanguageCatalog.All)
            Assert.True(TreeSitterGrammarCatalog.GrammarNames.ContainsKey(profile.Id), profile.Id);
    }

    [Fact]
    public void Document_UsesUtf16PositionsAndIncrementalChanges()
    {
        var document = LspDocument.Create("file:///sample.cs", "csharp", "a\r\nbc\n");
        Assert.Equal(new LspPosition(1, 0), document.PositionAt(3));
        Assert.Equal(4, document.OffsetAt(new LspPosition(1, 1)));
        Assert.Equal(1, document.LineLength(0));
        Assert.Equal(2, document.LineLength(1));

        var update = document.Apply([LspTextChange.Replace(new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)), "hello")]);
        Assert.Equal("hello\r\nbc\n", update.Document.Text);
        Assert.Equal(2, update.Document.Version);
        Assert.Equal(new LspPosition(0, 0), update.ChangedRange.Start);
    }

    [Fact]
    public void DocumentUri_RoundTripsWithoutBackslashes()
    {
        var path = Path.Combine(Path.GetTempPath(), "dsh lsp", "sample.cs");
        var uri = LspDocumentUri.FromPath(path);
        Assert.True(Uri.IsWellFormedUriString(uri, UriKind.Absolute));
        Assert.DoesNotContain('\\', uri);
        Assert.True(LspDocumentUri.TryGetPath(uri, out var roundTripped));
        Assert.Equal(Path.GetFullPath(path), Path.GetFullPath(roundTripped));
    }

    [Theory]
    [InlineData("file:///d%3A/work/sample.cs")]
    [InlineData("file:///D:/work/sample.cs")]
    public void DocumentUri_NormalizesTheFormsServersSendBack(string serverUri)
    {
        var canonical = LspDocumentUri.FromPath(OperatingSystem.IsWindows() ? @"D:\work\sample.cs" : "/work/sample.cs");
        Assert.Equal(canonical, LspDocumentUri.Normalize(serverUri));
    }

    /**
     * SCSS 的嵌套与 @if 会被解析成选择器为空块。它没有选择器也就没有特异性,
     * 但照样要列出来, 不能让整个工具因为一次空引用失败。
     */
    [Fact]
    public async Task CssRules_ListSelectorsBlocksWithoutASelector()
    {
        var directory = TempTree.CreateDirectory("lsp-css");
        try
        {
            var path = Path.Combine(directory, "sample.scss");
            await File.WriteAllTextAsync(path, """
                .app {
                  color: red;
                  &:hover { color: blue; }
                }
                """, TestContext.Current.CancellationToken);
            var ctx = new Context();
            _ = new SystemPrompt(ctx, new SystemPromptConfig());
            var tools = new ToolRuntime(ctx);
            foreach (var definition in new Dsh.Lsp.Language.CssLanguageTools().CreateTools())
                tools.Register(definition);

            var result = await tools.Execute(new ToolExecutionInput
            {
                CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
                Name = "css_rules",
                Arguments = JsonDocument.Parse($$"""{"path":{{JsonSerializer.Serialize(path)}}}""").RootElement,
                Signal = TestContext.Current.CancellationToken,
            });
            var text = string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));
            Assert.False(result.IsError, text);
            Assert.Contains(".app", text, StringComparison.Ordinal);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    /** bats 是 shell 脚本, 必须落到 shell 语言档, 否则连通用工具都用不了。 */
    [Fact]
    public void Catalog_ResolvesBatsAsShell()
    {
        Assert.Equal("shellscript", LanguageCatalog.ResolveByPath("lib/tests/greeter.bats").Id);
    }

    [Fact]
    public void Range_SpanOrdersInnerRangesFirst()
    {        var outer = new LspRange(new LspPosition(2, 0), new LspPosition(49, 1));
        var inner = new LspRange(new LspPosition(13, 0), new LspPosition(49, 1));

        Assert.True(inner.Span.CompareTo(outer.Span) < 0);
        Assert.Equal(inner, new[] { outer, inner }.OrderBy(range => range.Span).First());
    }

    [Fact]
    public void Locations_DropDuplicateDeclarationsAndNormalizeServerUris()
    {
        using var document = JsonDocument.Parse("""
            [
              {"uri":"file:///d%3A/work/sample.cs","range":{"start":{"line":13,"character":20},"end":{"line":13,"character":29}}},
              {"uri":"file:///d%3A/work/sample.cs","range":{"start":{"line":13,"character":20},"end":{"line":13,"character":29}}},
              {"uri":"file:///d%3A/work/sample.cs","range":{"start":{"line":20,"character":4},"end":{"line":20,"character":9}}}
            ]
            """);

        var locations = SymbolGraphBuilder.ParseLocations(document.RootElement);

        Assert.Equal(2, locations.Count);
        Assert.All(locations, location => Assert.Equal(LspDocumentUri.Normalize(location.Uri), location.Uri));
    }

    [Fact]
    public void Capabilities_ReadWorkspaceSymbolsFromTheSpecKeyAndDeriveLayers()
    {
        using var document = JsonDocument.Parse("""
            {"capabilities":{"documentSymbolProvider":true,"workspaceSymbolProvider":true,"textDocumentSync":{"change":2}}}
            """);
        var capabilities = LspCapabilityParser.Parse(document.RootElement);

        Assert.True(capabilities.WorkspaceSymbol);
        Assert.True(capabilities.Supplies("outline"));
        Assert.True(capabilities.Supplies("search"));
        // 只推送诊断的服务器没有 diagnosticProvider, 但它接管了文档同步, 诊断照样可用。
        Assert.False(capabilities.PullDiagnostics);
        Assert.True(capabilities.Supplies("diagnostics"));
    }

    [Fact]
    public void Progress_TracksBeginReportAndEnd()
    {
        var tracker = new LspProgressTracker();
        tracker.Apply(ParseJson("""{"token":"a","value":{"kind":"begin","title":"Loading solution"}}"""));
        tracker.Apply(ParseJson("""{"token":"b","value":{"kind":"begin","title":"Restoring"}}"""));
        Assert.True(tracker.IsWorking);
        Assert.Equal("Restoring", tracker.Detail);

        tracker.Apply(ParseJson("""{"token":"a","value":{"kind":"end"}}"""));
        Assert.True(tracker.IsWorking);
        tracker.Apply(ParseJson("""{"token":"b","value":{"kind":"report","message":"restored"}}"""));
        Assert.Equal("restored", tracker.Detail);

        tracker.Apply(ParseJson("""{"token":"b","value":{"kind":"end"}}"""));
        Assert.False(tracker.IsWorking);
        Assert.Null(tracker.Detail);
    }

    [Fact(Timeout = 30000)]
    public async Task SyntaxBuilder_ReconstructsHierarchyFoldingAndTokens()
    {
        var channel = new FixtureChannel(
            ("textDocument/documentSymbol", """
                [{"name":"Demo","kind":3,"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":48}},"selectionRange":{"start":{"line":0,"character":0},"end":{"line":0,"character":4}},"children":[
                  {"name":"C","kind":5,"range":{"start":{"line":0,"character":14},"end":{"line":0,"character":46}},"selectionRange":{"start":{"line":0,"character":20},"end":{"line":0,"character":21}}}
                ]}]
                """),
            ("textDocument/foldingRange", """
                [{"startLine":0,"endLine":0,"kind":"region"}]
                """),
            ("textDocument/semanticTokens/full", """
                {"data":[0,0,4,0,1,0,14,1,1,0]}
                """));

        var capabilities = Capabilities("""
            {"capabilities":{"documentSymbolProvider":true,"foldingRangeProvider":true,"semanticTokensProvider":{"legend":{"tokenTypes":["namespace","class"],"tokenModifiers":["declaration"]}}}}
            """);
        var document = LspDocument.Create("file:///demo.cs", "csharp", "namespace Demo { class C { void M() {} } }");
        var snapshot = await new SyntaxSnapshotBuilder(channel, capabilities)
            .BuildAsync(document, [], TestContext.Current.CancellationToken);

        var root = Assert.Single(snapshot.Roots);
        Assert.Equal("Demo", root.Name);
        Assert.Equal("C", Assert.Single(root.Children).Name);
        Assert.Equal(2, snapshot.SemanticTokens.Count);
        var token = snapshot.SemanticTokens[0];
        Assert.Equal("namespace", token.Type);
        Assert.Contains("declaration", token.Modifiers);
        Assert.Equal("class", snapshot.SemanticTokens[1].Type);
        Assert.Equal("region", Assert.Single(snapshot.FoldingRanges).Kind);
    }

    [Fact(Timeout = 30000)]
    public async Task SyntaxBuilder_ParsesFlatSymbolInformation()
    {
        var channel = new FixtureChannel(("textDocument/documentSymbol", """
            [{"name":"M","kind":6,"location":{"uri":"file:///demo.cs","range":{"start":{"line":0,"character":14},"end":{"line":0,"character":17}}},"containerName":"C"}]
            """));
        var capabilities = Capabilities("""{"capabilities":{"documentSymbolProvider":true}}""");
        var document = LspDocument.Create("file:///demo.cs", "csharp", "namespace Demo { class C { void M() {} } }");
        var snapshot = await new SyntaxSnapshotBuilder(channel, capabilities)
            .BuildAsync(document, [], TestContext.Current.CancellationToken);
        var node = Assert.Single(snapshot.Roots);
        Assert.Equal("M", node.Name);
        Assert.Equal("C", node.Detail);
        Assert.Empty(node.Children);
    }

    [Fact(Timeout = 30000)]
    public async Task SymbolGraph_ResolvesDefinitionAndReferences()
    {
        var channel = new FixtureChannel(
            ("textDocument/definition", """
                {"uri":"file:///other.cs","range":{"start":{"line":1,"character":2},"end":{"line":1,"character":5}}}
                """),
            ("textDocument/references", """
                [{"uri":"file:///other.cs","range":{"start":{"line":2,"character":2},"end":{"line":2,"character":5}}}]
                """));
        var capabilities = Capabilities("""{"capabilities":{"definitionProvider":true,"referencesProvider":true}}""");
        var document = LspDocument.Create("file:///demo.cs", "csharp", "class C {}");
        var node = new SyntaxNode(
            "C",
            null,
            5,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 9)),
            new LspRange(new LspPosition(0, 6), new LspPosition(0, 7)),
            [],
            []);
        var snapshot = new SyntaxSnapshot(document.Uri, document.Version, document.LanguageId, [node], [], [], []);
        var graph = await new SymbolGraphBuilder(channel, capabilities)
            .BuildAsync(document, snapshot, DocumentAnalysisOptions.Default, TestContext.Current.CancellationToken);

        Assert.Single(graph.Nodes);
        Assert.Equal(2, graph.Edges.Count);
        Assert.Contains(graph.Edges, edge => edge.Kind == SymbolEdgeKind.Definition);
        Assert.Contains(graph.Edges, edge => edge.Kind == SymbolEdgeKind.Reference);
    }

    [Fact(Timeout = 30000)]
    public async Task TypeFacts_ParsesMarkupHoverAndInlayHints()
    {
        var channel = new FixtureChannel(
            ("textDocument/hover", """
                {"contents":{"kind":"markdown","value":"`int`"},"range":{"start":{"line":0,"character":6},"end":{"line":0,"character":7}}}
                """),
            ("textDocument/inlayHint", """
                [{"position":{"line":0,"character":7},"label":[{"value":": "},{"value":"int"}],"paddingLeft":false,"paddingRight":true}]
                """));
        var capabilities = Capabilities("""{"capabilities":{"hoverProvider":true,"inlayHintProvider":true}}""");
        Assert.True(capabilities.Hover);
        Assert.Equal("`int`", TypeFactExtractor.HoverText(ParseJson("""{"kind":"markdown","value":"`int`"}""")));
        Assert.Equal("`int`", TypeFactExtractor.HoverText(LspJson.Property(channel.Response("textDocument/hover"), "contents")));
        var document = LspDocument.Create("file:///demo.cs", "csharp", "class C {}");
        var node = new SyntaxNode(
            "C",
            null,
            5,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 9)),
            new LspRange(new LspPosition(0, 6), new LspPosition(0, 7)),
            [],
            []);
        var snapshot = new SyntaxSnapshot(document.Uri, document.Version, document.LanguageId, [node], [], [], []);
        var facts = await new TypeFactExtractor(channel, capabilities)
            .ExtractAsync(document, snapshot, DocumentAnalysisOptions.Default, TestContext.Current.CancellationToken);

        Assert.Single(snapshot.Nodes);
        Assert.Contains("textDocument/hover", channel.Calls);
        Assert.Equal("`int`", Assert.Single(facts.Facts).Display);
        Assert.Equal(": int", Assert.Single(facts.Hints).Label);
    }

    [Fact(Timeout = 30000)]
    public async Task SelectionChain_ReadsAncestorRanges()
    {
        var channel = new FixtureChannel(("textDocument/selectionRange", """
            [{
              "range":{"start":{"line":0,"character":6},"end":{"line":0,"character":7}},
              "parent":{
                "range":{"start":{"line":0,"character":0},"end":{"line":0,"character":9}},
                "parent":{"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":11}}}
              }
            }]
            """));
        var capabilities = Capabilities("""{"capabilities":{"selectionRangeProvider":true}}""");
        var document = LspDocument.Create("file:///demo.cs", "csharp", "class C {}");
        var chains = await new SelectionChainBuilder(channel, capabilities)
            .BuildAsync(document, [new LspPosition(0, 6)], TestContext.Current.CancellationToken);
        var chain = Assert.Single(chains);
        Assert.Equal(3, chain.Ranges.Count);
        Assert.Equal(new LspPosition(0, 6), chain.Ranges[0].Start);
        Assert.Equal(new LspPosition(0, 0), chain.Ranges[^1].Start);
    }

    [Fact]
    public void Validator_FindsOutOfRangeAndParentViolations()
    {
        var document = LspDocument.Create("file:///demo.cs", "csharp", "abc");
        var child = new SyntaxNode(
            "b",
            null,
            13,
            new LspRange(new LspPosition(0, 5), new LspPosition(0, 6)),
            new LspRange(new LspPosition(0, 5), new LspPosition(0, 6)),
            [],
            []);
        var root = new SyntaxNode(
            "a",
            null,
            13,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 5)),
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 5)),
            [],
            [child]);
        var snapshot = new SyntaxSnapshot(document.Uri, document.Version, document.LanguageId, [root], [], [], []);
        var result = SnapshotValidator.Validate(document, snapshot);
        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, issue => issue.Code == "child-outside-parent");
        Assert.Contains(result.Issues, issue => issue.Code == "syntax.range");
    }

    [Fact(Timeout = 30000)]
    public async Task FrameCodec_RoundTripsAFramedMessage()
    {
        await using var stream = new MemoryStream();
        await LspFrameCodec.WriteAsync(stream, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["result"] = new JsonObject { ["ok"] = true },
        }, TestContext.Current.CancellationToken);
        stream.Position = 0;
        var message = await LspFrameCodec.ReadAsync(stream, TestContext.Current.CancellationToken);
        Assert.NotNull(message);
        Assert.True(message.Value.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void CapabilityParser_ReadsStructuredFeatures()
    {
        var capabilities = LspCapabilityParser.Parse(ParseJson("""
            {"capabilities":{"textDocumentSync":2,"documentSymbolProvider":true,"selectionRangeProvider":true,"foldingRangeProvider":true,"semanticTokensProvider":{"full":{"delta":true},"legend":{"tokenTypes":["class"],"tokenModifiers":["declaration"]}},"renameProvider":{"prepareProvider":true},"codeActionProvider":true,"diagnosticProvider":{},"workspace":{"symbolProvider":true}},"serverInfo":{"name":"fixture","version":"1"}}
            """));
        Assert.Equal(LspTextDocumentSyncKind.Incremental, capabilities.SyncKind);
        Assert.True(capabilities.DocumentSymbol);
        Assert.True(capabilities.SelectionRange);
        Assert.True(capabilities.SemanticTokens);
        Assert.True(capabilities.PrepareRename);
        Assert.True(capabilities.CodeAction);
        Assert.True(capabilities.PullDiagnostics);
        Assert.True(capabilities.WorkspaceSymbol);
        Assert.Equal("fixture", capabilities.ServerName);
        Assert.Equal("class", Assert.Single(capabilities.SemanticTokenTypes));
    }

    [Fact]
    public void ScopeGraph_BuildsNestedScopesAndShadowing()
    {
        var document = LspDocument.Create("file:///scope.cs", "csharp", "class C { void M() {} }");
        var method = new SyntaxNode(
            "M",
            null,
            6,
            new LspRange(new LspPosition(0, 12), new LspPosition(0, 23)),
            new LspRange(new LspPosition(0, 19), new LspPosition(0, 20)),
            [],
            []);
        var type = new SyntaxNode(
            "C",
            null,
            5,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 25)),
            new LspRange(new LspPosition(0, 6), new LspPosition(0, 7)),
            [],
            [method]);
        var shadowed = new SyntaxNode(
            "M",
            null,
            13,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)),
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)),
            [],
            []);
        var snapshot = new SyntaxSnapshot(document.Uri, document.Version, document.LanguageId, [type, shadowed], [], [], []);
        var graph = ScopeGraphBuilder.Build(document, snapshot);

        Assert.Equal(3, graph.Scopes.Count);
        var typeScope = graph.Scopes.Single(scope => scope.Kind == "class");
        Assert.Equal(graph.Scopes[0].Id, typeScope.ParentId);
        Assert.Contains(typeScope.Declarations, id => id.Contains("M"));
        Assert.Single(graph.Shadowing);
    }

    [Fact(Timeout = 30000)]
    public async Task WorkspaceIndex_FindsSymbolsAndPersists()
    {
        var document = LspDocument.Create("file:///index.cs", "csharp", "class C {}");
        var node = new SyntaxNode(
            "C",
            null,
            5,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 9)),
            new LspRange(new LspPosition(0, 6), new LspPosition(0, 7)),
            [],
            []);
        var id = SymbolIdentity.For(document.Uri, node);
        var snapshot = new SyntaxSnapshot(document.Uri, document.Version, document.LanguageId, [node], [], [], []);
        var graph = new SymbolGraph(
            document.Uri,
            document.Version,
            [new SymbolNode(id, "C", "class", null, document.Uri, node.Range, node.SelectionRange)],
            [new SymbolEdge(id, SymbolEdgeKind.Reference, new LspLocation("file:///other.cs", node.Range), "test")]);
        var analysis = new DocumentAnalysis(
            document,
            Capabilities("""{"capabilities":{}}"""),
            snapshot,
            graph,
            ScopeGraphBuilder.Build(document, snapshot),
            HierarchyGraph.Empty(document.Uri, document.Version),
            TypeFactsSnapshot.Empty,
            [],
            ValidationResult.Empty);
        var index = new WorkspaceIndex(Path.GetTempPath());
        index.AddOrUpdate(analysis);

        Assert.Equal("C", Assert.Single(index.FindSymbols("C")).Name);
        var hits = index.FindReferences(id);
        Assert.Contains(hits, hit => hit.Outgoing);
        var path = Path.Combine(Path.GetTempPath(), $"dsh-lsp-index-{Guid.NewGuid():N}.json");
        try
        {
            await WorkspaceIndexStore.SaveAsync(path, index, TestContext.Current.CancellationToken);
            var loaded = await WorkspaceIndexStore.LoadAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal("C", Assert.Single(loaded.FindSymbols("C")).Name);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Operations_ParseWorkspaceEditsAndCodeActions()
    {
        var edit = LspOperations.ParseWorkspaceEdit(ParseJson("""
            {"changes":{"file:///a.cs":[{"range":{"start":{"line":1,"character":2},"end":{"line":1,"character":3}},"newText":"x"}]}}
            """));
        Assert.NotNull(edit);
        Assert.Equal("file:///a.cs", Assert.Single(edit.Documents).Uri);
        Assert.Equal("x", Assert.Single(edit.Documents[0].Edits).NewText);

        var actions = LspOperations.ParseCodeActions(ParseJson("""
            [{"title":"Fix","kind":"quickfix","isPreferred":true,"edit":{"changes":{"file:///a.cs":[]}}}]
            """));
        var action = Assert.Single(actions);
        Assert.Equal("Fix", action.Title);
        Assert.True(action.IsPreferred);

        var symbols = LspOperations.WorkspaceSymbols(ParseJson("""
            [{"name":"C","kind":5,"location":{"uri":"file:///a.cs","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}}}}]
            """));
        Assert.Equal("class", Assert.Single(symbols).Kind);
    }

    [Fact(Timeout = 30000)]
    public async Task HierarchyBuilder_CollectsAllEdgeKinds()
    {
        var item = """
            {"name":"M","kind":6,"uri":"file:///demo.cs","range":{"start":{"line":0,"character":0},"end":{"line":0,"character":9}},"selectionRange":{"start":{"line":0,"character":6},"end":{"line":0,"character":7}}}
            """;
        var channel = new FixtureChannel(
            ("textDocument/prepareCallHierarchy", $"[{item}]"),
            ("callHierarchy/incomingCalls", $$"""[{"from":{{item}}}]"""),
            ("callHierarchy/outgoingCalls", $$"""[{"to":{{item}}}]"""),
            ("textDocument/prepareTypeHierarchy", $"[{item}]"),
            ("typeHierarchy/supertypes", $"[{item}]"),
            ("typeHierarchy/subtypes", $"[{item}]"));
        var capabilities = Capabilities("""
            {"capabilities":{"callHierarchyProvider":true,"typeHierarchyProvider":true}}
            """);
        var document = LspDocument.Create("file:///demo.cs", "csharp", "class C {}");
        var node = new SyntaxNode(
            "M",
            null,
            6,
            new LspRange(new LspPosition(0, 0), new LspPosition(0, 9)),
            new LspRange(new LspPosition(0, 6), new LspPosition(0, 7)),
            [],
            []);
        var snapshot = new SyntaxSnapshot(document.Uri, document.Version, document.LanguageId, [node], [], [], []);
        var graph = await new HierarchyGraphBuilder(channel, capabilities)
            .BuildAsync(document, snapshot, DocumentAnalysisOptions.Default, TestContext.Current.CancellationToken);

        Assert.Equal(4, graph.Edges.Count);
        Assert.Contains(graph.Edges, edge => edge.Kind == HierarchyEdgeKind.IncomingCall);
        Assert.Contains(graph.Edges, edge => edge.Kind == HierarchyEdgeKind.OutgoingCall);
        Assert.Contains(graph.Edges, edge => edge.Kind == HierarchyEdgeKind.Supertype);
        Assert.Contains(graph.Edges, edge => edge.Kind == HierarchyEdgeKind.Subtype);
    }

    [Fact]
    public void WorkspaceEditApplier_RejectsOverlapsAndAppliesDescending()
    {
        var document = LspDocument.Create("file:///edit.cs", "csharp", "class C {}");
        var application = WorkspaceEditApplier.Apply(document, [
            new TextEditFact(new LspRange(new LspPosition(0, 6), new LspPosition(0, 7)), "D"),
            new TextEditFact(new LspRange(new LspPosition(0, 0), new LspPosition(0, 5)), "struct"),
        ]);
        Assert.True(application.IsValid);
        Assert.Equal("struct D {}", application.Text);

        var overlap = WorkspaceEditApplier.Apply(document, [
            new TextEditFact(new LspRange(new LspPosition(0, 0), new LspPosition(0, 6)), "A"),
            new TextEditFact(new LspRange(new LspPosition(0, 3), new LspPosition(0, 7)), "B"),
        ]);
        Assert.False(overlap.IsValid);
        Assert.Contains(overlap.Issues, issue => issue.Code == "edit-overlap");
    }

    [Fact]
    public void LanguageZoneDetector_FindsMarkdownFencesAndMapsPositions()
    {
        var document = LspDocument.Create("file:///README.md", "markdown", "```typescript\nconst x = 1;\n```\n");
        var zone = Assert.Single(LanguageZoneDetector.Detect(document, "markdown"));
        Assert.Equal("typescript", zone.LanguageId);
        Assert.Contains("const x", zone.Text);
        Assert.NotNull(zone.ParentRange);
        var mapped = new ZoneMapping(zone.ParentRange!.Value).Map(new LspPosition(0, 0));
        Assert.Equal(1, mapped.Line);
    }

    [Fact]
    public void WorkspaceIndex_TracksTransitiveDependents()
    {
        var one = AnalysisWithReference("file:///one.cs", "file:///two.cs");
        var two = AnalysisWithReference("file:///two.cs", "file:///three.cs");
        var three = AnalysisFor("file:///three.cs", "class Three {}");
        var index = new WorkspaceIndex(Path.GetTempPath());
        index.AddOrUpdate(one);
        index.AddOrUpdate(two);
        index.AddOrUpdate(three);

        var affected = index.Invalidate("file:///three.cs");

        Assert.Contains("file:///one.cs", affected);
        Assert.Contains("file:///two.cs", affected);
    }

    [Fact]
    public void WorkspaceIndex_ReplacesOnlyTheChangedDocument()
    {
        var first = AnalysisFor("file:///one.cs", "class One {}");
        var second = AnalysisFor("file:///two.cs", "class Two {}");
        var index = new WorkspaceIndex(Path.GetTempPath());
        index.AddOrUpdate(first);
        index.AddOrUpdate(second);
        Assert.Equal(2, index.AllSymbols.Count);

        var replacement = AnalysisFor("file:///one.cs", "class Changed {}");
        var invalidation = index.AddOrUpdate(replacement);
        Assert.Contains(invalidation.RemovedSymbols, id => id.Contains("One"));
        Assert.Contains(invalidation.AddedSymbols, id => id.Contains("Changed"));
        Assert.Contains(index.AllSymbols, symbol => symbol.Name == "Changed");
        Assert.Contains(index.AllSymbols, symbol => symbol.Name == "Two");
        Assert.DoesNotContain(index.AllSymbols, symbol => symbol.Name == "One");
    }

    [Fact]
    public void SyntaxSnapshot_MatchesIdentityRecursively()
    {
        var rootRange = new LspRange(new LspPosition(0, 0), new LspPosition(2, 0));
        var childRange = new LspRange(new LspPosition(1, 0), new LspPosition(1, 5));
        var lspChild = new SyntaxNode("Child", null, 5, childRange, childRange, [], [], Id: "lsp-child");
        var lspRoot = new SyntaxNode("Root", null, 5, rootRange, rootRange, [], [lspChild], Id: "lsp-root");
        var parserChild = new SyntaxNode("Child", null, 5, childRange, childRange, [], [], Id: "parser-child");
        var parserRoot = new SyntaxNode("Root", null, 5, rootRange, rootRange, [], [parserChild], Id: "parser-root");
        var snapshot = new SyntaxSnapshot(
            "file:///identity.cs",
            1,
            "csharp",
            [lspRoot],
            [],
            [],
            [],
            ParserRoots: [parserRoot]);

        var matches = snapshot.IdentityMatches;

        Assert.Equal(2, matches.Count);
        Assert.All(matches, match => Assert.NotNull(match.ParserNode));
        Assert.Equal("parser-child", matches.Single(match => match.LspNode.Name == "Child").ParserNode!.Id);
    }

    private static LspCapabilityProfile Capabilities(string json)
        => LspCapabilityParser.Parse(ParseJson(json));

    private static DocumentAnalysis AnalysisFor(string uri, string text)
    {
        var document = LspDocument.Create(uri, "csharp", text);
        var name = text.StartsWith("class ", StringComparison.Ordinal)
            ? text[6..].Trim().TrimEnd('{', '}', ' ')
            : "C";
        var node = new SyntaxNode(
            name,
            null,
            5,
            new LspRange(new LspPosition(0, 0), document.PositionAt(document.Length)),
            new LspRange(new LspPosition(0, 6), new LspPosition(0, 6 + name.Length)),
            [],
            []);
        var snapshot = new SyntaxSnapshot(uri, document.Version, document.LanguageId, [node], [], [], []);
        return new DocumentAnalysis(
            document,
            Capabilities("""{"capabilities":{}}"""),
            snapshot,
            new SymbolGraph(uri, document.Version,
                [new SymbolNode(SymbolIdentity.For(uri, node), name, "class", null, uri, node.Range, node.SelectionRange)],
                []),
            ScopeGraphBuilder.Build(document, snapshot),
            HierarchyGraph.Empty(uri, document.Version),
            TypeFactsSnapshot.Empty,
            [],
            ValidationResult.Empty);
    }

    private static DocumentAnalysis AnalysisWithReference(string uri, string targetUri)
    {
        var analysis = AnalysisFor(uri, "class Source {}");
        var source = analysis.Symbols.Nodes[0];
        var target = new LspLocation(targetUri, new LspRange(new LspPosition(0, 0), new LspPosition(0, 5)));
        return analysis with
        {
            Symbols = analysis.Symbols with
            {
                Edges = [new SymbolEdge(source.Id, SymbolEdgeKind.Reference, target, "test")],
            },
        };
    }

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class FixtureChannel : ILspRequestChannel
    {
        private readonly Dictionary<string, JsonElement> _responses;

        public FixtureChannel(params (string Method, string Json)[] responses)
        {
            _responses = responses.ToDictionary(
                response => response.Method,
                response => ParseJson(response.Json),
                StringComparer.Ordinal);
        }

        public Task<JsonElement?> RequestAsync(
            string method,
            JsonObject? parameters,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(method);
            return Task.FromResult<JsonElement?>(_responses.TryGetValue(method, out var response)
                ? response
                : null);
        }

        public JsonElement? Response(string method)
            => _responses.TryGetValue(method, out var response) ? response : null;

        public List<string> Calls { get; } = [];
    }
}
