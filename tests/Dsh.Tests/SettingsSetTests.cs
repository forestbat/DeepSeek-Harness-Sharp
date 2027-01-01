using System.Text.Json;
using Dsh.Boot;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Runtime;
using static Dsh.Inspection.Plugin;
using Dsh.Agent;

namespace Dsh.Tests;

/** settings_set: 结构化写 settings.yaml —— 只动指定的那一条, 注释与其它段逐字节保留, 未知路径拒绝。 */
public sealed class SettingsSetTests
{
    private const string Initial = """
        # 用户注释: 保留
        global_default_model: test-provider/test-model
        mcp:
          phone:
            url: "http://old"
            enabled: true
        """;

    [Fact]
    public async Task Writes_One_Key_And_Keeps_Everything_Else()
    {
        using var fixture = new SettingsToolFixture(Initial.ReplaceLineEndings("\n") + "\n");
        await fixture.ComposeAsync();

        var result = await Set(fixture, """{"path":"mcp.phone.url","value":"http://new"}""");

        _ = Ok(result);
        var written = File.ReadAllText(fixture.SettingsPath);
        Assert.Contains("url: \"http://new\"", written);
        Assert.Contains("# 用户注释: 保留", written);
        Assert.Contains("enabled: true", written);
        Assert.Contains("global_default_model: test-provider/test-model", written);
    }

    /** 装配类段的改动要明确告诉模型"下次启动或 reload 才生效", 否则它以为已经改了行为。 */
    [Fact]
    public async Task Reports_When_The_Change_Takes_Effect()
    {
        using var fixture = new SettingsToolFixture(Initial.ReplaceLineEndings("\n") + "\n");
        await fixture.ComposeAsync();

        var immediate = await Set(fixture, """{"path":"logging.level","value":"debug"}""");
        var restart = await Set(fixture, """{"path":"mcp.phone.url","value":"http://new"}""");

        Assert.Contains("next settings read", Result(immediate));
        Assert.Contains("after restart", Result(restart));
    }

    [Fact]
    public async Task Delete_Removes_The_Key()
    {
        using var fixture = new SettingsToolFixture(Initial.ReplaceLineEndings("\n") + "\n");
        await fixture.ComposeAsync();

        var result = await Set(fixture, """{"path":"mcp.phone.enabled","mode":"delete"}""");

        _ = Ok(result);
        Assert.DoesNotContain("enabled", File.ReadAllText(fixture.SettingsPath));
        Assert.Contains("url: \"http://old\"", File.ReadAllText(fixture.SettingsPath));
    }

    /** 拼错的键写进去会被启动静默忽略, 所以在写之前就拒绝, 并给出最近的可用键。 */
    [Fact]
    public async Task Unknown_Path_Is_Rejected_Without_Touching_The_File()
    {
        using var fixture = new SettingsToolFixture(Initial.ReplaceLineEndings("\n") + "\n");
        await fixture.ComposeAsync();
        var before = File.ReadAllText(fixture.SettingsPath);

        var result = await Set(fixture, """{"path":"globel_default_model","value":"x"}""");

        var failure = Assert.IsType<ToolExecutionResult.Failure>(result);
        Assert.Contains("unknown settings path", failure.Error.Message);
        Assert.Equal(before, File.ReadAllText(fixture.SettingsPath));
    }

    /** 字典键(provider 名/模型 id)是用户起的名字: 整个 provider 条目也必须能通过 schema 校验写入。 */
    [Fact]
    public async Task Writes_Provider_Entry_By_Dynamic_Key()
    {
        using var fixture = new SettingsToolFixture(Initial.ReplaceLineEndings("\n") + "\n");
        await fixture.ComposeAsync();

        var result = await Set(fixture, """
            {"path":"providers.openrouter-stepfun","value":{"type":"openai-compatible","options":{"baseUrl":"https://openrouter.ai/api/v1","apiKey":"sk-test","requestBody":{"provider":{"only":["stepfun"],"allow_fallbacks":false}}},"models":{"deepseek/deepseek-v4.1-flash-1214":{}},"models_only":true}}
            """);

        _ = Ok(result);
        var loaded = HarnessSettings.Load(new HarnessHome(fixture.Root));
        var provider = loaded.Providers["openrouter-stepfun"];
        Assert.Equal("openai-compatible", provider.Type);
        Assert.Equal("https://openrouter.ai/api/v1", provider.Options?.BaseUrl);
        Assert.NotNull(provider.Options?.RequestBody);
        Assert.Equal(["deepseek/deepseek-v4.1-flash-1214"], provider.Models.Keys);
        Assert.True(provider.ModelsOnly);
    }

    /** 字典键之外的属性仍必须命中 schema: provider 下的拼写错误不能被动态键规则放过。 */
    [Fact]
    public async Task Unknown_Property_Under_Dynamic_Key_Is_Rejected()
    {
        using var fixture = new SettingsToolFixture(Initial.ReplaceLineEndings("\n") + "\n");
        await fixture.ComposeAsync();
        var before = File.ReadAllText(fixture.SettingsPath);

        var result = await Set(fixture, """{"path":"providers.acme.options.typo","value":"x"}""");

        var failure = Assert.IsType<ToolExecutionResult.Failure>(result);
        Assert.Contains("unknown settings path", failure.Error.Message);
        Assert.Equal(before, File.ReadAllText(fixture.SettingsPath));
    }

    private static ToolExecutionResult.Success Ok(ToolExecutionResult result)
        => result as ToolExecutionResult.Success
           ?? throw new Xunit.Sdk.XunitException(
               $"settings_set failed: {string.Join(' ', result.Content.OfType<TextBlock>().Select(block => block.Text))}");

    private static string Result(ToolExecutionResult result)
        => Ok(result).Value.GetProperty("result").GetString() ?? "";

    private static Task<ToolExecutionResult> Set(SettingsToolFixture fixture, string arguments)
        => fixture.ExecuteAsync(Dsh.Inspection.ToolSettings.ToolName, arguments);
}
