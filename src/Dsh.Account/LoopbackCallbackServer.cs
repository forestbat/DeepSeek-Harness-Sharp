using Dsh.Llm;

namespace Dsh.Account;

/** Local loopback callback listener for DeepSeek account login backed by LoopbackOAuthServer. */
public sealed class LoopbackCallbackServer : IAsyncDisposable
{
    private readonly LoopbackOAuthServer _inner = new(
        callbackPath: AccountOrigins.CallbackPath,
        requireState: true,
        successHtml: "<!doctype html><html lang=\"zh-CN\"><meta charset=\"utf-8\"><title>登录成功</title><body><p>登录成功，可以关闭此页。</p></body></html>");

    public int Port => _inner.Port;

    public string RedirectUri => _inner.RedirectUri;

    public void Start() => _inner.Start();

    public async Task<string?> WaitForCodeAsync(string expectedState, CancellationToken cancellationToken)
        => (await _inner.WaitForCallbackAsync(expectedState, cancellationToken).ConfigureAwait(false))?.Code;

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
