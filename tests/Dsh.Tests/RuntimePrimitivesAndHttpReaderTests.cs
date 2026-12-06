using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Dsh.Runtime;
using Dsh.Transport;
using Nerdbank.Streams;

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
    public async Task OwnerOnlyAtomicFile_WritesOverwritesAndAppliesOwnerOnlyPermissions()
    {
        var nestedDir = Path.Combine(_tempRoot, "nested", "state");
        var filePath = Path.Combine(nestedDir, "snapshot.json");

        OwnerOnlyAtomicFile.WriteJson(filePath, new TestSnapshot("first", 1), SnapshotTypeInfo);
        var first = OwnerOnlyAtomicFile.ReadJson(filePath, SnapshotTypeInfo);
        Assert.Equal(new TestSnapshot("first", 1), first);
        Assert.Empty(Directory.GetFiles(nestedDir, "*.tmp"));

        await OwnerOnlyAtomicFile.WriteJsonAsync(filePath, new TestSnapshot("second", 2), SnapshotTypeInfo, Ct);
        var second = OwnerOnlyAtomicFile.ReadJson(filePath, SnapshotTypeInfo);
        Assert.Equal(new TestSnapshot("second", 2), second);
        Assert.Empty(Directory.GetFiles(nestedDir, "*.tmp"));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(nestedDir));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(filePath));
        }
    }

    [Fact]
    public async Task OwnerOnlyAtomicFile_HandlesMissingEmptyCorruptedVerifiedStampsAndNdjson()
    {
        var missingPath = Path.Combine(_tempRoot, "missing.json");
        Assert.Null(OwnerOnlyAtomicFile.ReadJson(missingPath, SnapshotTypeInfo));
        Assert.Equal(FileStatStamp.Missing, OwnerOnlyAtomicFile.ReadStatStamp(null));
        Assert.Equal(FileStatStamp.Missing, OwnerOnlyAtomicFile.ReadStatStamp(missingPath));

        var (missingText, missingStamp) = OwnerOnlyAtomicFile.ReadTextWithVerifiedStamp(missingPath);
        Assert.Null(missingText);
        Assert.Equal(FileStatStamp.Missing, missingStamp);

        Directory.CreateDirectory(_tempRoot);
        var emptyPath = Path.Combine(_tempRoot, "empty.json");
        await File.WriteAllBytesAsync(emptyPath, [], Ct);
        Assert.Null(OwnerOnlyAtomicFile.ReadJson(emptyPath, SnapshotTypeInfo));

        var (emptyText, emptyStamp) = OwnerOnlyAtomicFile.ReadTextWithVerifiedStamp(emptyPath);
        Assert.Equal(string.Empty, emptyText);
        Assert.True(emptyStamp.Exists);
        Assert.Equal(0, emptyStamp.Length);

        var corruptPath = Path.Combine(_tempRoot, "corrupt.json");
        await File.WriteAllTextAsync(corruptPath, "{not valid json", Ct);
        Assert.ThrowsAny<JsonException>(() => OwnerOnlyAtomicFile.ReadJson(corruptPath, SnapshotTypeInfo));

        var validPath = Path.Combine(_tempRoot, "verified.json");
        OwnerOnlyAtomicFile.WriteJson(validPath, new TestSnapshot("verified", 7), SnapshotTypeInfo);
        var (verifiedValue, verifiedStamp) = OwnerOnlyAtomicFile.ReadJsonWithVerifiedStamp(validPath, SnapshotTypeInfo);
        Assert.Equal(new TestSnapshot("verified", 7), verifiedValue);
        Assert.True(verifiedStamp.Exists);
        Assert.Equal(new FileInfo(validPath).Length, verifiedStamp.Length);

        var logPath = Path.Combine(_tempRoot, "events", "log.jsonl");
        await OwnerOnlyAtomicFile.AppendJsonLineAsync(logPath, new TestSnapshot("a", 1), SnapshotTypeInfo, Ct);
        await OwnerOnlyAtomicFile.AppendJsonLineAsync(logPath, new TestSnapshot("b", 2), SnapshotTypeInfo, Ct);
        var lines = await File.ReadAllLinesAsync(logPath, Ct);
        Assert.Equal(2, lines.Length);
        Assert.Equal(new TestSnapshot("a", 1), JsonSerializer.Deserialize(lines[0], SnapshotTypeInfo));
        Assert.Equal(new TestSnapshot("b", 2), JsonSerializer.Deserialize(lines[1], SnapshotTypeInfo));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(logPath));
    }

    [Fact]
    public async Task OwnerOnlyAtomicFile_AcquireLock_BlocksConcurrentHolderUntilReleased()
    {
        var targetPath = Path.Combine(_tempRoot, "locks", "data.json");
        using (var held = OwnerOnlyAtomicFile.AcquireLock(targetPath, createDirectory: true, timeout: TimeSpan.FromSeconds(1)))
        {
            Assert.NotNull(held);
            Assert.Throws<IOException>(() =>
                OwnerOnlyAtomicFile.AcquireLock(targetPath, createDirectory: false, timeout: TimeSpan.FromMilliseconds(30)));
        }

        await using var reacquired = await OwnerOnlyAtomicFile.AcquireLockAsync(targetPath, Ct, createDirectory: false, timeout: TimeSpan.FromSeconds(1));
        Assert.NotNull(reacquired);
    }

    [Fact]
    public async Task RevisionSnapshotPersister_RoundtripsAndSkipsSupersededFlushes()
    {
        var path = Path.Combine(_tempRoot, "persister", "state.json");
        using var persister = new RevisionSnapshotPersister<TestSnapshot>();

        var writeCount = 0;
        var rev1 = persister.MarkDirty();
        var rev2 = persister.MarkDirty();

        persister.FlushSync(rev1, path, () => new TestSnapshot("latest", 2), (p, value) =>
        {
            writeCount++;
            OwnerOnlyAtomicFile.WriteJson(p, value, SnapshotTypeInfo);
        });
        Assert.Equal(1, writeCount);
        Assert.Equal(new TestSnapshot("latest", 2), OwnerOnlyAtomicFile.ReadJson(path, SnapshotTypeInfo));

        // rev2 was already covered when FlushSync(rev1) captured _currentRevision = rev2.
        persister.FlushSync(rev2, path, () => new TestSnapshot("redundant", 99), (p, value) =>
        {
            writeCount++;
            OwnerOnlyAtomicFile.WriteJson(p, value, SnapshotTypeInfo);
        });
        Assert.Equal(1, writeCount);

        var rev3 = persister.MarkDirty();
        await persister.FlushAsync(
            rev3,
            path,
            () => new TestSnapshot("async", 3),
            async (p, value, ct) =>
            {
                writeCount++;
                await OwnerOnlyAtomicFile.WriteJsonAsync(p, value, SnapshotTypeInfo, ct);
            },
            Ct);

        Assert.Equal(2, writeCount);
        Assert.Equal(new TestSnapshot("async", 3), OwnerOnlyAtomicFile.ReadJson(path, SnapshotTypeInfo));
    }

    [Fact]
    public async Task RevisionSnapshotPersister_HandlesNullsConcurrentUpdatesAndSharedLock()
    {
        var path = Path.Combine(_tempRoot, "persister", "concurrent.json");
        using var sharedLock = new SemaphoreSlim(1, 1);

        using (var persister = new RevisionSnapshotPersister<TestSnapshot>(sharedLock))
        {
            var r0 = persister.MarkDirty();
            var captured = false;
            persister.FlushSync(r0, null, () => { captured = true; return new TestSnapshot("x", 0); }, (_, _) => { });
            Assert.False(captured);

            persister.FlushSync(r0, path, () => null, (_, _) => Assert.Fail("write should not be invoked for null snapshot"));
            Assert.False(File.Exists(path));

            var currentRevision = 0;
            var workers = Enumerable.Range(0, 8).Select(async _ =>
            {
                for (var step = 0; step < 10; step++)
                {
                    var rev = persister.MarkDirty();
                    Interlocked.Increment(ref currentRevision);
                    await persister.FlushAsync(
                        rev,
                        path,
                        () => new TestSnapshot("concurrent", Volatile.Read(ref currentRevision)),
                        (p, value, ct) => OwnerOnlyAtomicFile.WriteJsonAsync(p, value, SnapshotTypeInfo, ct),
                        Ct);
                }
            });
            await Task.WhenAll(workers);

            var finalTarget = persister.MarkDirty();
            var finalValue = Interlocked.Increment(ref currentRevision);
            await persister.FlushAsync(
                finalTarget,
                path,
                () => new TestSnapshot("concurrent", finalValue),
                (p, value, ct) => OwnerOnlyAtomicFile.WriteJsonAsync(p, value, SnapshotTypeInfo, ct),
                Ct);

            var loaded = OwnerOnlyAtomicFile.ReadJson(path, SnapshotTypeInfo);
            Assert.Equal(new TestSnapshot("concurrent", finalValue), loaded);
        }

        // A caller-supplied shared SemaphoreSlim remains owned and usable by the caller after persister disposal.
        Assert.True(sharedLock.Wait(0, Ct));
        sharedLock.Release();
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
    public void BoundedSet_EnforcesCapacityFifoEvictionAndDuplicates()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedSet<string>(0));

        var set = new BoundedSet<string>(2, StringComparer.OrdinalIgnoreCase);
        Assert.True(set.Add("Alpha"));
        Assert.True(set.Add("Beta"));
        Assert.False(set.Add("alpha"));

        // Duplicate add must not refresh insertion order; "Alpha" remains oldest and is evicted next.
        Assert.True(set.Add("Gamma"));
        Assert.False(set.Contains("Alpha"));
        Assert.True(set.Contains("BETA"));
        Assert.True(set.Contains("Gamma"));

        Assert.True(set.Remove("beta"));
        Assert.False(set.Contains("Beta"));

        set.Clear();
        Assert.False(set.Contains("Gamma"));
    }

    [Fact]
    public void BoundedCache_EnforcesCapacityPreferredEvictionAndFifoFallback()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedCache<string, int>(0));

        var cache = new BoundedCache<string, (int Value, bool Stale)>(2);
        cache.Set("a", (1, false));
        cache.Set("b", (2, true));

        // Updating an existing key keeps capacity intact without evicting other entries.
        cache.Set("a", (10, false));
        Assert.True(cache.TryGetValue("a", out var updatedA));
        Assert.Equal(10, updatedA.Value);

        // Preferred eviction removes stale "b" even though "a" was inserted earlier.
        cache.Set("c", (3, false), entry => entry.Stale);
        Assert.True(cache.TryGetValue("a", out _));
        Assert.False(cache.TryGetValue("b", out _));
        Assert.True(cache.TryGetValue("c", out _));

        // When nothing matches isEvictableFirst, FIFO oldest ("a") is evicted.
        cache.Set("d", (4, false), entry => entry.Stale);
        Assert.False(cache.TryGetValue("a", out _));
        Assert.True(cache.TryGetValue("c", out _));
        Assert.True(cache.TryGetValue("d", out _));

        cache.Clear();
        Assert.False(cache.TryGetValue("c", out _));
    }

    [Fact]
    public void WildcardPattern_MatchesExactStarsQuestionsAndCaseSensitivity()
    {
        Assert.Throws<ArgumentNullException>(() => WildcardPattern.Matches(null!, "abc"));
        Assert.Throws<ArgumentNullException>(() => WildcardPattern.Matches("abc", null!));

        Assert.True(WildcardPattern.Matches("", ""));
        Assert.False(WildcardPattern.Matches("", "a"));
        Assert.True(WildcardPattern.Matches("*", ""));
        Assert.True(WildcardPattern.Matches("***", "anything"));

        Assert.True(WildcardPattern.Matches("exact", "EXACT"));
        Assert.False(WildcardPattern.Matches("exact", "EXACT", ignoreCase: false));
        Assert.True(WildcardPattern.Matches("exact", "exact", ignoreCase: false));

        Assert.True(WildcardPattern.Matches("a?c", "abc"));
        Assert.False(WildcardPattern.Matches("a?c", "ac"));
        Assert.False(WildcardPattern.Matches("a?c", "abbc"));

        Assert.True(WildcardPattern.Matches("pre*mid?end*", "prefix-MID1end"));
        Assert.False(WildcardPattern.Matches("pre*mid?end*", "prefix-MIDend"));
        Assert.False(WildcardPattern.Matches("Foo*", "foobar", ignoreCase: false));
        Assert.True(WildcardPattern.Matches("foo*", "foobar", ignoreCase: false));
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
}
