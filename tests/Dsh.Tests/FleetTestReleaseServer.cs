using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Dsh.Tests;

/**
 * Serves one release download request over a loopback listener: the archive (200) or its absence (404).
 * The request line is recorded, and asserted when the caller names the exact request it must receive.
 */
internal sealed class FleetTestReleaseServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serve;
    private readonly string? _archive;
    private readonly string? _expectedRequest;

    public FleetTestReleaseServer(string? archive, string? expectedRequest = null)
    {
        _archive = archive;
        _expectedRequest = expectedRequest;
        _listener.Start();
        _serve = ServeAsync();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string? Request { get; private set; }

    public long BytesTransferred { get; private set; }

    public Task Transferred => _serve;

    public bool Pending => _listener.Pending();

    private async Task ServeAsync()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, TestContext.Current.CancellationToken);
        using var client = await _listener.AcceptTcpClientAsync(deadline.Token);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Request = await reader.ReadLineAsync(deadline.Token);
        while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 })
        {
        }
        if (_expectedRequest is not null)
            Assert.Equal(_expectedRequest, Request);
        if (_archive is null)
        {
            await using var missing = new StreamWriter(stream, leaveOpen: true);
            await missing.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await missing.FlushAsync(deadline.Token);
            return;
        }
        await using var file = File.OpenRead(_archive);
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {file.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, deadline.Token);
        await file.CopyToAsync(stream, deadline.Token);
        BytesTransferred = file.Position;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _serve;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally
        {
            _stop.Dispose();
        }
    }
}
