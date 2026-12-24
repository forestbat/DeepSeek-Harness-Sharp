namespace Dsh.Tests;

/** Shared configurable HTTP handler stub for LLM and webhook transport tests. */
internal sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
    : HttpMessageHandler
{
    public StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        : this((request, _) => respond(request))
    {
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => respond(request, cancellationToken);
}
