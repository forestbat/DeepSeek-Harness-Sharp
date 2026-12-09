using StreamJsonRpc;
using System.Collections.Concurrent;
using System.Text.Json;
using Dsh.RemoteHost.Rpc;
using Dsh.RemoteHost.Share;
using Dsh.Transport;

namespace Dsh.RemoteHost;

/** host.file.* and host.fs.* requests of one connection. */
internal sealed class HostFileMethods(
    HostFileSystem files,
    HostUploads uploads,
    Func<HostShareAccessRequest, HostShareAccessGrant> authorize) : IFilesRpc
{
    public async Task<RemoteFileContent> ReadFileAsync(RemoteFilePath request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.Path, Intent: "read", DemandOrdinaryFile: true));
        var path = grant.ResolvedPath ?? request.Path;
        var bytes = await FilesFor(grant).ReadAsync(path, cancellationToken).ConfigureAwait(false);
        return new RemoteFileContent(path, Convert.ToBase64String(bytes));
    }

    public async Task<bool> WriteFileAsync(RemoteFileContent request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.Path, Intent: "write", DemandOrdinaryFile: true));
        await FilesFor(grant).WriteAsync(grant.ResolvedPath ?? request.Path, Convert.FromBase64String(request.Base64), cancellationToken).ConfigureAwait(false);
        return true;
    }

    public Task<RemoteDirectoryListing> ListDirectoryAsync(RemoteFilePath request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.Path, Intent: "read"));
        return Task.FromResult(FilesFor(grant).List(grant.ResolvedPath ?? request.Path));
    }

    public Task<RemoteFileStat> StatAsync(RemoteFilePath request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.Path, Intent: "read", FollowLastSymlink: false));
        return Task.FromResult(FilesFor(grant).Stat(grant.ResolvedPath ?? request.Path));
    }

    public Task<bool> CreateDirectoryAsync(RemoteFilePath request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.Path, Intent: "write"));
        FilesFor(grant).CreateDirectory(grant.ResolvedPath ?? request.Path);
        return Task.FromResult(true);
    }

    public Task<bool> RenameAsync(RemoteFsRename request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.From, SecondaryPath: request.To, Intent: "write", FollowLastSymlink: false));
        var target = grant.IsScoped
            ? new RemoteFsRename(grant.ResolvedPath ?? request.From, grant.ResolvedSecondaryPath ?? request.To, request.Overwrite)
            : request;
        FilesFor(grant).Rename(target);
        return Task.FromResult(true);
    }

    public Task<bool> DeleteAsync(RemoteFsDelete request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.Path, Intent: "write", FollowLastSymlink: false));
        var target = grant.ResolvedPath is { } path ? request with { Path = path } : request;
        FilesFor(grant).Delete(target);
        return Task.FromResult(true);
    }

    public async Task<RemoteFileChunk> DownloadAsync(RemoteDownloadRequest request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesRead, Path: request.Path, Intent: "read", DemandOrdinaryFile: true));
        var target = grant.ResolvedPath is { } path ? request with { Path = path } : request;
        return await FilesFor(grant).DownloadAsync(target, cancellationToken).ConfigureAwait(false);
    }

    public Task<RemoteUploadRef> BeginUploadAsync(RemoteUploadBegin request, CancellationToken cancellationToken)
    {
        var grant = authorize(new(HostShareCapabilities.FilesWrite, Path: request.Path, Intent: "write", DemandOrdinaryFile: true));
        var target = grant.ResolvedPath is { } path ? request with { Path = path } : request;
        var upload = FilesFor(grant).BeginUpload(target);
        uploads.Add(upload);
        return Task.FromResult(new RemoteUploadRef(upload.Id, HostFileSystem.TransferChunkBytes));
    }

    public async Task<long> UploadChunkAsync(RemoteUploadChunk request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.FilesWrite));
        return await uploads.Get(request.UploadId).AppendAsync(request.Offset, Convert.FromBase64String(request.Base64), cancellationToken).ConfigureAwait(false);
    }

    public async Task<RemoteFileStat> CommitUploadAsync(RemoteUploadCommit request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.FilesWrite));
        await using var upload = uploads.Take(request.UploadId);
        return await upload.CommitAsync(request.Size, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> AbortUploadAsync(RemoteUploadRef request, CancellationToken cancellationToken)
    {
        _ = authorize(new(HostShareCapabilities.FilesWrite));
        await using var upload = uploads.Take(request.UploadId);
        return true;
    }

    private HostFileSystem FilesFor(HostShareAccessGrant grant)
        => grant.ScopedPathPolicy is { } policy ? new HostFileSystem(policy) : files;
}

/** Uploads in progress on one connection; whatever is left when the connection ends is discarded with its temporary file. */
internal sealed class HostUploads : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, HostUpload> _uploads = new(StringComparer.Ordinal);

    public void Add(HostUpload upload) => _uploads[upload.Id] = upload;

    public HostUpload Get(string id)
        => _uploads.TryGetValue(id, out var upload) ? upload : throw new LocalRpcException($"unknown upload: {id}") { ErrorCode = JsonRpcException.InvalidParams };

    public HostUpload Take(string id)
        => _uploads.TryRemove(id, out var upload) ? upload : throw new LocalRpcException($"unknown upload: {id}") { ErrorCode = JsonRpcException.InvalidParams };

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _uploads.Keys)
        {
            if (_uploads.TryRemove(id, out var upload))
                await upload.DisposeAsync().ConfigureAwait(false);
        }
    }
}
