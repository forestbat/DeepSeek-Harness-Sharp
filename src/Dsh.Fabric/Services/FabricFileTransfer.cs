using Blake3;
using Dsh.Runtime;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dsh.Fabric.Services;

public readonly record struct FabricTransferProgress(ulong Completed, ulong Total);
public readonly record struct FabricTransferResult(ulong Bytes, ulong Size, string Blake3);

/// <summary>Bounded, verified file transfers with durable download identity and explicit overwrite.</summary>
public static class FabricFileTransfer
{
    public const string PartialFileSuffix = ".dsh-fabric-part";
    private sealed record DownloadIdentity(string Endpoint, string Path, ulong Size, ulong ModifiedNanoseconds);

    public static async Task<FabricTransferResult> UploadAsync(FabricClient client, string endpoint,
        string remotePath, string localPath, string requestId, bool replace = false,
        IProgress<FabricTransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        DemandTransferFile(localPath, allowMissing: false);
        await using var source = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            FabricServiceSession.MaximumDataLength, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = checked((ulong)source.Length);
        using var hasher = Hasher.New();
        await using var session = await FabricServiceSession.OpenAsync(client, endpoint, "transfer", requestId,
            FabricServiceRequests.Upload(remotePath, size, replace), cancellationToken);
        var first = await session.ReadAsync(cancellationToken);
        if (first.Kind == FabricFrameKind.Outcome)
        {
            await HashPrefixAsync(source, hasher, cancellationToken);
            var replayed = DecodeResult(first);
            if (replayed.Size != size || replayed.Bytes != size || replayed.Blake3 != hasher.Finalize().ToString())
                throw new FabricServiceException(32, false, "Upload replay does not match the selected source content.");
            return replayed;
        }
        var accepted = first.DecodeCbor() as JsonArray;
        if (accepted is not { Count: 1 } || accepted[0]!.GetValue<ulong>() != 1)
            throw new InvalidDataException("Expected upload admission.");
        await SendUploadAsync(session, source, size, hasher, progress, cancellationToken);
        await session.EndAsync(cancellationToken: cancellationToken);
        var expectedHash = hasher.Finalize().ToString();
        await session.ControlAsync(new JsonArray(0, new JsonObject { ["$bytes"] = expectedHash }), cancellationToken);
        var terminal = await session.ReadAsync(cancellationToken);
        var result = DecodeResult(terminal);
        if (result.Bytes != size || result.Size != size || result.Blake3 != expectedHash)
            throw new FabricServiceException(32, false, "Uploaded content failed its integrity check.");
        return result;
    }

    private static async Task SendUploadAsync(FabricServiceSession session, FileStream source, ulong size,
        Hasher hasher, IProgress<FabricTransferProgress>? progress, CancellationToken cancellationToken)
    {
        var buffer = new byte[FabricServiceSession.MaximumDataLength];
        ulong sent = 0;
        while (sent < size)
        {
            var length = (int)Math.Min((ulong)buffer.Length, size - sent);
            var count = await source.ReadAsync(buffer.AsMemory(0, length), cancellationToken);
            if (count == 0) throw new EndOfStreamException("Upload source became shorter.");
            hasher.Update(buffer.AsSpan(0, count));
            await session.SendDataAsync(0, buffer.AsMemory(0, count), cancellationToken);
            sent += (ulong)count;
            progress?.Report(new FabricTransferProgress(sent, size));
        }
        if (source.Length != (long)size) throw new IOException("Upload source changed size.");
    }

    public static Task<FabricTransferResult> DownloadAsync(FabricClient client, string endpoint,
        string remotePath, string localPath, string requestId, bool replace = false, bool resume = true,
        IProgress<FabricTransferProgress>? progress = null, CancellationToken cancellationToken = default)
        => DownloadCoreAsync(client, endpoint, "transfer", remotePath, localPath, requestId, replace, resume,
            (offset, identity) => FabricServiceRequests.Download(remotePath, offset, identity), progress, cancellationToken);

    public static Task<FabricTransferResult> DownloadArtifactAsync(FabricClient client, string endpoint,
        string agent, string task, string name, string localPath, string requestId, bool replace = false, bool resume = true,
        IProgress<FabricTransferProgress>? progress = null, CancellationToken cancellationToken = default)
        => DownloadCoreAsync(client, endpoint, "agent", $"artifact:{agent}/{task}/{name}", localPath, requestId, replace, resume,
            (offset, identity) => FabricServiceRequests.AgentArtifact(agent, task, name, offset, identity), progress, cancellationToken);

    private static async Task<FabricTransferResult> DownloadCoreAsync(FabricClient client, string endpoint,
        string service, string sourceKey, string localPath, string requestId, bool replace, bool resume,
        Func<ulong, JsonArray?, JsonNode> request, IProgress<FabricTransferProgress>? progress, CancellationToken cancellationToken)
    {
        var destination = Path.GetFullPath(localPath);
        DemandTransferFile(destination, allowMissing: true);
        if (!replace && File.Exists(destination)) throw new IOException("Download destination already exists.");
        var part = $"{destination}{PartialFileSuffix}";
        var metadata = $"{part}.meta";
        foreach (var path in new[] { part, metadata, $"{metadata}.new", $"{part}.lock" })
            DemandTransferFile(path, allowMissing: true);
        await using var lease = new FileStream($"{part}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var identity = await ReadIdentityAsync(metadata, endpoint, sourceKey, resume, cancellationToken);
        await using var sink = new FileStream(part, identity is null ? FileMode.OpenOrCreate : FileMode.Open,
            FileAccess.ReadWrite, FileShare.None, FabricServiceSession.MaximumDataLength, FileOptions.Asynchronous);
        if (identity is null && sink.Length != 0) throw new IOException("Partial download has no source identity.");
        var offset = checked((ulong)sink.Length);
        if (identity is not null && offset > identity.Size) throw new InvalidDataException("Partial download exceeds its source identity.");
        using var hasher = Hasher.New();
        await HashPrefixAsync(sink, hasher, cancellationToken);
        var sourceIdentity = identity is null ? null : new JsonArray(identity.Size, identity.ModifiedNanoseconds);
        await using var session = await FabricServiceSession.OpenAsync(client, endpoint, service, requestId,
            request(offset, sourceIdentity), cancellationToken);
        var first = await session.ReadAsync(cancellationToken);
        var acceptedIdentity = DecodeIdentity(first, endpoint, sourceKey);
        if (identity is not null && acceptedIdentity != identity)
            throw new InvalidDataException("Download admission changed the resumed source identity.");
        identity = acceptedIdentity;
        await PersistIdentityAsync(metadata, identity, cancellationToken);
        var result = await ReceiveDownloadAsync(session, sink, hasher, offset, identity.Size, progress, cancellationToken);
        await sink.FlushAsync(cancellationToken);
        sink.Flush(flushToDisk: true);
        await sink.DisposeAsync();
        DemandTransferFile(part, allowMissing: false);
        DemandTransferFile(destination, allowMissing: true);
        File.Move(part, destination, replace);
        File.Delete(metadata);
        return result;
    }

    private static void DemandTransferFile(string path, bool allowMissing)
    {
        FilePathAccess.DemandOrdinaryFile(path, allowMissing);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException("Transfer files and sidecars cannot be symbolic links or reparse points.");
        }
        catch (FileNotFoundException) when (allowMissing) { }
        catch (DirectoryNotFoundException) when (allowMissing) { }
    }

    private static async Task<DownloadIdentity?> ReadIdentityAsync(string metadata, string endpoint,
        string path, bool resume, CancellationToken cancellationToken)
    {
        if (!File.Exists(metadata)) return null;
        DemandTransferFile(metadata, allowMissing: false);
        if (!resume) throw new IOException("A previous download exists; choose another destination or resume it.");
        await using var source = File.OpenRead(metadata);
        using var document = await JsonDocument.ParseAsync(source, cancellationToken: cancellationToken);
        var identity = DecodeIdentity(document.RootElement)
            ?? throw new InvalidDataException("Invalid partial download identity.");
        if (identity.Endpoint != endpoint || identity.Path != path)
            throw new InvalidDataException("The partial download belongs to another source.");
        return identity;
    }

    private static DownloadIdentity? DecodeIdentity(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid partial download identity.");
        string? endpoint = null, path = null;
        ulong size = 0, modified = 0;
        foreach (var property in value.EnumerateObject())
        {
            switch (property.Name)
            {
                case nameof(DownloadIdentity.Endpoint): endpoint = property.Value.GetString(); break;
                case nameof(DownloadIdentity.Path): path = property.Value.GetString(); break;
                case nameof(DownloadIdentity.Size): size = property.Value.GetUInt64(); break;
                case nameof(DownloadIdentity.ModifiedNanoseconds): modified = property.Value.GetUInt64(); break;
            }
        }
        return new DownloadIdentity(endpoint!, path!, size, modified);
    }

    private static async Task HashPrefixAsync(FileStream source, Hasher hasher, CancellationToken cancellationToken)
    {
        var buffer = new byte[FabricServiceSession.MaximumDataLength];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) != 0) hasher.Update(buffer.AsSpan(0, read));
    }

    private static DownloadIdentity DecodeIdentity(FabricServiceFrame frame, string endpoint, string path)
    {
        if (frame.Kind != FabricFrameKind.Accept || frame.DecodeCbor() is not JsonArray { Count: 2 } accept
            || accept[0]!.GetValue<ulong>() != 0 || accept[1] is not JsonArray { Count: 2 } identity)
            throw new InvalidDataException("Expected download admission and content identity.");
        return new DownloadIdentity(endpoint, path, identity[0]!.GetValue<ulong>(), identity[1]!.GetValue<ulong>());
    }

    private static async Task PersistIdentityAsync(string path, DownloadIdentity identity, CancellationToken cancellationToken)
    {
        DemandTransferFile(path, allowMissing: true);
        DemandTransferFile($"{path}.new", allowMissing: true);
        await using (var file = new FileStream($"{path}.new", FileMode.Create, FileAccess.Write, FileShare.None,
            4096, FileOptions.Asynchronous))
        {
            using var writer = new Utf8JsonWriter(file);
            new JsonObject
            {
                [nameof(identity.Endpoint)] = identity.Endpoint,
                [nameof(identity.Path)] = identity.Path,
                [nameof(identity.Size)] = identity.Size,
                [nameof(identity.ModifiedNanoseconds)] = identity.ModifiedNanoseconds,
            }.WriteTo(writer);
            await writer.FlushAsync(cancellationToken);
            await file.FlushAsync(cancellationToken);
            file.Flush(flushToDisk: true);
        }
        File.Move($"{path}.new", path, overwrite: true);
    }

    private static async Task<FabricTransferResult> ReceiveDownloadAsync(FabricServiceSession session, FileStream sink,
        Hasher hasher, ulong offset, ulong size, IProgress<FabricTransferProgress>? progress, CancellationToken cancellationToken)
    {
        ulong received = 0;
        while (true)
        {
            var frame = await session.ReadAsync(cancellationToken);
            if (frame.Kind == FabricFrameKind.Outcome)
            {
                var result = DecodeResult(frame);
                if (result.Bytes != received || result.Size != size || offset + received != size || result.Blake3 != hasher.Finalize().ToString())
                    throw new FabricServiceException(32, false, "Downloaded content failed its integrity check.");
                return result;
            }
            if (frame.Kind != FabricFrameKind.Data || frame.Channel != 1 || (ulong)frame.Data.Length > size - offset - received)
                throw new InvalidDataException("Unexpected download content frame.");
            await sink.WriteAsync(frame.Data, cancellationToken);
            hasher.Update(frame.Data.Span);
            received += (ulong)frame.Data.Length;
            progress?.Report(new FabricTransferProgress(offset + received, size));
        }
    }

    public static FabricTransferResult DecodeResult(FabricServiceFrame frame)
    {
        if (frame.Kind != FabricFrameKind.Outcome || frame.DecodeCbor() is not JsonObject envelope
            || envelope["0"]!.GetValue<ulong>() != 0 || envelope["1"] is not JsonArray { Count: 3 } result)
            throw new InvalidDataException("Expected a successful transfer outcome.");
        var hash = result[2]?["$bytes"]?.GetValue<string>() ?? throw new InvalidDataException("Missing transfer hash.");
        if (hash.Length != 64) throw new InvalidDataException("Invalid transfer hash length.");
        return new FabricTransferResult(result[0]!.GetValue<ulong>(), result[1]!.GetValue<ulong>(), hash);
    }
}
