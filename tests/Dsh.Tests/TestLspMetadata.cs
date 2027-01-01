using System.Text.Json.Nodes;

namespace Dsh.Tests;

/**
 * metadata 的形状契约: "还在算"、"答不出"、"被截断"与"确实没有"必须是四个不同的答案。
 *
 * 这里是断言助手, 不是断言宿主: 各条用例来自不同的修复, 各自保留, 只有形状的读法共用一套。
 */
internal static class TestLspMetadata
{
    /** 没有 pending、没有失败、也没被截断: 四个状态字段各自归位。 */
    public static void AssertComplete(JsonNode metadata)
    {
        Assert.False(metadata["partial"]!.GetValue<bool>());
        Assert.Null(metadata["pending"]);
        Assert.False(metadata["truncated"]!.GetValue<bool>());
        Assert.Null(metadata["missing"]);
    }

    /** 还在算: pending 与 missing 报同一个原因, 并且算作 partial。 */
    public static void AssertPending(JsonNode metadata, string pending)
    {
        Assert.True(metadata["partial"]!.GetValue<bool>());
        Assert.Equal(pending, metadata["pending"]!.GetValue<string>());
        Assert.Equal(pending, metadata["missing"]!.GetValue<string>());
    }
}
