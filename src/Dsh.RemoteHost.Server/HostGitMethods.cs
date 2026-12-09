using Dsh.GitInspect;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;

namespace Dsh.RemoteHost;

/** host.git.* requests delegated to the configured Git domain service. */
internal sealed class HostGitMethods(HostGitService backend, Func<HostShareAccessRequest, HostShareAccessGrant> authorize) : IGitRpc
{
    public async Task<GitStatus> StatusAsync(RemoteGitRequest request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.ProjectPath, Intent: "read"));
        var target = grant.ResolvedPath is { } path ? request with { ProjectPath = path } : request;
        return await ServiceFor(grant).StatusAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitDiff> DiffAsync(RemoteGitDiffRequest request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.ProjectPath, Intent: "read"));
        var target = grant.ResolvedPath is { } path ? request with { ProjectPath = path } : request;
        return await ServiceFor(grant).DiffAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GitCommitSummary>> LogAsync(RemoteGitLogRequest request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.ProjectPath, Intent: "read"));
        var target = grant.ResolvedPath is { } path ? request with { ProjectPath = path } : request;
        return await ServiceFor(grant).LogAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GitWorktree>> ListWorktreesAsync(RemoteGitRequest request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.ProjectPath, Intent: "read"));
        var target = grant.ResolvedPath is { } path ? request with { ProjectPath = path } : request;
        return await ServiceFor(grant).ListWorktreesAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitWorktree> AddWorktreeAsync(RemoteGitWorktreeAdd request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.ProjectPath, SecondaryPath: request.Path, Intent: "write"));
        var target = grant.IsScoped
            ? request with { ProjectPath = grant.ResolvedPath ?? request.ProjectPath, Path = grant.ResolvedSecondaryPath ?? request.Path }
            : request;
        return await ServiceFor(grant).AddWorktreeAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveWorktreeAsync(RemoteGitWorktreeRemove request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.ProjectPath, SecondaryPath: request.Path, Intent: "write"));
        var target = grant.IsScoped
            ? request with { ProjectPath = grant.ResolvedPath ?? request.ProjectPath, Path = grant.ResolvedSecondaryPath ?? request.Path }
            : request;
        await ServiceFor(grant).RemoveWorktreeAsync(target, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private HostGitService ServiceFor(HostShareAccessGrant grant)
        => grant.ScopedPathPolicy is { } policy ? backend.WithPolicy(policy) : backend;
}
