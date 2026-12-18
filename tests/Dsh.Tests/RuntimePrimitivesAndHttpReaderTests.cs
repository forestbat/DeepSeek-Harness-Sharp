using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dsh.Runtime;
using Dsh.Transport;
using Nerdbank.Streams;
using RuntimeOwnerOnlyFiles = Dsh.Runtime.OwnerOnlyStorage;
using TransportOwnerOnlyFiles = Dsh.Transport.OwnerOnlyFiles;

namespace Dsh.Tests;

/** Unit tests for zero-dependency Dsh.Runtime primitives and the enhanced Dsh.Transport HttpRequestReader. */
public sealed class RuntimePrimitivesAndHttpReaderTests : IDisposable
{
    private sealed record TestSnapshot(string Name, int Revision);

    private static readonly JsonTypeInfo<TestSnapshot> SnapshotTypeInfo =
        (JsonTypeInfo<TestSnapshot>)new JsonSerializerOptions
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
        }.GetTypeInfo(typeof(TestSnapshot));

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"dsh-rt-primitives-{Guid.NewGuid():N}");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void OwnerOnlyFiles_WritesOverwritesAndAppliesOwnerOnlyPermissions()
    {
        var nestedDir = Path.Combine(_tempRoot, "nested", "state");
        var filePath = Path.Combine(nestedDir, "snapshot.json");

        RuntimeOwnerOnlyFiles.WriteJson(filePath, new TestSnapshot("first", 1), SnapshotTypeInfo);
        var (first, _) = RuntimeOwnerOnlyFiles.ReadJsonWithVerifiedStamp(filePath, SnapshotTypeInfo);
        Assert.Equal(new TestSnapshot("first", 1), first);
        Assert.Empty(Directory.GetFiles(nestedDir, "*.tmp"));

        TransportOwnerOnlyFiles.WriteAtomic(filePath, JsonSerializer.SerializeToUtf8Bytes(new TestSnapshot("second", 2), SnapshotTypeInfo));
        var (second, _) = RuntimeOwnerOnlyFiles.ReadJsonWithVerifiedStamp(filePath, SnapshotTypeInfo);
        Assert.Equal(new TestSnapshot("second", 2), second);
        Assert.Empty(Directory.GetFiles(nestedDir, "*.tmp"));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(nestedDir));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(filePath));
        }
    }

    [Fact]
    public async Task OwnerOnlyFiles_HandlesMissingEmptyCorruptedVerifiedStampsAndNdjson()
    {
        var missingPath = Path.Combine(_tempRoot, "missing.json");
        Assert.Null(RuntimeOwnerOnlyFiles.ReadJsonWithVerifiedStamp(missingPath, SnapshotTypeInfo).Value);
        Assert.Equal(FileStatStamp.Missing, RuntimeOwnerOnlyFiles.ReadStatStamp(null));
        Assert.Equal(FileStatStamp.Missing, RuntimeOwnerOnlyFiles.ReadStatStamp(missingPath));

        var (missingText, missingStamp) = RuntimeOwnerOnlyFiles.ReadTextWithVerifiedStamp(missingPath);
        Assert.Null(missingText);
        Assert.Equal(FileStatStamp.Missing, missingStamp);

        Directory.CreateDirectory(_tempRoot);
        var emptyPath = Path.Combine(_tempRoot, "empty.json");
        await File.WriteAllBytesAsync(emptyPath, [], Ct);
        Assert.Null(RuntimeOwnerOnlyFiles.ReadJsonWithVerifiedStamp(emptyPath, SnapshotTypeInfo).Value);

        var (emptyText, emptyStamp) = RuntimeOwnerOnlyFiles.ReadTextWithVerifiedStamp(emptyPath);
        Assert.Equal(string.Empty, emptyText);
        Assert.True(emptyStamp.Exists);
        Assert.Equal(0, emptyStamp.Length);

        var corruptPath = Path.Combine(_tempRoot, "corrupt.json");
        await File.WriteAllTextAsync(corruptPath, "{not valid json", Ct);
        Assert.ThrowsAny<JsonException>(() => RuntimeOwnerOnlyFiles.ReadJsonWithVerifiedStamp(corruptPath, SnapshotTypeInfo));

        var validPath = Path.Combine(_tempRoot, "verified.json");
        RuntimeOwnerOnlyFiles.WriteJson(validPath, new TestSnapshot("verified", 7), SnapshotTypeInfo);
        var (verifiedValue, verifiedStamp) = RuntimeOwnerOnlyFiles.ReadJsonWithVerifiedStamp(validPath, SnapshotTypeInfo);
        Assert.Equal(new TestSnapshot("verified", 7), verifiedValue);
        Assert.True(verifiedStamp.Exists);
        Assert.Equal(new FileInfo(validPath).Length, verifiedStamp.Length);

        var logPath = Path.Combine(_tempRoot, "events", "log.jsonl");
        RuntimeOwnerOnlyFiles.AppendJsonLine(logPath, new TestSnapshot("a", 1), SnapshotTypeInfo);
        RuntimeOwnerOnlyFiles.AppendJsonLine(logPath, new TestSnapshot("b", 2), SnapshotTypeInfo);
        var lines = await File.ReadAllLinesAsync(logPath, Ct);
        Assert.Equal(2, lines.Length);
        Assert.Equal(new TestSnapshot("a", 1), JsonSerializer.Deserialize(lines[0], SnapshotTypeInfo));
        Assert.Equal(new TestSnapshot("b", 2), JsonSerializer.Deserialize(lines[1], SnapshotTypeInfo));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(logPath));
    }

    [Fact]
    public void OwnerOnlyFiles_AcquireLock_BlocksConcurrentHolderUntilReleased()
    {
        var targetPath = Path.Combine(_tempRoot, "locks", "data.json");
        using (var held = RuntimeOwnerOnlyFiles.AcquireLock(targetPath, createDirectory: true, timeout: TimeSpan.FromSeconds(1)))
        {
            Assert.NotNull(held);
            Assert.Throws<IOException>(() =>
                RuntimeOwnerOnlyFiles.AcquireLock(targetPath, createDirectory: false, timeout: TimeSpan.FromMilliseconds(30)));
        }

        using var reacquired = RuntimeOwnerOnlyFiles.AcquireLock(targetPath, createDirectory: false, timeout: TimeSpan.FromSeconds(1));
        Assert.NotNull(reacquired);
    }

    [Fact]
    public void DisposeBag_DisposesInOrderIsIdempotentAndDisposesLateAdditions()
    {
        var order = new List<string>();
        var bag = new DisposeBag(new CallbackDisposable(() => order.Add("init")));
        bag.Add(new CallbackDisposable(() => order.Add("second")));
        bag.Add(new CallbackDisposable(() => order.Add("third")));

        Assert.Throws<ArgumentNullException>(() => bag.Add(null!));

        bag.Dispose();
        bag.Dispose();
        Assert.Equal(["init", "second", "third"], order);

        var lateDisposed = 0;
        bag.Add(new CallbackDisposable(() => lateDisposed++));
        Assert.Equal(1, lateDisposed);

        var callbackCount = 0;
        var cb = new CallbackDisposable(() => callbackCount++);
        cb.Dispose();
        cb.Dispose();
        Assert.Equal(1, callbackCount);
    }

    [Fact]
    public void DisposeBag_PropagatesExceptionAndRemainsDisposed()
    {
        var secondCalled = false;
        var bag = new DisposeBag(
            new CallbackDisposable(() => throw new InvalidOperationException("boom")),
            new CallbackDisposable(() => secondCalled = true));

        Assert.Throws<InvalidOperationException>(() => bag.Dispose());
        Assert.False(secondCalled);

        bag.Dispose();
        Assert.False(secondCalled);
    }

    [Fact]
    public async Task HttpRequestReader_ReturnsNullOnEmptyStreamAndParsesQueryHeadersAndLargeContentLength()
    {
        await using var empty = new MemoryStream([]);
        Assert.Null(await HttpRequestReader.ReadAsync(empty, Ct));

        var payload = new string('Z', 100_000);
        var raw = Encoding.ASCII.GetBytes(
            $"POST /items/upload?name=hello+world&tag=a%26b HTTP/1.1\r\n" +
            $"Host: localhost\r\n" +
            $"X-Tag: one\r\n" +
            $"X-Tag: two\r\n" +
            $"Content-Length: {payload.Length}\r\n\r\n" +
            payload);

        await using var stream = new MemoryStream(raw);
        var request = await HttpRequestReader.ReadAsync(stream, Ct, maxBodyBytes: 120_000);
        Assert.NotNull(request);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/items/upload", request.Path);
        Assert.Equal("name=hello+world&tag=a%26b", request.Query);
        Assert.Equal("hello world", request.QueryValue("name"));
        Assert.Equal("a&b", request.QueryValue("tag"));
        Assert.Null(request.QueryValue("missing"));
        Assert.Equal("one, two", request.Header("x-tag"));
        Assert.Equal(payload, Encoding.ASCII.GetString(request.Body));
    }

    [Fact]
    public async Task HttpRequestReader_ReadsChunkedBodyWithExtensionsAndTrailers()
    {
        const string raw =
            "POST /stream HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Transfer-Encoding: chunked\r\n\r\n" +
            "5;ext=1;foo=\"bar\"\r\n" +
            "Hello\r\n" +
            "7;mode=fast\r\n" +
            ", world\r\n" +
            "0;final=true\r\n" +
            "X-Checksum: deadbeef\r\n" +
            "X-Trailer: done\r\n" +
            "\r\n";

        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw));
        var head = await HttpRequestReader.ReadHeadAsync(stream, Ct);
        Assert.NotNull(head);
        Assert.True(head.IsChunked);
        Assert.Null(head.ContentLength);

        var body = await HttpRequestReader.ReadBodyAsync(stream, head, maxBodyBytes: 64, allowChunked: true, cancellationToken: Ct);
        Assert.Equal("Hello, world", Encoding.ASCII.GetString(body));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HttpRequestReader_AcknowledgesExpect100ContinueOnlyWhenAccepted(bool chunked)
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        await using var _client = clientStream;
        await using var _server = serverStream;

        var headText = chunked
            ? "POST /expect HTTP/1.1\r\nHost: localhost\r\nExpect: 100-continue\r\nTransfer-Encoding: chunked\r\n\r\n"
            : "POST /expect HTTP/1.1\r\nHost: localhost\r\nExpect: 100-continue\r\nContent-Length: 5\r\n\r\n";
        await clientStream.WriteAsync(Encoding.ASCII.GetBytes(headText), Ct);
        await clientStream.FlushAsync(Ct);

        var serverReadTask = HttpRequestReader.ReadAsync(serverStream, Ct, maxBodyBytes: 1024, allowChunked: true, allowExpectContinue: true);

        const string expectedAck = "HTTP/1.1 100 Continue\r\n\r\n";
        var ackBuffer = new byte[expectedAck.Length];
        await clientStream.ReadExactlyAsync(ackBuffer, Ct);
        Assert.Equal(expectedAck, Encoding.ASCII.GetString(ackBuffer));

        var bodyWire = chunked ? "5\r\nhello\r\n0\r\n\r\n" : "hello";
        await clientStream.WriteAsync(Encoding.ASCII.GetBytes(bodyWire), Ct);
        await clientStream.FlushAsync(Ct);

        var request = await serverReadTask;
        Assert.NotNull(request);
        Assert.Equal("hello", Encoding.ASCII.GetString(request.Body));
    }

    [Fact]
    public async Task HttpRequestReader_RejectsOversizedBodiesWithHttpBodyTooLargeException_WithoutSendingContinue()
    {
        var (clientStream, serverStream) = FullDuplexStream.CreatePair();
        await using var _client = clientStream;
        await using var _server = serverStream;

        const string oversizedContentLength =
            "POST /big HTTP/1.1\r\nHost: localhost\r\nExpect: 100-continue\r\nContent-Length: 2048\r\n\r\n";
        await clientStream.WriteAsync(Encoding.ASCII.GetBytes(oversizedContentLength), Ct);
        await clientStream.FlushAsync(Ct);

        await Assert.ThrowsAsync<HttpBodyTooLargeException>(() =>
            HttpRequestReader.ReadAsync(serverStream, Ct, maxBodyBytes: 1024, allowExpectContinue: true));
        serverStream.Dispose();

        // Client stream must observe EOF with zero 100-Continue bytes written.
        var buffer = new byte[32];
        Assert.Equal(0, await clientStream.ReadAsync(buffer, Ct));

        const string oversizedChunked =
            "POST /big-chunk HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n" +
            "4\r\nabcd\r\n" +
            "5\r\nefghi\r\n" +
            "0\r\n\r\n";
        await using var chunkedStream = new MemoryStream(Encoding.ASCII.GetBytes(oversizedChunked));
        await Assert.ThrowsAsync<HttpBodyTooLargeException>(() =>
            HttpRequestReader.ReadAsync(chunkedStream, Ct, maxBodyBytes: 8, allowChunked: true));
    }

    [Theory]
    [InlineData("GET relative HTTP/1.1\r\nHost: localhost\r\n\r\n", false)]
    [InlineData("GET /ok HTTP/2.0\r\nHost: localhost\r\n\r\n", false)]
    [InlineData("GET /ok HTTP/1.1\r\nBrokenHeader\r\n\r\n", false)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nContent-Length: abc\r\n\r\n", false)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n", false)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: gzip\r\n\r\n", true)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\nContent-Length: 0\r\n\r\n", true)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\nZZ\r\n\r\n", true)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nabcEXTRA\r\n0\r\n\r\n", true)]
    [InlineData("POST /ok HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n0\r\nBadTrailerWithoutColon\r\n\r\n", true)]
    public async Task HttpRequestReader_RejectsMalformedFramingAndChunkLines(string wire, bool allowChunked)
    {
        await using var stream = new MemoryStream(Encoding.ASCII.GetBytes(wire));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            HttpRequestReader.ReadAsync(stream, Ct, maxBodyBytes: 1024, allowChunked: allowChunked));
    }

    private sealed class SlowChunkStream(byte[] data, int maxChunkBytes) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var available = Math.Min(Math.Min(count, maxChunkBytes), data.Length - _offset);
            if (available <= 0)
                return 0;
            data.AsSpan(_offset, available).CopyTo(buffer.AsSpan(offset));
            _offset += available;
            return available;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var available = Math.Min(Math.Min(buffer.Length, maxChunkBytes), data.Length - _offset);
            if (available <= 0)
                return ValueTask.FromResult(0);
            data.AsSpan(_offset, available).CopyTo(buffer.Span);
            _offset += available;
            return ValueTask.FromResult(available);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task HttpRequestReader_FixedLengthBody_ExactReadAcrossFragmentsAndSizeCap()
    {
        var payload = Enumerable.Range(0, 2500).Select(i => (byte)(i % 251)).ToArray();
        var headBytes = Encoding.ASCII.GetBytes($"POST /fixed HTTP/1.1\r\nHost: localhost\r\nContent-Length: {payload.Length}\r\n\r\n");
        var wire = new byte[headBytes.Length + payload.Length];
        headBytes.CopyTo(wire, 0);
        payload.CopyTo(wire, headBytes.Length);

        await using var fragmented = new SlowChunkStream(wire, maxChunkBytes: 7);
        var request = await HttpRequestReader.ReadAsync(fragmented, Ct, maxBodyBytes: payload.Length);
        Assert.NotNull(request);
        Assert.Equal(payload.Length, request.Body.Length);
        Assert.Equal(payload, request.Body);

        await using var oversized = new SlowChunkStream(wire, maxChunkBytes: 64);
        await Assert.ThrowsAsync<HttpBodyTooLargeException>(() =>
            HttpRequestReader.ReadAsync(oversized, Ct, maxBodyBytes: payload.Length - 1));
    }

    [Fact]
    public void StampedJsonFile_AndSyncAppendJsonLine_RoundTripAndDeleteCleanly()
    {
        var statePath = Path.Combine(_tempRoot, "stamped", "doc.json");
        var file = new StampedJsonFile<TestSnapshot>(statePath, SnapshotTypeInfo, static () => new TestSnapshot("empty", 0));

        Assert.True(file.IsBacked);
        var (missingChanged, _) = file.Refresh();
        Assert.False(missingChanged);

        file.Write(new TestSnapshot("alpha", 1));
        Assert.True(file.MatchesDiskStamp());

        var external = new StampedJsonFile<TestSnapshot>(statePath, SnapshotTypeInfo, static () => new TestSnapshot("empty", 0));
        var (changed, reloaded) = external.Refresh();
        Assert.True(changed);
        Assert.Equal(new TestSnapshot("alpha", 1), reloaded);

        external.Delete();
        Assert.False(File.Exists(statePath));
        var (deletedChanged, deletedValue) = file.Refresh();
        Assert.True(deletedChanged);
        Assert.Equal(new TestSnapshot("empty", 0), deletedValue);

        var logPath = Path.Combine(_tempRoot, "stamped", "append.jsonl");
        RuntimeOwnerOnlyFiles.AppendJsonLine(logPath, new TestSnapshot("line1", 10), SnapshotTypeInfo);
        RuntimeOwnerOnlyFiles.AppendJsonLine(logPath, new TestSnapshot("line2", 20), SnapshotTypeInfo);
        var lines = File.ReadAllLines(logPath);
        Assert.Equal(2, lines.Length);
        Assert.Equal(new TestSnapshot("line2", 20), JsonSerializer.Deserialize(lines[1], SnapshotTypeInfo));
    }
}
