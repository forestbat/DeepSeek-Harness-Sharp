using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

/** Connection-local PTY RPC adapter. The connection owns subscription pumps, not PTY lifetimes. */
internal sealed class HostPtyMethods(
    IRemotePtyBackend backend,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize,
    Func<string, string, Task> attach,
    Action<string> detach,
    Action<string>? trackScopedPty = null) : IPtyRpc
{
    public async Task<RemotePtyRef> StartAsync(RemotePtyStartRequest request, CancellationToken cancellationToken)
    {
        var commandLine = request.Arguments.Count > 0 ? $"{request.FileName} {string.Join(' ', request.Arguments)}" : request.FileName;
        var grant = authorize(new(HostShareCapabilities.Shell, Path: string.IsNullOrWhiteSpace(request.Cwd) ? null : request.Cwd, CommandLine: commandLine));
        if (!grant.IsScoped)
            return new RemotePtyRef(await backend.StartPtyAsync(request, cancellationToken).ConfigureAwait(false));
        var scrubbed = HostShareGuard.BuildScrubbedPtyEnvironment(
            request.Environment?.ToDictionary(static kv => kv.Key, static kv => (string?)kv.Value));
        var id = await backend.StartScopedPtyAsync(
            request,
            grant.ResolvedPath!,
            scrubbed,
            cancellationToken).ConfigureAwait(false);
        trackScopedPty?.Invoke(id);
        return new RemotePtyRef(id);
    }

    public async Task<bool> WriteAsync(RemotePtyInput request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Shell, PtyId: request.PtyId));
        await backend.WritePtyAsync(request.PtyId, Convert.FromBase64String(request.Base64), cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> StopAsync(RemotePtyRef request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Shell, PtyId: request.PtyId));
        await backend.StopPtyAsync(request.PtyId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<bool> AttachAsync(RemotePtyAttachRequest request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Shell, PtyId: request.PtyId));
        await attach(request.SubscriptionId, request.PtyId).ConfigureAwait(false);
        return true;
    }

    public Task<bool> DetachAsync(RemoteSubscriptionRef request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Shell));
        detach(request.SubscriptionId);
        return Task.FromResult(true);
    }

    public async Task<bool> ResizeAsync(RemotePtyResize request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.Shell, PtyId: request.PtyId));
        await backend.ResizePtyAsync(request.PtyId, request.Columns, request.Rows, cancellationToken).ConfigureAwait(false);
        return true;
    }
}
