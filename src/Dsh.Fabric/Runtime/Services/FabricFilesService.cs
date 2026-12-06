using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Blake3;
using Dsh.Fabric.Services;
using Dsh.Runtime;

namespace Dsh.Fabric.Runtime.Services;

/** Handles remote `files` (inline file ops) and `transfer` (resumable, BLAKE3-verified streaming) services. */
internal sealed class FabricFilesService(FabricStateStore state, FabricSecurityGuard? security = null)
{
    private readonly ConcurrentDictionary<string, JsonArray> _uploadReplay = new(StringComparer.Ordinal);

    public async Task HandleFilesAsync(string peerEndpointId, Stream stream, JsonNode body, FabricSessionLease lease)
    {
        if (body is not JsonArray req || req.Count < 2)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var op = req[0]!.GetValue<ulong>();
        try
        {
            switch (op)
            {
                case 0: await HandleStatAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                case 1: await HandleListAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                case 2: await HandleMkdirAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                case 3: await HandleReadAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                case 4: await HandleWriteAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                case 5: await HandleRenameAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                case 6: await HandleRemoveAsync(peerEndpointId, stream, req, lease.Token).ConfigureAwait(false); break;
                default: await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false); break;
            }
        }
        catch (FabricApiException error)
        {
            await SendOutcomeErrorAsync(stream, MapApiErrorToStatus(error.ErrorCode)).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.UnauthorizedStatus).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.ConflictStatus).ConfigureAwait(false);
        }
    }

    public async Task HandleTransferAsync(
        string peerEndpointId,
        string requestIdHex,
        Stream stream,
        JsonNode body,
        FabricSessionLease lease)
    {
        if (body is not JsonArray req || req.Count < 2)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        var op = req[0]!.GetValue<ulong>();
        try
        {
            switch (op)
            {
                case 0: // Download: [0, [0, pathTuple], offset, identity?]
                {
                    if (req.Count < 3 || req[1] is not JsonArray wrapped || wrapped.Count < 2)
                    {
                        await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                        return;
                    }
                    var path = await ResolveAuthorizedPathAsync(peerEndpointId, wrapped[1], write: false, "fabric_transfer", lease.Token).ConfigureAwait(false);
                    if (path is null)
                    {
                        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                            FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), lease.Token).ConfigureAwait(false);
                        return;
                    }
                    var offset = req[2]!.GetValue<ulong>();
                    var expectedIdentity = req.Count > 3 ? req[3] as JsonArray : null;
                    await StreamDownloadFileAsync(stream, path, offset, expectedIdentity, lease.Token).ConfigureAwait(false);
                    break;
                }
                case 1: // Upload: [1, [0, pathTuple], size, replaceInt]
                {
                    if (req.Count < 4 || req[1] is not JsonArray wrapped || wrapped.Count < 2)
                    {
                        await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                        return;
                    }
                    var path = await ResolveAuthorizedPathAsync(peerEndpointId, wrapped[1], write: true, "fabric_transfer", lease.Token).ConfigureAwait(false);
                    if (path is null)
                    {
                        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                            FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), lease.Token).ConfigureAwait(false);
                        return;
                    }
                    var size = req[2]!.GetValue<ulong>();
                    var replace = req[3]!.GetValue<ulong>() != 0;
                    await HandleUploadAsync(requestIdHex, stream, path, size, replace, lease.Token).ConfigureAwait(false);
                    break;
                }
                default:
                    await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
                    break;
            }
        }
        catch (FabricApiException error)
        {
            await SendOutcomeErrorAsync(stream, MapApiErrorToStatus(error.ErrorCode)).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.UnauthorizedStatus).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.ConflictStatus).ConfigureAwait(false);
        }
    }

    public static async Task StreamDownloadFileAsync(
        Stream stream,
        string fullPath,
        ulong offset,
        JsonArray? expectedIdentity,
        CancellationToken ct)
    {
        DemandSafeFile(fullPath, allowMissing: false);
        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        var size = checked((ulong)info.Length);
        var modifiedNs = checked((ulong)(info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100UL);
        if (expectedIdentity is { Count: 2 })
        {
            if (expectedIdentity[0]?.GetValue<ulong>() != size || expectedIdentity[1]?.GetValue<ulong>() != modifiedNs)
            {
                await SendOutcomeErrorAsync(stream, FabricProtocolConstants.ConflictStatus).ConfigureAwait(false);
                return;
            }
        }
        if (offset > size)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.AcceptFrame(new JsonArray(0, new JsonArray(size, modifiedNs))), ct).ConfigureAwait(false);

        await using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            FabricServiceSession.MaximumDataLength, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hasher = Hasher.New();
        var buffer = new byte[FabricServiceSession.MaximumDataLength];

        ulong hashed = 0;
        while (hashed < offset)
        {
            var chunkLen = (int)Math.Min((ulong)buffer.Length, offset - hashed);
            var n = await source.ReadAsync(buffer.AsMemory(0, chunkLen), ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("File shrank during transfer.");
            hasher.Update(buffer.AsSpan(0, n));
            hashed += (ulong)n;
        }

        ulong sent = 0;
        while (hashed + sent < size)
        {
            var chunkLen = (int)Math.Min((ulong)buffer.Length, size - hashed - sent);
            var n = await source.ReadAsync(buffer.AsMemory(0, chunkLen), ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("File shrank during transfer.");
            hasher.Update(buffer.AsSpan(0, n));
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.DataFrame(1, buffer.AsSpan(0, n)), ct).ConfigureAwait(false);
            sent += (ulong)n;
        }

        var blake3 = hasher.Finalize().ToString();
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(sent, size, new JsonObject { ["$bytes"] = blake3 })), ct).ConfigureAwait(false);
    }

    private async Task HandleUploadAsync(
        string requestIdHex,
        Stream stream,
        string targetPath,
        ulong size,
        bool replace,
        CancellationToken ct)
    {
        if (_uploadReplay.TryGetValue(requestIdHex, out var cached))
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.OutcomeOkFrame(cached.DeepClone()), ct).ConfigureAwait(false);
            return;
        }

        DemandSafeFile(targetPath, allowMissing: true);
        if (!replace && File.Exists(targetPath))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.ConflictStatus).ConfigureAwait(false);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        var tempPath = $"{targetPath}.upload-{Guid.NewGuid():N}";
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.AcceptFrame(new JsonArray(1)), ct).ConfigureAwait(false);

        using var hasher = Hasher.New();
        ulong received = 0;
        string? expectedHash = null;

        try
        {
            await using (var sink = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                FabricServiceSession.MaximumDataLength, FileOptions.Asynchronous))
            {
                var sawEnd = false;
                while (true)
                {
                    var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, ct).ConfigureAwait(false)
                        ?? throw new EndOfStreamException("Upload interrupted before terminal verification.");
                    if (frame.Kind == FabricFrameKind.Cancel)
                    {
                        await SendOutcomeErrorAsync(stream, FabricProtocolConstants.CancelledStatus).ConfigureAwait(false);
                        return;
                    }
                    if (frame.Kind == FabricFrameKind.Data && frame.Channel == 0 && !sawEnd)
                    {
                        received += (ulong)frame.Data.Length;
                        if (received > size)
                        {
                            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.TooLargeStatus).ConfigureAwait(false);
                            return;
                        }
                        hasher.Update(frame.Data.Span);
                        await sink.WriteAsync(frame.Data, ct).ConfigureAwait(false);
                    }
                    else if (frame.Kind == FabricFrameKind.End && frame.Channel == 0)
                    {
                        sawEnd = true;
                    }
                    else if (frame.Kind == FabricFrameKind.Control && sawEnd)
                    {
                        var ctrl = frame.DecodeCbor() as JsonArray;
                        expectedHash = ctrl is { Count: 2 } ? ctrl[1]?["$bytes"]?.GetValue<string>() : null;
                        break;
                    }
                }
                await sink.FlushAsync(ct).ConfigureAwait(false);
                sink.Flush(flushToDisk: true);
            }

            var actualHash = hasher.Finalize().ToString();
            if (received != size || expectedHash is null || !string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            {
                await SendOutcomeErrorAsync(stream, FabricProtocolConstants.IntegrityMismatchStatus).ConfigureAwait(false);
                return;
            }

            File.Move(tempPath, targetPath, overwrite: replace);
            var outcome = new JsonArray(received, size, new JsonObject { ["$bytes"] = actualHash });
            _uploadReplay[requestIdHex] = (JsonArray)outcome.DeepClone();
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.OutcomeOkFrame(outcome), ct).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(tempPath))
                try { File.Delete(tempPath); } catch { }
        }
    }

    private async Task HandleStatAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        var path = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: false, "fabric_files", ct).ConfigureAwait(false);
        if (path is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        DemandSafeEntry(path);
        JsonArray statTuple;
        if (Directory.Exists(path))
        {
            var info = new DirectoryInfo(path);
            var ns = checked((ulong)(info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100UL);
            statTuple = new JsonArray(1, 0UL, ns);
        }
        else if (File.Exists(path))
        {
            var info = new FileInfo(path);
            var ns = checked((ulong)(info.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100UL);
            statTuple = new JsonArray(0, checked((ulong)info.Length), ns);
        }
        else
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeOkFrame(new JsonArray(0, statTuple)), ct).ConfigureAwait(false);
    }

    private async Task HandleListAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        var path = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: false, "fabric_files", ct).ConfigureAwait(false);
        if (path is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        if (!Directory.Exists(path))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        var entries = new JsonArray();
        foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            var isDir = entry is DirectoryInfo;
            var size = entry is FileInfo fi ? checked((ulong)fi.Length) : 0UL;
            var ns = checked((ulong)(entry.LastWriteTimeUtc - DateTime.UnixEpoch).Ticks * 100UL);
            entries.Add(new JsonArray(entry.Name, isDir ? 1 : 0, size, ns));
        }
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeOkFrame(new JsonArray(1, entries, null)), ct).ConfigureAwait(false);
    }

    private async Task HandleMkdirAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        var path = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: true, "fabric_files", ct).ConfigureAwait(false);
        if (path is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        Directory.CreateDirectory(path);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeOkFrame(new JsonArray()), ct).ConfigureAwait(false);
    }

    private async Task HandleReadAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        var path = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: false, "fabric_files", ct).ConfigureAwait(false);
        if (path is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        DemandSafeFile(path, allowMissing: false);
        if (!File.Exists(path))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        var offset = req.Count > 2 ? FabricProtocolConstants.ReadUInt64(req[2]) : 0UL;
        var rawLength = req.Count > 3 ? FabricProtocolConstants.ReadUInt64(req[3]) : (ulong)FabricServiceRequests.MaximumInlineFileBytes;
        var length = (uint)Math.Min(rawLength, (ulong)FabricServiceRequests.MaximumInlineFileBytes);

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16_384, FileOptions.Asynchronous);
        var fileLen = checked((ulong)file.Length);
        if (offset < fileLen)
            file.Seek(checked((long)offset), SeekOrigin.Begin);
        var toRead = offset >= fileLen ? 0 : (int)Math.Min(length, fileLen - offset);
        var buf = new byte[toRead];
        var read = 0;
        while (read < toRead)
        {
            var n = await file.ReadAsync(buf.AsMemory(read, toRead - read), ct).ConfigureAwait(false);
            if (n == 0)
                break;
            read += n;
        }
        if (read > 0)
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.DataFrame(1, buf.AsSpan(0, read)), ct).ConfigureAwait(false);
        var eof = offset + (ulong)read >= fileLen;
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(2, (ulong)read, eof)), ct).ConfigureAwait(false);
    }

    private async Task HandleWriteAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        var path = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: true, "fabric_files", ct).ConfigureAwait(false);
        if (path is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var replace = req.Count > 2 && FabricProtocolConstants.ReadUInt64(req[2]) != 0;
        var expected = req.Count > 3 ? FabricProtocolConstants.ReadUInt64(req[3]) : 0UL;
        if (expected > (ulong)FabricServiceRequests.MaximumInlineFileBytes)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.TooLargeStatus).ConfigureAwait(false);
            return;
        }
        DemandSafeFile(path, allowMissing: true);
        if (!replace && File.Exists(path))
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.ConflictStatus).ConfigureAwait(false);
            return;
        }

        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        while (true)
        {
            var frame = await FabricLengthPrefixedFrame.TryReadServiceFrameAsync(stream, ct).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Write stream closed unexpectedly.");
            if (frame.Kind == FabricFrameKind.Cancel)
            {
                await SendOutcomeErrorAsync(stream, FabricProtocolConstants.CancelledStatus).ConfigureAwait(false);
                return;
            }
            if (frame.Kind == FabricFrameKind.Data && frame.Channel == 0)
            {
                if (buffer.Length + frame.Data.Length > FabricServiceRequests.MaximumInlineFileBytes)
                {
                    await SendOutcomeErrorAsync(stream, FabricProtocolConstants.TooLargeStatus).ConfigureAwait(false);
                    return;
                }
                await buffer.WriteAsync(frame.Data, ct).ConfigureAwait(false);
            }
            else if (frame.Kind == FabricFrameKind.End && frame.Channel == 0)
            {
                break;
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = $"{path}.tmp-{Guid.NewGuid():N}";
        await File.WriteAllBytesAsync(tmp, buffer.ToArray(), ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: replace);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
            FabricProtocolConstants.OutcomeOkFrame(new JsonArray(3, (ulong)buffer.Length)), ct).ConfigureAwait(false);
    }

    private async Task HandleRenameAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        if (req.Count < 4)
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.InvalidInputStatus).ConfigureAwait(false);
            return;
        }
        var from = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: true, "fabric_files", ct).ConfigureAwait(false);
        var to = await ResolveAuthorizedPathAsync(peerEndpointId, req[2], write: true, "fabric_files", ct).ConfigureAwait(false);
        if (from is null || to is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var replace = req[3]?.GetValue<bool>() ?? false;
        DemandSafeEntry(from);
        DemandSafeFile(to, allowMissing: true);
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (Directory.Exists(from))
            Directory.Move(from, to);
        else
            File.Move(from, to, overwrite: replace);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeOkFrame(new JsonArray()), ct).ConfigureAwait(false);
    }

    private async Task HandleRemoveAsync(string peerEndpointId, Stream stream, JsonArray req, CancellationToken ct)
    {
        var path = await ResolveAuthorizedPathAsync(peerEndpointId, req[1], write: true, "fabric_files", ct).ConfigureAwait(false);
        if (path is null)
        {
            await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream,
                FabricProtocolConstants.RejectFrame(FabricProtocolConstants.UnauthorizedStatus), ct).ConfigureAwait(false);
            return;
        }
        var recursive = req.Count > 2 && (req[2]?.GetValue<bool>() ?? false);
        DemandSafeEntry(path);
        if (Directory.Exists(path))
            Directory.Delete(path, recursive);
        else if (File.Exists(path))
            File.Delete(path);
        else
        {
            await SendOutcomeErrorAsync(stream, FabricProtocolConstants.NotFoundStatus).ConfigureAwait(false);
            return;
        }
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.AcceptFrame(), ct).ConfigureAwait(false);
        await FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeOkFrame(new JsonArray()), ct).ConfigureAwait(false);
    }

    private async Task<string?> ResolveAuthorizedPathAsync(string peerEndpointId, JsonNode? pathNode, bool write, string toolName, CancellationToken ct)
    {
        if (pathNode is not JsonArray pair || pair.Count != 2 || pair[1] is not JsonArray comps)
            throw new FabricApiException("invalid_request", "Invalid Fabric path tuple.");

        var rootName = pair[0]?.GetValue<string>() ?? throw new FabricApiException("invalid_request");
        var capability = write ? "files_write" : "files_read";
        var exposures = await state.GetAuthorizedExposuresAsync(peerEndpointId, capability, "files_root", ct).ConfigureAwait(false);
        var match = exposures.FirstOrDefault(e => e.Root == rootName && (!write || e.Access == "read_write"));
        if (match?.Path is null)
            return null;

        var rootFull = Path.GetFullPath(match.Path);
        DemandNoReparseChain(rootFull);

        var current = rootFull;
        foreach (var compNode in comps)
        {
            var segment = compNode?.GetValue<string>() ?? throw new FabricApiException("invalid_request");
            if (segment is "" or "." or ".." || segment.Contains('/') || segment.Contains('\\') || segment.Contains('\0'))
                throw new FabricApiException("invalid_request", "Unsafe path segment.");
            current = Path.GetFullPath(Path.Combine(current, segment));
            if (!IsInsideRoot(rootFull, current))
                throw new FabricApiException("unauthorized", "Path escapes root boundary.");
            if (File.Exists(current) || Directory.Exists(current))
                DemandNoReparseChain(current);
        }
        security?.DemandFilePathAllowed(toolName, current, write);
        return current;
    }

    private static bool IsInsideRoot(string rootFull, string candidate)
    {
        var prefix = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return string.Equals(rootFull, candidate, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
               || candidate.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static void DemandSafeFile(string path, bool allowMissing)
    {
        FilePathAccess.DemandOrdinaryFile(path, allowMissing);
        DemandSafeEntry(path);
    }

    private static void DemandSafeEntry(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            DemandNoReparseChain(path);
    }

    private static void DemandNoReparseChain(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("Symbolic links and reparse points are not allowed.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }

    private static byte MapApiErrorToStatus(string code) => code switch
    {
        "unauthorized" => FabricProtocolConstants.UnauthorizedStatus,
        "not_found" => FabricProtocolConstants.NotFoundStatus,
        "conflict" => FabricProtocolConstants.ConflictStatus,
        _ => FabricProtocolConstants.InvalidInputStatus,
    };

    private static Task SendOutcomeErrorAsync(Stream stream, byte status)
        => FabricLengthPrefixedFrame.WriteServiceFrameAsync(stream, FabricProtocolConstants.OutcomeErrorFrame(status), CancellationToken.None);
}
