using System.Text.Json;
using System.Text.Json.Nodes;
using Dsh.Lsp.Analysis;

namespace Dsh.Tests;

/**
 * 假请求通道: 记录被请求的方法, 回放预设的响应。
 *
 * 没有配置的方法一律回 null, 正好对应「服务器不支持这个能力」的路径。
 */
internal sealed class TestLspRequestChannel : ILspRequestChannel
{
    private readonly Dictionary<string, JsonElement> _responses;

    public TestLspRequestChannel(params (string Method, string Json)[] responses)
        => _responses = responses.ToDictionary(
            response => response.Method,
            response => ParseJson(response.Json),
            StringComparer.Ordinal);

    /** 依次被请求的方法名: 用例用它锁住「只问该问的那几个」。 */
    public List<string> Calls { get; } = [];

    /** 最近一次请求里 context 参数的内容: 引用查询的 includeDeclaration 就挂在那里。 */
    public JsonElement? LastContext { get; private set; }

    public Task<JsonElement?> RequestAsync(
        string method,
        JsonObject? parameters,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add(method);
        if (parameters?["context"] is JsonObject context)
            LastContext = ParseJson(context.ToJsonString());
        return Task.FromResult(Response(method));
    }

    /** 预设的那份响应; 没配过的方法返回 null。 */
    public JsonElement? Response(string method)
        => _responses.TryGetValue(method, out var response) ? response : null;

    private static JsonElement ParseJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
