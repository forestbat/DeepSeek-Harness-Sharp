using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using static Dsh.Inspection.Plugin;
using Dsh.Agent;

namespace Dsh.Tests;

/**
 * 守卫不认工具名: 任何一个工具跑完, 只要 settings.yaml 变了就校验一次。
 * 坏文本在同一轮工具调用内被还原, 原文隔离, 结果改成失败让模型立刻看到。
 */
public sealed class SettingsFileGuardTests
{
    private const string Good = "global_default_model: test-provider/test-model\n";

    private const string Written = """
        global_default_model: test-provider/test-model
        mcp:
          phone:
            url: "http://x"
              enabled: true
        """;

    [Fact]
    public async Task Broken_Write_Is_Undone_And_Reported_To_The_Model()
    {
        using var fixture = CreateFixture();
        await fixture.ComposeAsync();

        var result = await Write(fixture, "settings.yaml", Written);

        var failure = Assert.IsType<ToolExecutionResult.Failure>(result);
        var text = string.Concat(failure.Content.OfType<TextBlock>().Select(block => block.Text));
        Assert.Contains("已被撤销", text);
        Assert.Contains("settings_set", text);
        Assert.Equal(Good, File.ReadAllText(fixture.SettingsPath));
        Assert.Single(Directory.GetFiles(fixture.Root, "settings.yaml.invalid-*"));
    }

    [Fact]
    public async Task Valid_Write_Passes_Through()
    {
        using var fixture = CreateFixture();
        await fixture.ComposeAsync();

        var result = await Write(fixture, "settings.yaml", Good + "logging:\n  level: debug\n");

        Assert.IsType<ToolExecutionResult.Success>(result);
        Assert.Contains("level: debug", File.ReadAllText(fixture.SettingsPath));
        Assert.Empty(Directory.GetFiles(fixture.Root, "settings.yaml.invalid-*"));
    }

    [Fact]
    public async Task Unrelated_Writes_Are_Ignored()
    {
        using var fixture = CreateFixture();
        await fixture.ComposeAsync();

        var result = await Write(fixture, "other.txt", "not yaml at all: [");

        Assert.IsType<ToolExecutionResult.Success>(result);
        Assert.Equal(Good, File.ReadAllText(fixture.SettingsPath));
    }

    /** 守卫本身不认识工具/通知: 直接 Capture + Check 就能用, 工具通知只是触发者之一。 */
    [Fact]
    public void Guard_Alone_Restores_A_Broken_Write()
    {
        var root = TempTree.CreateDirectory("dsh-guard-alone");
        try
        {
            var settingsPath = Path.Combine(root, "settings.yaml");
            File.WriteAllText(settingsPath, Good);
            var guard = new SettingsFileGuard(HarnessHome.Resolve(root));
            guard.Accept();
            guard.Capture();

            File.WriteAllText(settingsPath, Written);
            var message = guard.Check();

            Assert.NotNull(message);
            Assert.Contains("已被撤销", message);
            Assert.Equal(Good, File.ReadAllText(settingsPath));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    private const string WriterName = "test_file_writer";

    private static SettingsToolFixture CreateFixture()
    {
        var fixture = new SettingsToolFixture(Good);
        fixture.Tools.Register(WriterTool(fixture));
        return fixture;
    }

    private static Task<ToolExecutionResult> Write(SettingsToolFixture fixture, string name, string content)
        => fixture.ExecuteAsync(WriterName, $$"""{"name":"{{name}}","content":{{JsonSerializer.Serialize(content)}}}""");

    private static ToolDefinition WriterTool(SettingsToolFixture fixture) => new()
    {
        Name = WriterName,
        Description = "Writes a file next to settings.yaml; stands in for any tool with write access (MCP, plugin, bash).",
        Parameters = JsonNode.Parse("""
            {
              "type": "object",
              "required": ["name", "content"],
              "properties": {
                "name": { "type": "string" },
                "content": { "type": "string" }
              }
            }
            """)!.AsObject(),
        Output = new ToolOutputDefinition(
            JsonNode.Parse("""{"type":"object"}""")!.AsObject(),
            (_, _) => [new TextBlock("written")]),
        Execute = (args, _) =>
        {
            var name = args.GetProperty("name").GetString() ?? "";
            File.WriteAllText(Path.Combine(fixture.Root, name), args.GetProperty("content").GetString() ?? "");
            return Task.FromResult<object?>(new JsonObject());
        },
    };
}
