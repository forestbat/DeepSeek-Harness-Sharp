using Dsh.Llm;

namespace Dsh.Account;

/** Local loopback callback listener for DeepSeek account login backed by LoopbackOAuthServer. */
public sealed class LoopbackCallbackServer : IAsyncDisposable
{
    private readonly LoopbackOAuthServer _inner = new(callbackPath: AccountOrigins.CallbackPath, requireState: true);

    public int Port => _inner.Port;

    public string RedirectUri => _inner.RedirectUri;

    public void Start() => _inner.Start();

    public async Task<string?> WaitForCodeAsync(string expectedState, CancellationToken cancellationToken)
        => (await _inner.WaitForCallbackAsync(expectedState, cancellationToken).ConfigureAwait(false))?.Code;

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
