using System.Net;
using System.Text;

namespace Dsh.Tests;

/** 把请求转给委托的最薄 HttpMessageHandler: 测试里替换网络的那一层。 */
internal sealed class DelegateHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

    public DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        => _respond = respond;

    /** 不关心取消令牌的调用方。 */
    public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        => _respond = (request, _) => respond(request);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => _respond(request, cancellationToken);
}

/** 固定返回一份 JSON 的端点, 并数被调用的次数。 */
internal sealed class JsonHttpHandler(string json, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls += 1;
        return Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });
    }
}

/** 数对话 POST 并记下最后一次请求体的端点: 适配器启动时还会 GET 模型清单, 那不是对话。 */
internal sealed class RecordingPostHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    private int _posts;

    public int Posts => Volatile.Read(ref _posts);
    public string? LastBody { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Interlocked.Increment(ref _posts);
        }
        return respond(request);
    }
}

/** 收下请求体并返回一段固定 SSE 的端点: 适配器测试靠它检查发出去的请求。 */
internal sealed class SseHttpHandler(string sse) : HttpMessageHandler
{
    public List<string> Bodies { get; } = [];
    /** 最后一次带请求体的请求: 没发过就是 null。 */
    public string? Body => Bodies.Count == 0 ? null : Bodies[^1];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content is not null)
            Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"{sse}\n", Encoding.UTF8, "text/event-stream"),
        };
    }
}
