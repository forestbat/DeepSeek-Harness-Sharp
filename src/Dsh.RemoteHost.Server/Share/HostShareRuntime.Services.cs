using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;

namespace Dsh.RemoteHost.Share;

public sealed partial class HostShareRuntime
{
    public Task<HostShareFileResponse> FilesListAsync(HostShareSession session, string spaceId, string path, CancellationToken cancellationToken = default)
        => SendFileOpAsync(session, spaceId, new("list", path), cancellationToken);

    public Task<HostShareFileResponse> FilesStatAsync(HostShareSession session, string spaceId, string path, CancellationToken cancellationToken = default)
        => SendFileOpAsync(session, spaceId, new("stat", path), cancellationToken);

    public Task<HostShareFileResponse> FilesReadAsync(HostShareSession session, string spaceId, string path, int? maxBytes = null, CancellationToken cancellationToken = default)
        => SendFileOpAsync(session, spaceId, new("read", path, MaxBytes: maxBytes), cancellationToken);

    public Task<HostShareFileResponse> FilesWriteAsync(
        HostShareSession session, string spaceId, string path, string? textContent = null, string? base64Content = null,
        bool overwrite = true, CancellationToken cancellationToken = default)
        => SendFileOpAsync(session, spaceId, new("write", path, textContent, base64Content, Overwrite: overwrite), cancellationToken);

    public Task<HostShareFileResponse> FilesMkdirAsync(HostShareSession session, string spaceId, string path, CancellationToken cancellationToken = default)
        => SendFileOpAsync(session, spaceId, new("mkdir", path), cancellationToken);

    public Task<HostShareFileResponse> FilesDeleteAsync(HostShareSession session, string spaceId, string path, bool recursive = false, CancellationToken cancellationToken = default)
        => SendFileOpAsync(session, spaceId, new("delete", path, Recursive: recursive), cancellationToken);

    public async Task<HostShareTransferResponse> DownloadFileAsync(
        HostShareSession session, string spaceId, string remotePath, Stream destination,
        int? chunkSize = null, CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenServiceStreamAsync(session, spaceId, HostShareServiceNames.Transfer, cancellationToken).ConfigureAwait(false);
        await HostShareFraming.WriteJsonAsync(stream, new HostShareTransferRequest("download", remotePath, ChunkSize: chunkSize), HostShareServiceJsonContext.Default.HostShareTransferRequest, cancellationToken: cancellationToken).ConfigureAwait(false);
        var header = await HostShareFraming.ReadJsonAsync(stream, HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("Remote peer closed transfer stream without response.");
        if (!header.Ok) throw HostShareFraming.MapFailure(header.ErrorCode, header.Error);
        while (true)
        {
            var chunk = await HostShareFraming.ReadFrameAsync(stream, HostShareFraming.MaxTransferChunkBytes, cancellationToken).ConfigureAwait(false);
            if (chunk is null || chunk.Length == 0) break;
            await destination.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        return header;
    }

    public async Task<HostShareTransferResponse> UploadFileAsync(
        HostShareSession session, string spaceId, string remotePath, Stream source,
        bool overwrite = false, int? chunkSize = null, CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenServiceStreamAsync(session, spaceId, HostShareServiceNames.Transfer, cancellationToken).ConfigureAwait(false);
        var size = Math.Clamp(chunkSize ?? HostShareFraming.DefaultTransferChunkBytes, 1024, HostShareFraming.MaxTransferChunkBytes);
        await HostShareFraming.WriteJsonAsync(stream, new HostShareTransferRequest("upload", remotePath, overwrite, size), HostShareServiceJsonContext.Default.HostShareTransferRequest, cancellationToken: cancellationToken).ConfigureAwait(false);
        var ready = await HostShareFraming.ReadJsonAsync(stream, HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("Remote peer closed upload stream before ready acknowledgement.");
        if (!ready.Ok) throw HostShareFraming.MapFailure(ready.ErrorCode, ready.Error);

        var buffer = new byte[size];
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;
            await HostShareFraming.WriteFrameAsync(stream, buffer.AsMemory(0, read), cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        await HostShareFraming.WriteFrameAsync(stream, ReadOnlyMemory<byte>.Empty, cancellationToken: cancellationToken).ConfigureAwait(false);

        var ack = await HostShareFraming.ReadJsonAsync(stream, HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken).ConfigureAwait(false)
            ?? throw new EndOfStreamException("Remote peer closed upload stream before completion acknowledgement.");
        if (!ack.Ok) throw HostShareFraming.MapFailure(ack.ErrorCode, ack.Error);
        return ack;
    }

    public async Task<HostShareExecResponse> ExecAsync(
        HostShareSession session, string spaceId, string command, string? workdir = null,
        int? timeoutMs = null, IReadOnlyDictionary<string, string?>? env = null, CancellationToken cancellationToken = default)
    {
        var response = await InvokeServiceAsync(
            session, spaceId, HostShareServiceNames.Exec,
            new HostShareExecRequest(command, workdir, timeoutMs, env),
            HostShareServiceJsonContext.Default.HostShareExecRequest,
            HostShareServiceJsonContext.Default.HostShareExecResponse,
            cancellationToken).ConfigureAwait(false);
        return response.Ok ? response : throw HostShareFraming.MapFailure(response.ErrorCode, response.Error);
    }

    public async Task<HostShareShellClient> OpenShellAsync(
        HostShareSession session, string spaceId, HostShareShellOpenRequest? options = null, CancellationToken cancellationToken = default)
    {
        var stream = await OpenServiceStreamAsync(session, spaceId, HostShareServiceNames.Shell, cancellationToken).ConfigureAwait(false);
        try
        {
            await HostShareFraming.WriteJsonAsync(stream, options ?? new HostShareShellOpenRequest(), HostShareServiceJsonContext.Default.HostShareShellOpenRequest, cancellationToken: cancellationToken).ConfigureAwait(false);
            var opened = await HostShareFraming.ReadJsonAsync(stream, HostShareServiceJsonContext.Default.HostShareShellOpenResponse, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Remote peer closed shell stream before open response.");
            if (!opened.Ok || string.IsNullOrEmpty(opened.PtyId)) throw HostShareFraming.MapFailure(opened.ErrorCode, opened.Error);
            return new HostShareShellClient(stream, opened.PtyId);
        }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task<HostShareMuxStream> OpenProxyAsync(
        HostShareSession session, string spaceId, string host, int port, CancellationToken cancellationToken = default)
    {
        var stream = await OpenServiceStreamAsync(session, spaceId, HostShareServiceNames.Proxy, cancellationToken).ConfigureAwait(false);
        try
        {
            await HostShareFraming.WriteJsonAsync(stream, new HostShareProxyRequest(host, port), HostShareServiceJsonContext.Default.HostShareProxyRequest, cancellationToken: cancellationToken).ConfigureAwait(false);
            var opened = await HostShareFraming.ReadJsonAsync(stream, HostShareServiceJsonContext.Default.HostShareProxyResponse, cancellationToken).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Remote peer closed proxy stream before connect response.");
            if (!opened.Ok) throw HostShareFraming.MapFailure(opened.ErrorCode, opened.Error);
            return stream;
        }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public HostSharePortForwarder StartPortForwarder(HostShareSession session, string spaceId, string targetHost, int targetPort, int listenPort = 0)
        => HostSharePortForwarder.Start(this, session, spaceId, targetHost, targetPort, listenPort);

    public async Task<HostShareProcessInfo> StartProcessAsync(
        HostShareSession session, string spaceId, string command, IReadOnlyList<string>? arguments = null,
        string? workdir = null, IReadOnlyDictionary<string, string?>? env = null, CancellationToken cancellationToken = default)
        => (await SendProcessOpAsync(session, spaceId, new("start", Command: command, Arguments: arguments, Workdir: workdir, Env: env), cancellationToken).ConfigureAwait(false)).Process!;

    public async Task<IReadOnlyList<HostShareProcessInfo>> ListProcessesAsync(HostShareSession session, string spaceId, CancellationToken cancellationToken = default)
        => (await SendProcessOpAsync(session, spaceId, new("list"), cancellationToken).ConfigureAwait(false)).Processes ?? [];

    public Task<HostShareProcessResponse> GetProcessLogsAsync(HostShareSession session, string spaceId, string processId, int? tailLines = null, CancellationToken cancellationToken = default)
        => SendProcessOpAsync(session, spaceId, new("logs", ProcessId: processId, TailLines: tailLines), cancellationToken);

    public async Task<HostShareProcessInfo> StopProcessAsync(HostShareSession session, string spaceId, string processId, CancellationToken cancellationToken = default)
        => (await SendProcessOpAsync(session, spaceId, new("stop", ProcessId: processId), cancellationToken).ConfigureAwait(false)).Process!;

    public async Task<HostShareAgentTaskInfo> DispatchAgentAsync(
        HostShareSession session, string spaceId, string prompt, string? workdir = null, string? sessionId = null, CancellationToken cancellationToken = default)
        => (await SendAgentOpAsync(session, spaceId, new("dispatch", Prompt: prompt, Workdir: workdir, SessionId: sessionId), cancellationToken).ConfigureAwait(false)).Task!;

    public async Task<HostShareAgentTaskInfo> GetAgentStatusAsync(HostShareSession session, string spaceId, string taskId, CancellationToken cancellationToken = default)
        => (await SendAgentOpAsync(session, spaceId, new("status", TaskId: taskId), cancellationToken).ConfigureAwait(false)).Task!;

    public async Task<HostShareAgentTaskInfo> GetAgentOutputAsync(HostShareSession session, string spaceId, string taskId, CancellationToken cancellationToken = default)
        => (await SendAgentOpAsync(session, spaceId, new("output", TaskId: taskId), cancellationToken).ConfigureAwait(false)).Task!;

    public async Task<HostShareAgentTaskInfo> CancelAgentAsync(HostShareSession session, string spaceId, string taskId, CancellationToken cancellationToken = default)
        => (await SendAgentOpAsync(session, spaceId, new("cancel", TaskId: taskId), cancellationToken).ConfigureAwait(false)).Task!;

    public async Task<HostShareHostedServiceInfo> RegisterHostedServiceAsync(
        HostShareSession session, string spaceId, string name, string? description = null, string? endpoint = null, CancellationToken cancellationToken = default)
        => (await SendServiceOpAsync(session, spaceId, new("register", Name: name, Description: description, Endpoint: endpoint), cancellationToken).ConfigureAwait(false)).Service!;

    public async Task<HostShareHostedServiceInfo> UnregisterHostedServiceAsync(HostShareSession session, string spaceId, string name, CancellationToken cancellationToken = default)
        => (await SendServiceOpAsync(session, spaceId, new("unregister", Name: name), cancellationToken).ConfigureAwait(false)).Service!;

    public async Task<IReadOnlyList<HostShareHostedServiceInfo>> DiscoverHostedServicesAsync(HostShareSession session, string spaceId, CancellationToken cancellationToken = default)
        => (await SendServiceOpAsync(session, spaceId, new("discover"), cancellationToken).ConfigureAwait(false)).Services ?? [];

    public Task<HostShareServiceResponse> InvokeHostedServiceAsync(HostShareSession session, string spaceId, string name, string? argumentsJson = null, CancellationToken cancellationToken = default)
        => SendServiceOpAsync(session, spaceId, new("invoke", Name: name, ArgumentsJson: argumentsJson), cancellationToken);

    private static Task<HostShareMuxStream> OpenServiceStreamAsync(HostShareSession session, string spaceId, string serviceName, CancellationToken ct)
        => session.OpenStreamAsync(Encoding.UTF8.GetBytes(HostShareFraming.StreamMetadata(spaceId, serviceName)), ct);

    private async Task<HostShareFileResponse> SendFileOpAsync(HostShareSession session, string spaceId, HostShareFileRequest request, CancellationToken ct)
    {
        var response = await InvokeServiceAsync(session, spaceId, HostShareServiceNames.Files, request, HostShareServiceJsonContext.Default.HostShareFileRequest, HostShareServiceJsonContext.Default.HostShareFileResponse, ct).ConfigureAwait(false);
        return response.Ok ? response : throw HostShareFraming.MapFailure(response.ErrorCode, response.Error);
    }

    private async Task<HostShareProcessResponse> SendProcessOpAsync(HostShareSession session, string spaceId, HostShareProcessRequest request, CancellationToken ct)
    {
        var response = await InvokeServiceAsync(session, spaceId, HostShareServiceNames.Process, request, HostShareServiceJsonContext.Default.HostShareProcessRequest, HostShareServiceJsonContext.Default.HostShareProcessResponse, ct).ConfigureAwait(false);
        return response.Ok ? response : throw HostShareFraming.MapFailure(response.ErrorCode, response.Error);
    }

    private async Task<HostShareAgentResponse> SendAgentOpAsync(HostShareSession session, string spaceId, HostShareAgentRequest request, CancellationToken ct)
    {
        var response = await InvokeServiceAsync(session, spaceId, HostShareServiceNames.Agent, request, HostShareServiceJsonContext.Default.HostShareAgentRequest, HostShareServiceJsonContext.Default.HostShareAgentResponse, ct).ConfigureAwait(false);
        return response.Ok ? response : throw HostShareFraming.MapFailure(response.ErrorCode, response.Error);
    }

    private async Task<HostShareServiceResponse> SendServiceOpAsync(HostShareSession session, string spaceId, HostShareServiceRequest request, CancellationToken ct)
    {
        var response = await InvokeServiceAsync(session, spaceId, HostShareServiceNames.Service, request, HostShareServiceJsonContext.Default.HostShareServiceRequest, HostShareServiceJsonContext.Default.HostShareServiceResponse, ct).ConfigureAwait(false);
        return response.Ok ? response : throw HostShareFraming.MapFailure(response.ErrorCode, response.Error);
    }

    private static async Task<TRes> InvokeServiceAsync<TReq, TRes>(
        HostShareSession session, string spaceId, string serviceName, TReq request,
        JsonTypeInfo<TReq> reqType, JsonTypeInfo<TRes> resType, CancellationToken ct) where TRes : class
    {
        await using var stream = await OpenServiceStreamAsync(session, spaceId, serviceName, ct).ConfigureAwait(false);
        await HostShareFraming.WriteJsonAsync(stream, request, reqType, cancellationToken: ct).ConfigureAwait(false);
        return await HostShareFraming.ReadJsonAsync(stream, resType, ct).ConfigureAwait(false)
            ?? throw new EndOfStreamException($"Remote peer closed {serviceName} stream without a response.");
    }
}

/** Client-side interactive PTY stream handle for the HostShare shell service. */
public sealed class HostShareShellClient : IAsyncDisposable
{
    private readonly HostShareMuxStream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource<int?> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readTask;
    private byte[]? _current;
    private int _offset;
    private int _disposed;

    internal HostShareShellClient(HostShareMuxStream stream, string ptyId)
    {
        _stream = stream;
        PtyId = ptyId;
        _readTask = PumpAsync();
    }

    public string PtyId { get; }
    public Task<int?> ExitTask => _exitTcs.Task;

    public ValueTask WriteTextAsync(string text, CancellationToken cancellationToken = default)
        => WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await HostShareFraming.WriteTaggedFrameAsync(_stream, HostShareFraming.TagData, data, _writeGate, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ResizeAsync(int rows, int columns, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new HostShareShellResize(rows, columns), HostShareServiceJsonContext.Default.HostShareShellResize);
        await HostShareFraming.WriteTaggedFrameAsync(_stream, HostShareFraming.TagControl, bytes, _writeGate, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask CloseInputAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await HostShareFraming.WriteTaggedFrameAsync(_stream, HostShareFraming.TagClose, ReadOnlyMemory<byte>.Empty, _writeGate, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<int> ReadOutputAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;
        while (_current is null || _offset >= _current.Length)
        {
            if (!await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)) return 0;
            if (_output.Reader.TryRead(out var next) && next.Length > 0) { _current = next; _offset = 0; }
        }
        var copy = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsSpan(_offset, copy).CopyTo(buffer.Span);
        _offset += copy;
        if (_offset >= _current.Length) _current = null;
        return copy;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _cts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        await _stream.DisposeAsync().ConfigureAwait(false);
        try { await _readTask.ConfigureAwait(false); } catch { }
        _writeGate.Dispose();
        _cts.Dispose();
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var frame = await HostShareFraming.ReadTaggedFrameAsync(_stream, HostShareFraming.MaxControlFrameBytes, _cts.Token).ConfigureAwait(false);
                if (frame is null) break;
                var (tag, payload) = frame.Value;
                if (tag == HostShareFraming.TagData && payload.Length > 0) _output.Writer.TryWrite(payload);
                else if (tag == HostShareFraming.TagExit)
                {
                    var exit = JsonSerializer.Deserialize(payload, HostShareServiceJsonContext.Default.HostShareShellExit);
                    _exitTcs.TrySetResult(exit?.ExitCode);
                }
            }
            _exitTcs.TrySetResult(null);
        }
        catch (Exception error)
        {
            _exitTcs.TrySetException(error);
        }
        finally { _output.Writer.TryComplete(); }
    }
}

/** Local loopback TCP port forwarder backed by a HostShare remote proxy stream. */
public sealed class HostSharePortForwarder : IAsyncDisposable
{
    private readonly HostShareRuntime _runtime;
    private readonly HostShareSession _session;
    private readonly string _spaceId;
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private int _disposed;

    private HostSharePortForwarder(HostShareRuntime runtime, HostShareSession session, string spaceId, string targetHost, int targetPort, int listenPort)
    {
        _runtime = runtime; _session = session; _spaceId = spaceId; _targetHost = targetHost; _targetPort = targetPort;
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        _listener.Start();
        LocalEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptLoop = AcceptLoopAsync();
    }

    public IPEndPoint LocalEndPoint { get; }

    internal static HostSharePortForwarder Start(HostShareRuntime runtime, HostShareSession session, string spaceId, string targetHost, int targetPort, int listenPort)
        => new(runtime, session, spaceId, targetHost, targetPort, listenPort);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _cts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        _listener.Stop();
        try { await _acceptLoop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
            catch (Exception error) when (_cts.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { break; }
            _ = RelayClientAsync(client);
        }
    }

    private async Task RelayClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using var mux = await _runtime.OpenProxyAsync(_session, _spaceId, _targetHost, _targetPort, _cts.Token).ConfigureAwait(false);
                await using var net = client.GetStream();
                using var cancelReg = _cts.Token.Register(() => { try { client.Dispose(); } catch { } });
                var toRemote = Task.Run(async () =>
                {
                    try { await net.CopyToAsync(mux, _cts.Token).ConfigureAwait(false); await mux.CloseWriteAsync().ConfigureAwait(false); }
                    catch { }
                }, _cts.Token);
                var toLocal = Task.Run(async () =>
                {
                    try { await mux.CopyToAsync(net, _cts.Token).ConfigureAwait(false); try { client.Client.Shutdown(SocketShutdown.Send); } catch { } }
                    catch { }
                }, _cts.Token);
                await Task.WhenAll(toRemote, toLocal).ConfigureAwait(false);
            }
            catch { }
        }
    }
}
