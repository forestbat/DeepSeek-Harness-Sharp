using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Dsh.RemoteHost.Share;

public static class HostShareServiceNames
{
    public const string Files = "files";
    public const string Transfer = "transfer";
    public const string Exec = "exec";
    public const string Shell = "shell";
    public const string Proxy = "proxy";
    public const string Process = "process";
    public const string Agent = "agent";
    public const string Service = "service";
}

public static class HostShareErrorCodes
{
    public const string Unauthorized = "unauthorized";
    public const string NotFound = "not_found";
    public const string InvalidArgument = "invalid_argument";
    public const string Timeout = "timeout";
    public const string Io = "io";
    public const string Error = "error";
}

internal static class HostShareFraming
{
    public const int MaxControlFrameBytes = 8 * 1024 * 1024;
    public const int DefaultTransferChunkBytes = 64 * 1024;
    public const int MaxTransferChunkBytes = 512 * 1024;
    public const byte TagData = 1;
    public const byte TagControl = 2;
    public const byte TagClose = 3;
    public const byte TagExit = 4;

    public static string StreamMetadata(string spaceId, string service) => $"space:{spaceId}\nservice:{service}";

    public static string? ParseServiceName(ReadOnlySpan<byte> metadata)
    {
        var text = System.Text.Encoding.UTF8.GetString(metadata);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (line.StartsWith("service:", StringComparison.Ordinal))
                return line["service:".Length..].Trim();
        }
        return null;
    }

    public static async Task WriteJsonAsync<T>(
        Stream stream, T value, JsonTypeInfo<T> typeInfo, SemaphoreSlim? writeGate = null, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        await WriteFrameAsync(stream, json, writeGate, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<T?> ReadJsonAsync<T>(
        Stream stream, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default) where T : class
    {
        var payload = await ReadFrameAsync(stream, MaxControlFrameBytes, cancellationToken).ConfigureAwait(false);
        return payload is null ? null : JsonSerializer.Deserialize(payload, typeInfo);
    }

    public static async Task WriteFrameAsync(
        Stream stream, ReadOnlyMemory<byte> payload, SemaphoreSlim? writeGate = null, CancellationToken cancellationToken = default)
    {
        if (payload.Length > MaxControlFrameBytes)
            throw new InvalidOperationException($"Frame payload exceeds {MaxControlFrameBytes} bytes.");
        if (writeGate is not null) await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var header = ArrayPool<byte>.Shared.Rent(4);
            try
            {
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), payload.Length);
                await stream.WriteAsync(header.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(header); }
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally { writeGate?.Release(); }
    }

    public static async Task<byte[]?> ReadFrameAsync(Stream stream, int maxBytes, CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        var headerRead = await ReadPrefixAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0) return null;
        if (headerRead < 4) throw new EndOfStreamException("Truncated HostShare service frame header.");
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length < 0 || length > maxBytes)
            throw new IOException($"Invalid HostShare service frame length {length}.");
        var buffer = new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer;
    }

    public static async Task WriteTaggedFrameAsync(
        Stream stream, byte tag, ReadOnlyMemory<byte> payload, SemaphoreSlim? writeGate = null, CancellationToken cancellationToken = default)
    {
        if (payload.Length > MaxControlFrameBytes)
            throw new InvalidOperationException($"Tagged frame payload exceeds {MaxControlFrameBytes} bytes.");
        if (writeGate is not null) await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var header = ArrayPool<byte>.Shared.Rent(5);
            try
            {
                header[0] = tag;
                BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1, 4), payload.Length);
                await stream.WriteAsync(header.AsMemory(0, 5), cancellationToken).ConfigureAwait(false);
            }
            finally { ArrayPool<byte>.Shared.Return(header); }
            if (!payload.IsEmpty)
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
        finally { writeGate?.Release(); }
    }

    public static async Task<(byte Tag, byte[] Payload)?> ReadTaggedFrameAsync(
        Stream stream, int maxBytes, CancellationToken cancellationToken = default)
    {
        var header = new byte[5];
        var headerRead = await ReadPrefixAsync(stream, header, cancellationToken).ConfigureAwait(false);
        if (headerRead == 0) return null;
        if (headerRead < 5) throw new EndOfStreamException("Truncated HostShare tagged frame header.");
        var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        if (length < 0 || length > maxBytes)
            throw new IOException($"Invalid HostShare tagged frame length {length}.");
        var buffer = new byte[length];
        if (length > 0) await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        return (header[0], buffer);
    }

    public static Exception MapFailure(string? code, string? message)
    {
        var text = message ?? "Host share service request failed.";
        return code switch
        {
            HostShareErrorCodes.Unauthorized => new UnauthorizedAccessException(text),
            HostShareErrorCodes.NotFound => new FileNotFoundException(text),
            HostShareErrorCodes.InvalidArgument => new ArgumentException(text),
            HostShareErrorCodes.Timeout => new TimeoutException(text),
            HostShareErrorCodes.Io => new IOException(text),
            _ => new InvalidOperationException(text),
        };
    }

    public static string ClassifyException(Exception error) => error switch
    {
        UnauthorizedAccessException => HostShareErrorCodes.Unauthorized,
        FileNotFoundException or DirectoryNotFoundException => HostShareErrorCodes.NotFound,
        ArgumentException => HostShareErrorCodes.InvalidArgument,
        TimeoutException => HostShareErrorCodes.Timeout,
        NotSupportedException or IOException => HostShareErrorCodes.Io,
        _ => HostShareErrorCodes.Error,
    };

    private static async Task<int> ReadPrefixAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}

public sealed record HostSharePathPermissionArgs([property: JsonPropertyName("path")] string Path);
public sealed record HostShareCommandPermissionArgs([property: JsonPropertyName("command")] string Command);

public sealed record HostShareFileRequest(
    string Op, string Path, string? TextContent = null, string? Base64Content = null,
    int? MaxBytes = null, bool Recursive = false, bool Overwrite = true);

public sealed record HostShareFileEntry(string Name, string FullPath, bool IsDirectory, long Size, long ModifiedAtUnixMs);
public sealed record HostShareFileStat(string Path, bool Exists, bool IsDirectory = false, bool IsSymlink = false, long Size = 0, long ModifiedAtUnixMs = 0);
public sealed record HostShareFileResponse(
    bool Ok, string? ErrorCode = null, string? Error = null, string? Path = null, string? Parent = null,
    IReadOnlyList<HostShareFileEntry>? Entries = null, HostShareFileStat? Stat = null,
    string? TextContent = null, string? Base64Content = null, long? BytesWritten = null);

public sealed record HostShareTransferRequest(string Op, string Path, bool Overwrite = false, int? ChunkSize = null);
public sealed record HostShareTransferResponse(bool Ok, string? ErrorCode = null, string? Error = null, string? Path = null, long TotalBytes = 0);

public sealed record HostShareExecRequest(string Command, string? Workdir = null, int? TimeoutMs = null, IReadOnlyDictionary<string, string?>? Env = null);
public sealed record HostShareExecResponse(bool Ok, string? ErrorCode = null, string? Error = null, int? ExitCode = null, bool TimedOut = false, string Stdout = "", string Stderr = "");

public sealed record HostShareShellOpenRequest(string? Command = null, IReadOnlyList<string>? Arguments = null, string? Workdir = null, int Columns = 80, int Rows = 24, IReadOnlyDictionary<string, string?>? Env = null);
public sealed record HostShareShellOpenResponse(bool Ok, string? ErrorCode = null, string? Error = null, string? PtyId = null);
public sealed record HostShareShellResize(int Rows, int Columns);
public sealed record HostShareShellExit(int? ExitCode);

public sealed record HostShareProxyRequest(string Host, int Port);
public sealed record HostShareProxyResponse(bool Ok, string? ErrorCode = null, string? Error = null, string? ConnectedEndpoint = null);

public sealed record HostShareProcessRequest(
    string Op, string? ProcessId = null, string? Command = null, IReadOnlyList<string>? Arguments = null,
    string? Workdir = null, IReadOnlyDictionary<string, string?>? Env = null, int? TailLines = null);

public sealed record HostShareProcessInfo(
    string ProcessId, string SpaceId, string Command, string Workdir, string Status, int? ExitCode, long StartedAtUnixMs, long? ExitedAtUnixMs = null);

public sealed record HostShareProcessResponse(
    bool Ok, string? ErrorCode = null, string? Error = null,
    HostShareProcessInfo? Process = null, IReadOnlyList<HostShareProcessInfo>? Processes = null, string? Stdout = null, string? Stderr = null);

public sealed record HostShareAgentRequest(string Op, string? TaskId = null, string? Prompt = null, string? Workdir = null, string? SessionId = null);
public sealed record HostShareAgentTaskInfo(
    string TaskId, string SpaceId, string Status, string? Output = null, string? Error = null, long StartedAtUnixMs = 0, long? FinishedAtUnixMs = null);

public sealed record HostShareAgentResponse(
    bool Ok, string? ErrorCode = null, string? Error = null,
    HostShareAgentTaskInfo? Task = null, IReadOnlyList<HostShareAgentTaskInfo>? Tasks = null);

public sealed record HostShareServiceRequest(string Op, string? Name = null, string? Description = null, string? Endpoint = null, string? ArgumentsJson = null);
public sealed record HostShareHostedServiceInfo(string Name, string? Description, string? SpaceId, string OwnerNodeId, string? Endpoint = null, bool HasHandler = false);
public sealed record HostShareServiceResponse(
    bool Ok, string? ErrorCode = null, string? Error = null,
    HostShareHostedServiceInfo? Service = null, IReadOnlyList<HostShareHostedServiceInfo>? Services = null, string? Result = null);

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(HostSharePathPermissionArgs))]
[JsonSerializable(typeof(HostShareCommandPermissionArgs))]
[JsonSerializable(typeof(HostShareFileRequest))]
[JsonSerializable(typeof(HostShareFileEntry))]
[JsonSerializable(typeof(IReadOnlyList<HostShareFileEntry>))]
[JsonSerializable(typeof(HostShareFileStat))]
[JsonSerializable(typeof(HostShareFileResponse))]
[JsonSerializable(typeof(HostShareTransferRequest))]
[JsonSerializable(typeof(HostShareTransferResponse))]
[JsonSerializable(typeof(HostShareExecRequest))]
[JsonSerializable(typeof(HostShareExecResponse))]
[JsonSerializable(typeof(HostShareShellOpenRequest))]
[JsonSerializable(typeof(HostShareShellOpenResponse))]
[JsonSerializable(typeof(HostShareShellResize))]
[JsonSerializable(typeof(HostShareShellExit))]
[JsonSerializable(typeof(HostShareProxyRequest))]
[JsonSerializable(typeof(HostShareProxyResponse))]
[JsonSerializable(typeof(HostShareProcessRequest))]
[JsonSerializable(typeof(HostShareProcessInfo))]
[JsonSerializable(typeof(IReadOnlyList<HostShareProcessInfo>))]
[JsonSerializable(typeof(HostShareProcessResponse))]
[JsonSerializable(typeof(HostShareAgentRequest))]
[JsonSerializable(typeof(HostShareAgentTaskInfo))]
[JsonSerializable(typeof(IReadOnlyList<HostShareAgentTaskInfo>))]
[JsonSerializable(typeof(HostShareAgentResponse))]
[JsonSerializable(typeof(HostShareServiceRequest))]
[JsonSerializable(typeof(HostShareHostedServiceInfo))]
[JsonSerializable(typeof(IReadOnlyList<HostShareHostedServiceInfo>))]
[JsonSerializable(typeof(HostShareServiceResponse))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, string?>))]
[JsonSerializable(typeof(Dictionary<string, string?>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
public partial class HostShareServiceJsonContext : JsonSerializerContext;
