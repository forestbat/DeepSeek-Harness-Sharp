using System.Text.Json;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Lsp.Language;
using Dsh.Lsp.Tools;
using Dsh.Llm;
using Dsh.Runtime;

namespace Dsh.Tests;

/**
 * 数据语言 (JSON / XML / YAML) 的 B 档: 没有类型系统, 给的是该语言真实成立的结构视图。
 *
 * 这里走 ToolRuntime 的真实执行路径, 只组装输入并断言输出。
 */
public sealed class LspDataLanguageTests
{
    [Fact]
    public void DataLanguages_ExposeStructureToolsInsteadOfATypeSystem()
    {
        string[] names =
        [
            .. new JsonLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new XmlLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new YamlLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new HtmlLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new CssLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new MarkdownLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new SqlLanguageTools().CreateTools().Select(tool => tool.Name),
            .. new ShellLanguageTools().CreateTools().Select(tool => tool.Name),
        ];

        Assert.Equal(
            [
                "json_schema",
                "xml_tree",
                "xml_validate",
                "yaml_structure",
                "html_dom",
                "css_rules",
                "markdown_outline",
                "sql_resolve",
                "shell_scope",
            ],
            names);
        // 数据语言不该出现 type_system: 那会是一个永远回答空的工具。
        Assert.DoesNotContain(names, name => name.EndsWith("_type_system", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HtmlDom_BuildsTheTreeTheBrowserWouldBuild()
    {
        var (path, cleanup) = Fixture(
            "page.html",
            """
            <!doctype html>
            <html><head><title>probe</title></head>
            <body><button id="go" class="primary" aria-label="Start">Run</button><p hidden>x</p></body>
            </html>
            """);
        using (cleanup)
        {
            var result = await RunAsync(
                new HtmlLanguageTools(),
                "html_dom",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            Assert.Equal("probe", result["title"]!.GetValue<string>());
            Assert.Contains(result["ids"]!.AsArray(), id => id!.GetValue<string>() == "go");
            var body = result["root"]!["children"]!.AsArray()
                .First(child => child!["tag"]!.GetValue<string>() == "body")!;
            var button = body["children"]!.AsArray()
                .First(child => child!["tag"]!.GetValue<string>() == "button")!;
            Assert.Equal("Start", button["accessibleName"]!.GetValue<string>());
            Assert.Equal("primary", button["classes"]!.AsArray()[0]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task CssRules_ReportSelectorAndSpecificity()
    {
        var (path, cleanup) = Fixture(
            "style.css",
            """
            #main .card { color: red; padding: 4px; }
            div { margin: 0; }
            @media (min-width: 40em) { .card { color: blue; } }
            """);
        using (cleanup)
        {
            var result = await RunAsync(
                new CssLanguageTools(),
                "css_rules",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var rules = result["rules"]!.AsArray();
            Assert.Equal(3, rules.Count);
            Assert.Equal("#main .card", rules[0]!["selector"]!.GetValue<string>());
            Assert.Equal("1,1,0", rules[0]!["specificity"]!.GetValue<string>());
            // AngleSharp 把颜色规范成 rgba 形式。
            Assert.StartsWith("rgba(255, 0, 0", rules[0]!["declarations"]!["color"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.StartsWith("rgba(0, 0, 255", rules[2]!["declarations"]!["color"]!.GetValue<string>(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MarkdownOutline_NestsHeadingsAndFlagsBrokenLinks()
    {
        var (path, cleanup) = Fixture(
            "readme.md",
            """
            # Title

            ## Usage

            See [the guide](missing.md) and [the site](https://example.com).

            ```csharp
            var x = 1;
            ```
            """);
        using (cleanup)
        {
            var result = await RunAsync(
                new MarkdownLanguageTools(),
                "markdown_outline",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var headings = result["headings"]!.AsArray();
            Assert.Equal(2, headings.Count);
            Assert.Equal("Usage", headings[1]!["text"]!.GetValue<string>());
            Assert.Equal("title", headings[1]!["parent"]!.GetValue<string>());
            Assert.Equal("csharp", result["codeBlocks"]!.AsArray()[0]!["language"]!.GetValue<string>());
            Assert.Equal("missing.md", result["brokenLinks"]!.AsArray()[0]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task JsonSchema_InfersAnObjectShapeWithRequiredKeys()
    {
        var (path, cleanup) = Fixture(
            "config.json",
            """{"name":"dsh","version":2,"tags":["a","b"],"nested":{"on":true}}""");
        using (cleanup)
        {
            var result = await RunAsync(
                new JsonLanguageTools(),
                "json_schema",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var schema = result["schema"]!;
            Assert.Equal("object", schema["type"]!.GetValue<string>());
            Assert.Equal("string", schema["properties"]!["name"]!["type"]!.GetValue<string>());
            Assert.Equal("integer", schema["properties"]!["version"]!["type"]!.GetValue<string>());
            Assert.Equal("array", schema["properties"]!["tags"]!["type"]!.GetValue<string>());
            Assert.Equal("boolean", schema["properties"]!["nested"]!["properties"]!["on"]!["type"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task JsonSchema_ReportsEveryMismatchAgainstAGivenSchema()
    {
        var (path, cleanup) = Fixture("payload.json", """{"name":1}""");
        var (schemaPath, schemaCleanup) = Fixture(
            "payload.schema.json",
            """{"type":"object","required":["name","size"],"properties":{"name":{"type":"string"}}}""");
        using (cleanup)
        using (schemaCleanup)
        {
            var result = await RunAsync(
                new JsonLanguageTools(),
                "json_schema",
                $$"""{"path":{{JsonSerializer.Serialize(path)}},"schema_path":{{JsonSerializer.Serialize(schemaPath)}}}""");

            Assert.False(result["valid"]!.GetValue<bool>());
            var violations = result["violations"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
            Assert.Contains(violations, violation => violation.Contains("expected string", StringComparison.Ordinal));
            Assert.Contains(violations, violation => violation.Contains("missing required property 'size'", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task XmlTree_ResolvesNamespacesAndElementPaths()
    {
        var (path, cleanup) = Fixture(
            "document.xml",
            """<root xmlns="urn:dsh" id="1"><item name="a"/><item name="b"/></root>""");
        using (cleanup)
        {
            var result = await RunAsync(
                new XmlLanguageTools(),
                "xml_tree",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var root = result["root"]!;
            Assert.Equal("root", root["name"]!.GetValue<string>());
            Assert.Equal("urn:dsh", root["namespace"]!.GetValue<string>());
            Assert.Equal("1", root["attributes"]!["id"]!.GetValue<string>());
            var items = root["children"]!.AsArray();
            Assert.Equal(2, items.Count);
            Assert.Equal("/root/item[0]", items[0]!["path"]!.GetValue<string>());
            Assert.Equal("/root/item[1]", items[1]!["path"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task XmlValidate_ListsSchemaErrors()
    {
        var (path, cleanup) = Fixture("value.xml", "<root><count>many</count></root>");
        var (schemaPath, schemaCleanup) = Fixture(
            "value.xsd",
            """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:element name="root">
                <xs:complexType><xs:sequence>
                  <xs:element name="count" type="xs:int"/>
                </xs:sequence></xs:complexType>
              </xs:element>
            </xs:schema>
            """);
        using (cleanup)
        using (schemaCleanup)
        {
            var result = await RunAsync(
                new XmlLanguageTools(),
                "xml_validate",
                $$"""{"path":{{JsonSerializer.Serialize(path)}},"schema_path":{{JsonSerializer.Serialize(schemaPath)}}}""");

            Assert.False(result["valid"]!.GetValue<bool>());
            Assert.NotEmpty(result["errors"]!.AsArray());
        }
    }

    [Fact]
    public async Task YamlStructure_KeepsAnchorsAndScalarStyles()
    {
        var (path, cleanup) = Fixture(
            "compose.yaml",
            """
            defaults: &defaults
              retries: 3
            service:
              <<: *defaults
              name: api
            """);
        using (cleanup)
        {
            var result = await RunAsync(
                new YamlLanguageTools(),
                "yaml_structure",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var document = result["documents"]!.AsArray()[0]!;
            var entries = document["entries"]!.AsArray();
            Assert.Equal("mapping", entries[0]!["value"]!["kind"]!.GetValue<string>());
            Assert.Equal("defaults", entries[0]!["value"]!["anchor"]!.GetValue<string>());
            var service = entries[1]!["value"]!;
            var keys = service["entries"]!.AsArray()
                .Select(entry => entry!["key"]!["value"]!.GetValue<string>())
                .ToArray();
            Assert.Contains("<<", keys);
            Assert.Contains("name", keys);
        }
    }

    [Fact]
    public async Task SqlResolve_BindsColumnsThroughFromAliases()
    {
        var (path, cleanup) = Fixture(
            "schema.sql",
            """
            CREATE TABLE users (id INT PRIMARY KEY, email TEXT, note TEXT);

            SELECT u.email, missing_column
            FROM users AS u
            WHERE u.id = 1;
            """);
        using (cleanup)
        {
            var result = await RunAsync(
                new SqlLanguageTools(),
                "sql_resolve",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var tables = result["tables"]!.AsObject();
            Assert.Contains("users", tables.Select(pair => pair.Key));
            var columns = tables["users"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
            Assert.Equal(["id", "email", "note"], columns);

            var statement = result["statements"]!.AsArray()[1]!;
            Assert.Equal("SELECT", statement["command"]!.GetValue<string>());
            var references = statement["references"]!.AsArray();
            // u.email 绑到 users.email: 这一条必须能绑上。
            Assert.Contains(references, reference => reference!["name"]!.GetValue<string>() == "u"
                && reference["table"]!.GetValue<string>() == "users");
            // 目录里没有 missing_column, 如实报 unresolved。
            Assert.Contains(result["unresolved"]!.AsArray(),
                name => name!.GetValue<string>() == "missing_column");
        }
    }

    [Fact]
    public async Task ShellScope_SeparatesFunctionVariablesFromScriptOnes()
    {
        var (path, cleanup) = Fixture(
            "probe.sh",
            """
            #!/bin/sh
            prefix=/srv

            greet() {
              local name="$1"
              echo "$prefix/$name"
            }

            greet world | tee out.log
            """);
        using (cleanup)
        {
            var result = await RunAsync(
                new ShellLanguageTools(),
                "shell_scope",
                $$"""{"path":{{JsonSerializer.Serialize(path)}}}""");

            var variables = result["variables"]!.AsObject();
            Assert.Equal("script", variables["prefix"]!["scope"]!.GetValue<string>());
            Assert.Equal("greet", variables["name"]!["scope"]!.GetValue<string>());
            Assert.NotEmpty(variables["prefix"]!["definitions"]!.AsArray());
            Assert.NotEmpty(variables["prefix"]!["uses"]!.AsArray());

            var commands = result["commands"]!.AsArray();
            Assert.Contains(commands, command => command!["name"]!.GetValue<string>() == "greet");
            Assert.Contains(commands, command => command!["name"]!.GetValue<string>() == "tee");
            Assert.Equal(2, result["pipelines"]!.GetValue<int>());
        }
    }

    private static async Task<System.Text.Json.Nodes.JsonNode> RunAsync(
        Dsh.Lsp.Analysis.ILanguageToolProvider provider,
        string toolName,
        string argsJson)
    {
        var ctx = new Context();
        _ = new SystemPrompt(ctx, new SystemPromptConfig());
        var runtime = new ToolRuntime(ctx);
        foreach (var definition in provider.CreateTools())
            runtime.Register(definition);

        var result = await runtime.Execute(new ToolExecutionInput
        {
            CallId = ToolCallId.Create($"call-{Guid.NewGuid():N}"),
            Name = toolName,
            Arguments = JsonDocument.Parse(argsJson).RootElement,
            Signal = TestContext.Current.CancellationToken,
        });
        var text = result.Content is null
            ? string.Empty
            : string.Concat(result.Content.OfType<TextBlock>().Select(block => block.Text));
        Assert.False(string.IsNullOrWhiteSpace(text), $"{toolName} returned no content");
        return System.Text.Json.Nodes.JsonNode.Parse(text)!;
    }

    private static (string Path, IDisposable Cleanup) Fixture(string name, string content)
    {
        var directory = TempTree.CreateDirectory("lsp-data");
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return (path, new Cleanup(directory));
    }

    private sealed class Cleanup(string directory) : IDisposable
    {
        public void Dispose() => TempTree.Delete(directory);
    }
}
