using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Dsh.Agent;
using Dsh.Core;
using Dsh.Llm;
using Dsh.Pty;
using Dsh.Runtime;

namespace Dsh.RemoteHost.Share;

public sealed record HostShareAgentInvocation(string SpaceId, string PeerNodeId, string Prompt, string WorkingDirectory, string? SessionId);
public delegate Task<string> HostShareAgentExecutor(HostShareAgentInvocation invocation, CancellationToken cancellationToken);

/** Implements the 8 scoped HostShare remote service handlers wired into HostShareRuntime. */
public sealed class HostShareServices : IAsyncDisposable
{
    private const int MaxFileReadBytes = 4 * 1024 * 1024;
    private const int MaxProcessOutputChars = 256 * 1024;
    private const int DefaultExecTimeoutMs = 30_000;
    private const int MinExecTimeoutMs = 100;
    private const int MaxExecTimeoutMs = 600_000;

    private readonly HostShareLeaseTracker _leases;
    private readonly Context? _runtimeContext;
    private readonly HostShareAgentExecutor? _agentExecutor;
    private readonly PtyHost _ptyHost = new();
    private readonly ConcurrentDictionary<string, ProcessRecord> _processes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentTaskRecord> _agentTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string SpaceKey, string Name), HostedServiceEntry> _services = new();
    private int _disposed;

    public HostShareServices(
        HostShareStore store,
        HostShareLeaseTracker leases,
        Func<PermissionRules>? rulesProvider = null,
        Context? runtimeContext = null,
        HostShareAgentExecutor? agentExecutor = null)
    {
        _leases = leases;
        _runtimeContext = runtimeContext;
        _agentExecutor = agentExecutor;
        Guard = new HostShareGuard(store, rulesProvider);
    }

    public HostShareServices(
        Func<HostShareStore> storeAccessor,
        HostShareLeaseTracker leases,
        Func<PermissionRules>? rulesProvider = null,
        Context? runtimeContext = null,
        HostShareAgentExecutor? agentExecutor = null)
    {
        _leases = leases;
        _runtimeContext = runtimeContext;
        _agentExecutor = agentExecutor;
        Guard = new HostShareGuard(storeAccessor, rulesProvider);
    }

    public HostShareGuard Guard { get; }

    internal string? TryGetProcessStatus(string processId)
        => _processes.TryGetValue(processId, out var record) ? record.Snapshot().Status : null;

    internal string? TryGetAgentTaskStatus(string taskId)
        => _agentTasks.TryGetValue(taskId, out var record) ? record.Snapshot().Status : null;

    /** Attaches all 8 HostShare service handlers directly onto an existing HostShareRuntime. */
    public static HostShareServices Attach(
        HostShareRuntime runtime,
        Func<PermissionRules>? rulesProvider = null,
        Context? runtimeContext = null,
        HostShareAgentExecutor? agentExecutor = null)
    {
        var services = new HostShareServices(runtime.Store, runtime.Leases, rulesProvider, runtimeContext, agentExecutor);
        runtime.StreamHandler = services.HandleStreamAsync;
        return services;
    }

    /** Registers a local hosted service handler visible to a single Space or all Spaces when spaceId is null. */
    public IDisposable RegisterService(
        string name,
        string? description,
        Func<string?, CancellationToken, Task<string>> handler,
        string? spaceId = null,
        string? ownerNodeId = "local")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(handler);
        var key = (spaceId ?? "", name.Trim());
        var entry = new HostedServiceEntry(name.Trim(), description, spaceId, ownerNodeId ?? "local", null, handler);
        _services[key] = entry;
        return new ServiceRegistration(() => _services.TryRemove(key, out _));
    }

    /** Dispatches an incoming authorized stream to one of the 8 scoped services. */
    public Task HandleStreamAsync(HostShareStreamContext context, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Task.CompletedTask;
        var service = HostShareFraming.ParseServiceName(context.Metadata.Span);
        return service switch
        {
            HostShareServiceNames.Files => HandleFilesAsync(context, cancellationToken),
            HostShareServiceNames.Transfer => HandleTransferAsync(context, cancellationToken),
            HostShareServiceNames.Exec => HandleExecAsync(context, cancellationToken),
            HostShareServiceNames.Shell => HandleShellAsync(context, cancellationToken),
            HostShareServiceNames.Proxy => HandleProxyAsync(context, cancellationToken),
            HostShareServiceNames.Process => HandleProcessAsync(context, cancellationToken),
            HostShareServiceNames.Agent => HandleAgentAsync(context, cancellationToken),
            HostShareServiceNames.Service => HandleServiceAsync(context, cancellationToken),
            _ => HostShareFraming.WriteJsonAsync(
                context.Stream,
                new HostShareFileResponse(false, HostShareErrorCodes.InvalidArgument, $"Unsupported host share service \"{service ?? ""}\"."),
                HostShareServiceJsonContext.Default.HostShareFileResponse,
                cancellationToken: cancellationToken),
        };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        foreach (var entry in _processes.Values) await entry.StopAsync().ConfigureAwait(false);
        _processes.Clear();
        foreach (var task in _agentTasks.Values) await task.CancelAsync().ConfigureAwait(false);
        _agentTasks.Clear();
        _ptyHost.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task HandleFilesAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareFileRequest, ct).ConfigureAwait(false);
        if (request is null) return;
        HostShareFileResponse response;
        try
        {
            response = await ExecuteFileRequestAsync(context, request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            response = new(false, HostShareFraming.ClassifyException(error), error.Message);
        }
        await HostShareFraming.WriteJsonAsync(context.Stream, response, HostShareServiceJsonContext.Default.HostShareFileResponse, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<HostShareFileResponse> ExecuteFileRequestAsync(HostShareStreamContext context, HostShareFileRequest request, CancellationToken ct)
    {
        switch (request.Op)
        {
            case "list":
            {
                var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.FilesRead);
                var resolved = Guard.ResolvePath(member, request.Path, "read");
                var dir = new DirectoryInfo(resolved);
                if (!dir.Exists) throw new DirectoryNotFoundException($"Directory does not exist: {resolved}");
                List<HostShareFileEntry> entries = [];
                foreach (var sub in dir.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                    entries.Add(new(sub.Name, sub.FullName, true, 0, new DateTimeOffset(sub.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                foreach (var file in dir.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    entries.Add(new(file.Name, file.FullName, false, file.Length, new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                var parent = dir.Parent is { } p && HostShareGuard.IsWithinExposedRoots(member, p.FullName) ? p.FullName : null;
                return new(true, Path: dir.FullName, Parent: parent, Entries: entries);
            }
            case "stat":
            {
                var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.FilesRead);
                var resolved = Guard.ResolvePath(member, request.Path, "read", followLastSymlink: false);
                return new(true, Path: resolved, Stat: BuildStat(resolved));
            }
            case "read":
            {
                var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.FilesRead);
                var resolved = Guard.ResolvePath(member, request.Path, "read", followLastSymlink: true, demandOrdinaryFile: true);
                var limit = Math.Clamp(request.MaxBytes ?? MaxFileReadBytes, 1, MaxFileReadBytes);
                await using var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
                var toRead = (int)Math.Min(limit, fs.Length);
                var bytes = new byte[toRead];
                if (toRead > 0) await fs.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                return new(true, Path: resolved, TextContent: Encoding.UTF8.GetString(bytes), Base64Content: Convert.ToBase64String(bytes), BytesWritten: bytes.Length);
            }
            case "write":
            {
                var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.FilesWrite);
                var resolved = Guard.ResolvePath(member, request.Path, "write", followLastSymlink: true, demandOrdinaryFile: true);
                if (!request.Overwrite && File.Exists(resolved)) throw new IOException($"File already exists: {resolved}");
                var bytes = request.Base64Content is not null ? Convert.FromBase64String(request.Base64Content) : Encoding.UTF8.GetBytes(request.TextContent ?? "");
                if (Path.GetDirectoryName(resolved) is { } parentDir) Directory.CreateDirectory(parentDir);
                var temp = $"{resolved}.{Guid.NewGuid():N}.part";
                try
                {
                    await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
                    File.Move(temp, resolved, overwrite: request.Overwrite);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                return new(true, Path: resolved, BytesWritten: bytes.LongLength);
            }
            case "mkdir":
            {
                var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.FilesWrite);
                var resolved = Guard.ResolvePath(member, request.Path, "write");
                Directory.CreateDirectory(resolved);
                return new(true, Path: resolved);
            }
            case "delete":
            {
                var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.FilesWrite);
                var resolved = Guard.ResolvePath(member, request.Path, "write", followLastSymlink: false);
                var info = new FileInfo(resolved);
                if (Directory.Exists(resolved) && info.LinkTarget is null) Directory.Delete(resolved, request.Recursive);
                else if (File.Exists(resolved) || info.LinkTarget is not null) File.Delete(resolved);
                else throw new FileNotFoundException($"Path does not exist: {resolved}", resolved);
                return new(true, Path: resolved);
            }
            default:
                throw new ArgumentException($"Unsupported files operation \"{request.Op}\".");
        }
    }

    private async Task HandleTransferAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareTransferRequest, ct).ConfigureAwait(false);
        if (request is null) return;
        string resolved;
        try
        {
            var cap = request.Op switch
            {
                "download" => HostShareCapabilities.FilesRead,
                "upload" => HostShareCapabilities.FilesWrite,
                _ => throw new ArgumentException($"Unsupported transfer operation \"{request.Op}\"."),
            };
            var member = Guard.AuthorizeCapability(context.Space, context.Member, cap);
            resolved = Guard.ResolvePath(member, request.Path, request.Op == "download" ? "read" : "write", followLastSymlink: true, demandOrdinaryFile: true);
            if (request.Op == "upload" && !request.Overwrite && File.Exists(resolved))
                throw new IOException($"Target file already exists: {resolved}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareTransferResponse(false, HostShareFraming.ClassifyException(error), error.Message), HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        if (request.Op == "download")
        {
            await using var fs = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareTransferResponse(true, Path: resolved, TotalBytes: fs.Length), HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken: ct).ConfigureAwait(false);
            var chunkSize = Math.Clamp(request.ChunkSize ?? HostShareFraming.DefaultTransferChunkBytes, 1024, HostShareFraming.MaxTransferChunkBytes);
            var buffer = new byte[chunkSize];
            while (true)
            {
                var read = await fs.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
                await HostShareFraming.WriteFrameAsync(context.Stream, buffer.AsMemory(0, read), cancellationToken: ct).ConfigureAwait(false);
            }
            await HostShareFraming.WriteFrameAsync(context.Stream, ReadOnlyMemory<byte>.Empty, cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        if (Path.GetDirectoryName(resolved) is { } parent) Directory.CreateDirectory(parent);
        var temp = $"{resolved}.{Guid.NewGuid():N}.part";
        long written = 0;
        try
        {
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareTransferResponse(true, Path: resolved), HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken: ct).ConfigureAwait(false);
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                while (true)
                {
                    var chunk = await HostShareFraming.ReadFrameAsync(context.Stream, HostShareFraming.MaxTransferChunkBytes, ct).ConfigureAwait(false);
                    if (chunk is null || chunk.Length == 0) break;
                    await fs.WriteAsync(chunk, ct).ConfigureAwait(false);
                    written += chunk.Length;
                }
            }
            File.Move(temp, resolved, overwrite: request.Overwrite);
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareTransferResponse(true, Path: resolved, TotalBytes: written), HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareTransferResponse(false, HostShareFraming.ClassifyException(error), error.Message), HostShareServiceJsonContext.Default.HostShareTransferResponse, cancellationToken: ct).ConfigureAwait(false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private async Task HandleExecAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareExecRequest, ct).ConfigureAwait(false);
        if (request is null) return;
        HostShareExecResponse response;
        try
        {
            if (string.IsNullOrWhiteSpace(request.Command)) throw new ArgumentException("exec requires a non-empty command.");
            var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.Exec);
            var cwd = Guard.AuthorizeCommand(member, request.Command, request.Workdir);
            response = await RunShellCommandAsync(request.Command, cwd, request.TimeoutMs, request.Env, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            response = new(false, HostShareFraming.ClassifyException(error), error.Message);
        }
        await HostShareFraming.WriteJsonAsync(context.Stream, response, HostShareServiceJsonContext.Default.HostShareExecResponse, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task HandleShellAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareShellOpenRequest, ct).ConfigureAwait(false);
        if (request is null) return;

        PtySession? ptySession = null;
        try
        {
            var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.Shell);
            var fileName = string.IsNullOrWhiteSpace(request.Command) ? PtyShell.Resolve() : request.Command.Trim();
            IReadOnlyList<string> args = request.Arguments ?? (string.IsNullOrWhiteSpace(request.Command) ? [] : []);
            var cwd = Guard.AuthorizeCommand(member, string.Join(' ', [fileName, .. args]), request.Workdir);
            var startInfo = new PtyStartInfo
            {
                FileName = fileName,
                Arguments = args,
                WorkingDirectory = cwd,
                Environment = HostShareGuard.BuildScrubbedPtyEnvironment(request.Env),
                Rows = Math.Clamp(request.Rows, 1, 500),
                Columns = Math.Clamp(request.Columns, 1, 500),
            };
            ptySession = await _ptyHost.StartAsync(startInfo, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { ptySession?.Dispose(); return; }
        catch (Exception error)
        {
            ptySession?.Dispose();
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareShellOpenResponse(false, HostShareFraming.ClassifyException(error), error.Message), HostShareServiceJsonContext.Default.HostShareShellOpenResponse, cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        using var writeGate = new SemaphoreSlim(1, 1);
        using var shellCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var cancelReg = ct.Register(() => ptySession.Dispose());
        try
        {
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareShellOpenResponse(true, PtyId: ptySession.Id.Value), HostShareServiceJsonContext.Default.HostShareShellOpenResponse, writeGate, shellCts.Token).ConfigureAwait(false);
            var inputTask = PumpShellInputAsync(context.Stream, ptySession, shellCts);
            var outputTask = PumpShellOutputAsync(context.Stream, ptySession, writeGate, shellCts.Token);
            await Task.WhenAll(inputTask, outputTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (IOException) { }
        finally
        {
            await shellCts.CancelAsync().ConfigureAwait(false);
            ptySession.Dispose();
        }
    }

    private async Task HandleProxyAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareProxyRequest, ct).ConfigureAwait(false);
        if (request is null) return;

        using var tcp = new TcpClient();
        using var cancelReg = ct.Register(() => { try { tcp.Dispose(); } catch { } });
        try
        {
            _ = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.Proxy);
            if (request.Port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(request), $"Invalid proxy port {request.Port}.");
            var host = string.IsNullOrWhiteSpace(request.Host) ? "127.0.0.1" : request.Host.Trim();
            await tcp.ConnectAsync(host, request.Port, ct).ConfigureAwait(false);
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareProxyResponse(true, ConnectedEndpoint: tcp.Client.RemoteEndPoint?.ToString()), HostShareServiceJsonContext.Default.HostShareProxyResponse, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            await HostShareFraming.WriteJsonAsync(context.Stream, new HostShareProxyResponse(false, HostShareFraming.ClassifyException(error), error.Message), HostShareServiceJsonContext.Default.HostShareProxyResponse, cancellationToken: ct).ConfigureAwait(false);
            return;
        }

        await using var netStream = tcp.GetStream();
        var muxToTcp = RelayMuxToTcpAsync(context.Stream, netStream, tcp, ct);
        var tcpToMux = RelayTcpToMuxAsync(netStream, context.Stream, ct);
        await Task.WhenAll(muxToTcp, tcpToMux).ConfigureAwait(false);
    }

    private async Task HandleProcessAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareProcessRequest, ct).ConfigureAwait(false);
        if (request is null) return;
        HostShareProcessResponse response;
        try
        {
            response = await ExecuteProcessRequestAsync(context, request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            response = new(false, HostShareFraming.ClassifyException(error), error.Message);
        }
        await HostShareFraming.WriteJsonAsync(context.Stream, response, HostShareServiceJsonContext.Default.HostShareProcessResponse, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<HostShareProcessResponse> ExecuteProcessRequestAsync(HostShareStreamContext context, HostShareProcessRequest request, CancellationToken ct)
    {
        var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.Process);
        switch (request.Op)
        {
            case "start":
            {
                if (string.IsNullOrWhiteSpace(request.Command)) throw new ArgumentException("process start requires command.");
                var commandText = request.Arguments is { Count: > 0 } ? string.Join(' ', [request.Command, .. request.Arguments]) : request.Command;
                var cwd = Guard.AuthorizeCommand(member, commandText, request.Workdir);
                var startInfo = BuildStartInfo(request.Command, request.Arguments, cwd, request.Env);
                var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start background process.");
                var processId = $"proc-{Guid.NewGuid():N}"[..16];
                var lease = _leases.RegisterLease(context.Space.SpaceId, member.NodeId);
                var record = new ProcessRecord(processId, context.Space.SpaceId, commandText, cwd, process, lease);
                _processes[processId] = record;
                record.BeginCapture();
                return new(true, Process: record.Snapshot());
            }
            case "list":
                return new(true, Processes: [.. _processes.Values.Where(p => string.Equals(p.SpaceId, context.Space.SpaceId, StringComparison.Ordinal)).Select(p => p.Snapshot()).OrderBy(p => p.StartedAtUnixMs)]);
            case "logs":
            {
                var record = RequireProcess(context.Space.SpaceId, request.ProcessId);
                var (stdout, stderr) = record.ReadLogs(request.TailLines);
                return new(true, Process: record.Snapshot(), Stdout: stdout, Stderr: stderr);
            }
            case "stop":
            {
                var record = RequireProcess(context.Space.SpaceId, request.ProcessId);
                await record.StopAsync().ConfigureAwait(false);
                return new(true, Process: record.Snapshot());
            }
            default:
                throw new ArgumentException($"Unsupported process operation \"{request.Op}\".");
        }
    }

    private async Task HandleAgentAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareAgentRequest, ct).ConfigureAwait(false);
        if (request is null) return;
        HostShareAgentResponse response;
        try
        {
            response = await ExecuteAgentRequestAsync(context, request).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            response = new(false, HostShareFraming.ClassifyException(error), error.Message);
        }
        await HostShareFraming.WriteJsonAsync(context.Stream, response, HostShareServiceJsonContext.Default.HostShareAgentResponse, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<HostShareAgentResponse> ExecuteAgentRequestAsync(HostShareStreamContext context, HostShareAgentRequest request)
    {
        var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.Agent);
        switch (request.Op)
        {
            case "dispatch":
            {
                if (string.IsNullOrWhiteSpace(request.Prompt)) throw new ArgumentException("agent dispatch requires prompt.");
                var cwd = Guard.AuthorizeCommand(member, "agent", request.Workdir);
                var taskId = $"agent-{Guid.NewGuid():N}"[..16];
                var lease = _leases.RegisterLease(context.Space.SpaceId, member.NodeId);
                var record = new AgentTaskRecord(taskId, context.Space.SpaceId, lease);
                _agentTasks[taskId] = record;
                var invocation = new HostShareAgentInvocation(context.Space.SpaceId, member.NodeId, request.Prompt, cwd, request.SessionId);
                record.Start(token => RunAgentInvocationAsync(invocation, token));
                return new(true, Task: record.Snapshot());
            }
            case "status" or "output":
                return new(true, Task: RequireAgentTask(context.Space.SpaceId, request.TaskId).Snapshot());
            case "cancel":
            {
                var record = RequireAgentTask(context.Space.SpaceId, request.TaskId);
                await record.CancelAsync().ConfigureAwait(false);
                return new(true, Task: record.Snapshot());
            }
            default:
                throw new ArgumentException($"Unsupported agent operation \"{request.Op}\".");
        }
    }

    private async Task HandleServiceAsync(HostShareStreamContext context, CancellationToken ct)
    {
        var request = await HostShareFraming.ReadJsonAsync(context.Stream, HostShareServiceJsonContext.Default.HostShareServiceRequest, ct).ConfigureAwait(false);
        if (request is null) return;
        HostShareServiceResponse response;
        try
        {
            response = await ExecuteHostedServiceRequestAsync(context, request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            response = new(false, HostShareFraming.ClassifyException(error), error.Message);
        }
        await HostShareFraming.WriteJsonAsync(context.Stream, response, HostShareServiceJsonContext.Default.HostShareServiceResponse, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task<HostShareServiceResponse> ExecuteHostedServiceRequestAsync(HostShareStreamContext context, HostShareServiceRequest request, CancellationToken ct)
    {
        var member = Guard.AuthorizeCapability(context.Space, context.Member, HostShareCapabilities.Service);
        switch (request.Op)
        {
            case "register":
            {
                if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("service register requires name.");
                var name = request.Name.Trim();
                var key = (context.Space.SpaceId, name);
                if (_services.TryGetValue(key, out var existing) && !string.Equals(existing.OwnerNodeId, member.NodeId, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException($"Service \"{name}\" is owned by another peer.");
                var entry = new HostedServiceEntry(name, request.Description, context.Space.SpaceId, member.NodeId, request.Endpoint, null);
                _services[key] = entry;
                return new(true, Service: entry.ToInfo());
            }
            case "unregister":
            {
                if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("service unregister requires name.");
                var key = (context.Space.SpaceId, request.Name.Trim());
                if (!_services.TryGetValue(key, out var existing)) throw new FileNotFoundException($"Service not found: {request.Name}");
                if (!string.Equals(existing.OwnerNodeId, member.NodeId, StringComparison.Ordinal) && !string.Equals(context.Space.OwnerNodeId, member.NodeId, StringComparison.Ordinal))
                    throw new UnauthorizedAccessException($"Peer {member.NodeId} cannot unregister service \"{request.Name}\".");
                _services.TryRemove(key, out _);
                return new(true, Service: existing.ToInfo());
            }
            case "discover":
            {
                var services = _services.Values
                    .Where(s => s.SpaceId is null || string.Equals(s.SpaceId, context.Space.SpaceId, StringComparison.Ordinal))
                    .Select(s => s.ToInfo())
                    .OrderBy(s => s.Name, StringComparer.Ordinal)
                    .ToList();
                return new(true, Services: services);
            }
            case "invoke":
            {
                if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("service invoke requires name.");
                var name = request.Name.Trim();
                if (!_services.TryGetValue((context.Space.SpaceId, name), out var entry) && !_services.TryGetValue(("", name), out entry))
                    throw new FileNotFoundException($"Service \"{name}\" is not registered in space {context.Space.SpaceId}.");
                if (entry.Handler is null)
                    throw new InvalidOperationException($"Service \"{name}\" has no invokable host handler (endpoint={entry.Endpoint ?? "none"}).");
                var result = await entry.Handler(request.ArgumentsJson, ct).ConfigureAwait(false);
                return new(true, Service: entry.ToInfo(), Result: result);
            }
            default:
                throw new ArgumentException($"Unsupported hosted service operation \"{request.Op}\".");
        }
    }

    private async Task<string> RunAgentInvocationAsync(HostShareAgentInvocation invocation, CancellationToken ct)
    {
        if (_agentExecutor is not null)
            return await _agentExecutor(invocation, ct).ConfigureAwait(false);
        var registry = _runtimeContext?.Get<AgentRegistry>(AgentRegistry.ServiceName, false)
            ?? throw new InvalidOperationException("Agent service is not configured on this HostShare runtime.");
        var handle = await registry.Create(new CreateAgentOptions(Cwd: invocation.WorkingDirectory), ct).ConfigureAwait(false);
        try
        {
            var startSeq = handle.Agent.Session.Seq;
            using var cancelReg = ct.Register(() => handle.Agent.Cancel(new AgentCancelCause.User()));
            handle.Agent.Followup(MessageFactory.CreateUserText(invocation.Prompt));
            await handle.Agent.WhenIdle().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return CollectAgentOutput(handle.Agent.Session, startSeq);
        }
        finally { handle.Dispose.Dispose(); }
    }

    private static string CollectAgentOutput(Session session, long startSeq)
    {
        var output = new StringBuilder();
        TurnEndReason? reason = null;
        foreach (var sessionEvent in session.SnapshotEvents(startSeq))
        {
            if (sessionEvent.Data is TurnEndPayload turnEnd) reason = turnEnd.Reason;
            else if (sessionEvent.Data is AssistantMessagePayload assistant)
                foreach (var block in assistant.Message.Content.OfType<TextBlock>()) output.Append(block.Text);
        }
        if (reason is TurnEndReason.Interrupted or TurnEndReason.Aborted)
            throw new OperationCanceledException("Agent execution was cancelled.");
        if (reason is not TurnEndReason.Completed and not TurnEndReason.MaxTokens)
            throw new InvalidOperationException($"Agent turn ended with {reason?.ToString() ?? "no completion"}.");
        return output.ToString();
    }

    private static async Task<HostShareExecResponse> RunShellCommandAsync(
        string command, string cwd, int? timeoutMs, IReadOnlyDictionary<string, string?>? env, CancellationToken ct)
    {
        var timeout = Math.Clamp(timeoutMs ?? DefaultExecTimeoutMs, MinExecTimeoutMs, MaxExecTimeoutMs);
        var startInfo = BuildStartInfo(command, null, cwd, env);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start command process.");
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(timeout);
        using var killReg = linkedCts.Token.Register(() => KillProcessTree(process));

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxProcessOutputChars, linkedCts.Token);
        var stderrTask = ReadBoundedAsync(process.StandardError, MaxProcessOutputChars, linkedCts.Token);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            KillProcessTree(process);
        }

        ct.ThrowIfCancellationRequested();
        var stdout = await SafeAwaitStringAsync(stdoutTask).ConfigureAwait(false);
        var stderr = await SafeAwaitStringAsync(stderrTask).ConfigureAwait(false);
        return new(true, ExitCode: timedOut ? null : process.ExitCode, TimedOut: timedOut, Stdout: stdout, Stderr: stderr);
    }

    private static ProcessStartInfo BuildStartInfo(
        string command, IReadOnlyList<string>? arguments, string cwd, IReadOnlyDictionary<string, string?>? env)
    {
        ProcessStartInfo psi;
        if (arguments is { Count: > 0 })
        {
            psi = new(command);
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        }
        else if (OperatingSystem.IsWindows())
        {
            psi = new("cmd.exe");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi = new("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        psi.WorkingDirectory = cwd;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        HostShareGuard.ScrubProcessStartInfo(psi, env);
        return psi;
    }

    private static async Task PumpShellInputAsync(HostShareMuxStream stream, PtySession ptySession, CancellationTokenSource shellCts)
    {
        try
        {
            while (!shellCts.IsCancellationRequested)
            {
                var frame = await HostShareFraming.ReadTaggedFrameAsync(stream, HostShareFraming.MaxControlFrameBytes, shellCts.Token).ConfigureAwait(false);
                if (frame is null) { await shellCts.CancelAsync().ConfigureAwait(false); break; }
                var (tag, payload) = frame.Value;
                if (tag == HostShareFraming.TagData && payload.Length > 0)
                    await ptySession.WriteAsync(payload, shellCts.Token).ConfigureAwait(false);
                else if (tag == HostShareFraming.TagControl)
                {
                    var resize = System.Text.Json.JsonSerializer.Deserialize(payload, HostShareServiceJsonContext.Default.HostShareShellResize);
                    if (resize is not null && resize.Rows > 0 && resize.Columns > 0) ptySession.Resize(resize.Rows, resize.Columns);
                }
                else if (tag == HostShareFraming.TagClose)
                {
                    break;
                }
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private static async Task PumpShellOutputAsync(HostShareMuxStream stream, PtySession ptySession, SemaphoreSlim writeGate, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await ptySession.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read <= 0) break;
                await HostShareFraming.WriteTaggedFrameAsync(stream, HostShareFraming.TagData, buffer.AsMemory(0, read), writeGate, ct).ConfigureAwait(false);
            }
            if (!ct.IsCancellationRequested)
            {
                try { await ptySession.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); } catch { }
                var exitBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new HostShareShellExit(ptySession.ExitCode), HostShareServiceJsonContext.Default.HostShareShellExit);
                await HostShareFraming.WriteTaggedFrameAsync(stream, HostShareFraming.TagExit, exitBytes, writeGate, ct).ConfigureAwait(false);
                await stream.CloseWriteAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private static async Task RelayMuxToTcpAsync(HostShareMuxStream mux, NetworkStream tcpStream, TcpClient tcp, CancellationToken ct)
    {
        try
        {
            await mux.CopyToAsync(tcpStream, ct).ConfigureAwait(false);
            try { tcp.Client.Shutdown(SocketShutdown.Send); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
    }

    private static async Task RelayTcpToMuxAsync(NetworkStream tcpStream, HostShareMuxStream mux, CancellationToken ct)
    {
        try
        {
            await tcpStream.CopyToAsync(mux, ct).ConfigureAwait(false);
            await mux.CloseWriteAsync().ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or SocketException) { }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var chunk = new char[4096];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(chunk.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0) break;
                var take = Math.Min(read, maxChars - builder.Length);
                if (take > 0) builder.Append(chunk, 0, take);
            }
        }
        catch (OperationCanceledException) { }
        return builder.ToString();
    }

    private static async Task<string> SafeAwaitStringAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); }
        catch { return ""; }
    }

    private static void KillProcessTree(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static HostShareFileStat BuildStat(string path)
    {
        var isLink = new FileInfo(path).LinkTarget is not null;
        FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        if (!info.Exists && !isLink) return new(path, false);
        var size = info is FileInfo { Exists: true } f ? f.Length : 0;
        return new(path, true, info is DirectoryInfo, isLink, size, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds());
    }

    private ProcessRecord RequireProcess(string spaceId, string? processId)
    {
        if (string.IsNullOrWhiteSpace(processId)) throw new ArgumentException("processId is required.");
        if (!_processes.TryGetValue(processId, out var record) || !string.Equals(record.SpaceId, spaceId, StringComparison.Ordinal))
            throw new FileNotFoundException($"Managed process not found: {processId}");
        return record;
    }

    private AgentTaskRecord RequireAgentTask(string spaceId, string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) throw new ArgumentException("taskId is required.");
        if (!_agentTasks.TryGetValue(taskId, out var record) || !string.Equals(record.SpaceId, spaceId, StringComparison.Ordinal))
            throw new FileNotFoundException($"Agent task not found: {taskId}");
        return record;
    }

    private sealed class ProcessRecord
    {
        private readonly Process _process;
        private readonly HostShareLease _lease;
        private readonly CancellationTokenRegistration _leaseReg;
        private readonly Lock _logGate = new();
        private readonly StringBuilder _stdout = new();
        private readonly StringBuilder _stderr = new();
        private readonly long _startedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private string _status = "Running";
        private int? _exitCode;
        private long? _exitedMs;
        private int _stopped;

        public ProcessRecord(string processId, string spaceId, string command, string workdir, Process process, HostShareLease lease)
        {
            ProcessId = processId; SpaceId = spaceId; Command = command; Workdir = workdir;
            _process = process; _lease = lease;
            _leaseReg = lease.Token.Register(() => _ = StopAsync());
        }

        public string ProcessId { get; }
        public string SpaceId { get; }
        public string Command { get; }
        public string Workdir { get; }

        public void BeginCapture()
        {
            _ = PumpAsync(_process.StandardOutput, _stdout);
            _ = PumpAsync(_process.StandardError, _stderr);
            _ = WaitAsync();
        }

        public HostShareProcessInfo Snapshot()
        {
            lock (_logGate) return new(ProcessId, SpaceId, Command, Workdir, _status, _exitCode, _startedMs, _exitedMs);
        }

        public (string Stdout, string Stderr) ReadLogs(int? tailLines)
        {
            lock (_logGate) return (Tail(_stdout.ToString(), tailLines), Tail(_stderr.ToString(), tailLines));
        }

        public async Task StopAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
            KillProcessTree(_process);
            try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            lock (_logGate)
            {
                _status = "Stopped";
                try { if (_process.HasExited) _exitCode = _process.ExitCode; } catch { }
                _exitedMs ??= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            _leaseReg.Dispose();
            _lease.Dispose();
        }

        private async Task PumpAsync(StreamReader reader, StringBuilder target)
        {
            var buf = new char[4096];
            try
            {
                while (true)
                {
                    var n = await reader.ReadAsync(buf.AsMemory()).ConfigureAwait(false);
                    if (n <= 0) break;
                    lock (_logGate)
                    {
                        if (target.Length > MaxProcessOutputChars) target.Remove(0, target.Length - MaxProcessOutputChars / 2);
                        target.Append(buf, 0, n);
                    }
                }
            }
            catch { }
        }

        private async Task WaitAsync()
        {
            try { await _process.WaitForExitAsync().ConfigureAwait(false); } catch { }
            lock (_logGate)
            {
                if (_status == "Running") _status = "Exited";
                try { if (_process.HasExited) _exitCode ??= _process.ExitCode; } catch { }
                _exitedMs ??= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            _leaseReg.Dispose();
            _lease.Dispose();
        }

        private static string Tail(string text, int? lines)
        {
            if (lines is not > 0 || text.Length == 0) return text;
            var split = text.Split('\n');
            return split.Length <= lines.Value ? text : string.Join('\n', split[^lines.Value..]);
        }
    }

    private sealed class AgentTaskRecord
    {
        private readonly string _taskId;
        private readonly string _spaceId;
        private readonly HostShareLease _lease;
        private readonly CancellationTokenSource _cts;
        private readonly Lock _gate = new();
        private readonly long _startedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private string _status = "Running";
        private string? _output;
        private string? _error;
        private long? _finishedMs;
        private Task? _runTask;

        public AgentTaskRecord(string taskId, string spaceId, HostShareLease lease)
        {
            _taskId = taskId; _spaceId = spaceId; _lease = lease;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(lease.Token);
        }

        public string SpaceId => _spaceId;

        public void Start(Func<CancellationToken, Task<string>> runner) => _runTask = ObserveAsync(runner(_cts.Token));

        public async Task CancelAsync()
        {
            lock (_gate) if (_status == "Running") _status = "Cancelled";
            try { await _cts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
            if (_runTask is not null) try { await _runTask.ConfigureAwait(false); } catch { }
        }

        public HostShareAgentTaskInfo Snapshot()
        {
            lock (_gate) return new(_taskId, _spaceId, _status, _output, _error, _startedMs, _finishedMs);
        }

        private async Task ObserveAsync(Task<string> runner)
        {
            try
            {
                var result = await runner.ConfigureAwait(false);
                lock (_gate) { _output = result; _status = "Completed"; _finishedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
            }
            catch (OperationCanceledException)
            {
                lock (_gate) { _status = "Cancelled"; _finishedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
            }
            catch (Exception error)
            {
                lock (_gate) { _status = "Failed"; _error = error.Message; _finishedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }
            }
            finally { _cts.Dispose(); _lease.Dispose(); }
        }
    }

    private sealed record HostedServiceEntry(
        string Name, string? Description, string? SpaceId, string OwnerNodeId, string? Endpoint,
        Func<string?, CancellationToken, Task<string>>? Handler)
    {
        public HostShareHostedServiceInfo ToInfo() => new(Name, Description, SpaceId, OwnerNodeId, Endpoint, Handler is not null);
    }

    private sealed class ServiceRegistration(Action unregister) : IDisposable
    {
        private int _disposed;
        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) unregister(); }
    }
}
