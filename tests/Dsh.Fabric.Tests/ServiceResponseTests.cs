using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Dsh.Fabric.Services;

namespace Dsh.Fabric.Tests;

public sealed class ServiceResponseTests
{
    [Theory]
    [InlineData(0, true)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    public async Task FilesReadAllowsShortResultsWhenTheDeclaredCountMatches(int count, bool eof)
    {
        var frames = new List<FabricServiceFrame> { Cbor(FabricFrameKind.Accept, new JsonArray()) };
        if (count > 0) frames.Add(Data(1, new byte[count]));
        frames.Add(Success(new JsonArray(2, count, eof)));
        var (session, stream) = Create("files", FabricServiceRequests.Read("data:/file", length: 4), frames.ToArray());
        await using (session)
        using (stream)
        {
            await DrainAsync(session);
            Assert.True(session.IsTerminal);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task FilesReadRejectsSuccessWhoseDeclaredCountDiffersFromReceivedBytes(int declared)
    {
        var scenario = Create("files", FabricServiceRequests.Read("data:/file", length: 4),
            Cbor(FabricFrameKind.Accept, new JsonArray()), Data(1, [0, 255]), Success(new JsonArray(2, declared, true)));
        await AssertFailureAsync(scenario, 32);
    }

    [Fact]
    public async Task FilesReadRejectsDataBeyondTheRequestedBound()
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file", length: 2),
            Cbor(FabricFrameKind.Accept, new JsonArray()), Data(1, [0, 255, 128]), Success(new JsonArray(2, 3, true))), 32);

    [Fact]
    public async Task FilesReadRejectsMoreThanTheNativeSmallFileBound()
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file"),
            Cbor(FabricFrameKind.Accept, new JsonArray()), Data(1, new byte[65_536]), Data(1, [255])), 25);

    [Fact]
    public async Task FilesReadTerminalWithoutDataMustDeclareZeroBytes()
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file"),
            Success(new JsonArray(2, 1, true))), 32);

    [Theory]
    [InlineData("[2,null,true]")]
    [InlineData("[2,1,null]")]
    [InlineData("[2,\"1\",true]")]
    [InlineData("[2,4294967296,true]")]
    public async Task MalformedFilesReadResultClosesTheSession(string result)
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file"),
            Success(JsonNode.Parse(result))), 2);

    [Fact]
    public async Task FilesReadAllowsEmptyCachedTerminalWithoutAdmission()
    {
        var (session, stream) = Create("files", FabricServiceRequests.Read("data:/file"), Success(new JsonArray(2, 0, true)));
        await using (session)
        using (stream)
        {
            await DrainAsync(session);
            Assert.True(session.IsTerminal);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task FilesReadRejectsOtherDataChannels(byte channel)
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file"),
            Cbor(FabricFrameKind.Accept, new JsonArray()), Data(channel, [255])), 2);

    [Theory]
    [InlineData(FabricFrameKind.End)]
    [InlineData(FabricFrameKind.Control)]
    public async Task FilesReadRejectsFramesTheNativeFilesCallerDoesNotAccept(FabricFrameKind kind)
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file"),
            Cbor(FabricFrameKind.Accept, new JsonArray()), new FabricServiceFrame(kind, new byte[] { 1 })), 2);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task PartialReadFailurePreservesTheRemoteErrorInsteadOfReportingAnIntegrityMismatch(int count)
    {
        var (session, stream) = Create("files", FabricServiceRequests.Read("data:/file", length: 2),
            Cbor(FabricFrameKind.Accept, new JsonArray()), Data(1, new byte[count]),
            Cbor(FabricFrameKind.Outcome, new JsonObject { ["0"] = 26, ["1"] = null }));
        await using (session)
        using (stream)
        {
            var error = await Assert.ThrowsAsync<FabricServiceException>(() => DrainAsync(session));
            Assert.Equal(26, error.Status);
            Assert.True(session.IsTerminal);
            Assert.False(stream.CanRead);
        }
    }

    [Fact]
    public async Task PartialReadEofWithoutOutcomeIsUnknownAndReleasesTheStream()
        => await AssertFailureAsync(Create("files", FabricServiceRequests.Read("data:/file"),
            Cbor(FabricFrameKind.Accept, new JsonArray()), Data(1, [255])), 10);

    [Fact]
    public async Task RejectionRemainsAKnownTerminalAndReleasesTheStream()
    {
        var (session, stream) = Create("service", Call(), new FabricServiceFrame(FabricFrameKind.Reject, new byte[] { 3 }));
        await using (session)
        using (stream)
        {
            var error = await Assert.ThrowsAsync<FabricServiceException>(() => session.ReadAsync(TestContext.Current.CancellationToken));
            Assert.Equal(3, error.Status);
            Assert.True(error.Rejected);
            Assert.True(session.IsTerminal);
            Assert.False(stream.CanRead);
        }
    }

    [Fact]
    public async Task HostedCallAcceptsMaximumOpaqueValuesAndBothOutputChannels()
    {
        byte[] control = [255, 0, 192, 255];
        var result = FabricCbor.Bytes(new byte[FabricServiceRequests.MaximumHostedCallResultBytes]);
        var (session, stream) = Create("service", Call(),
            Cbor(FabricFrameKind.Accept, FabricCbor.Bytes(new byte[8_192])),
            new FabricServiceFrame(FabricFrameKind.Control, control), Data(1, [0, 255]), Data(2, [128]),
            new FabricServiceFrame(FabricFrameKind.End, new byte[] { 1 }),
            new FabricServiceFrame(FabricFrameKind.End, new byte[] { 2 }), Success(result));
        await using (session)
        using (stream)
        {
            await session.ReadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(control, (await session.ReadAsync(TestContext.Current.CancellationToken)).Payload.ToArray());
            await DrainAsync(session);
            Assert.True(session.IsTerminal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedCallRejectsNonBytesAndOversizedAdmission(bool oversized)
        => await AssertFailureAsync(Create("service", Call(), Cbor(FabricFrameKind.Accept,
            oversized ? FabricCbor.Bytes(new byte[8_193]) : new JsonArray())), 2);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedCallRejectsNonBytesAndOversizedSuccess(bool oversized)
        => await AssertFailureAsync(Create("service", Call(), Success(
            oversized ? FabricCbor.Bytes(new byte[FabricServiceRequests.MaximumHostedCallResultBytes + 1]) : new JsonArray())), 2);

    [Theory]
    [InlineData(16_384, true)]
    [InlineData(16_385, false)]
    public async Task HostedControlKeepsItsRawFrameBound(int size, bool valid)
    {
        var bytes = Enumerable.Repeat((byte)255, size).ToArray();
        var scenario = Create("service", Call(), Cbor(FabricFrameKind.Accept, FabricCbor.Bytes([])),
            new FabricServiceFrame(FabricFrameKind.Control, bytes), Success(FabricCbor.Bytes([])));
        if (!valid) { await AssertFailureAsync(scenario, 2); return; }
        var (session, stream) = scenario;
        await using (session)
        using (stream)
        {
            await session.ReadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(bytes, (await session.ReadAsync(TestContext.Current.CancellationToken)).Payload.ToArray());
            await DrainAsync(session);
        }
    }

    [Theory]
    [InlineData(FabricFrameKind.Data)]
    [InlineData(FabricFrameKind.End)]
    public async Task HostedCallRejectsInboundInputChannel(FabricFrameKind kind)
        => await AssertFailureAsync(Create("service", Call(), Cbor(FabricFrameKind.Accept, FabricCbor.Bytes([])),
            new FabricServiceFrame(kind, kind == FabricFrameKind.Data ? new byte[] { 0, 255 } : new byte[] { 0 })), 2);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task HostedCallRejectsWrongOutgoingDirectionAsCallerMisuse(byte channel)
    {
        var (session, stream) = Create("service", Call(), Cbor(FabricFrameKind.Accept, FabricCbor.Bytes([])));
        await using (session)
        using (stream)
        {
            await session.ReadAsync(TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendDataAsync(channel, new byte[] { 255 }, TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.EndAsync(channel, TestContext.Current.CancellationToken));
            Assert.True(stream.CanRead);
            Assert.False(session.IsTerminal);
        }
    }

    [Fact]
    public async Task DataWritesPreserveBytesAcrossTheMaximumFrameBoundary()
    {
        const int tailLength = 3;
        var data = new byte[FabricServiceSession.MaximumDataLength + tailLength];
        new Random(0).NextBytes(data);
        var (session, stream) = Create("service", Call(), Cbor(FabricFrameKind.Accept, FabricCbor.Bytes([])));
        await using (session)
        using (stream)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            await session.ReadAsync(cancellationToken);
            var start = stream.Position;
            await session.SendDataAsync(0, data, cancellationToken);
            await session.EndAsync(cancellationToken: cancellationToken);

            stream.Position = start;
            var first = await FabricServiceFraming.ReadAsync(stream, cancellationToken);
            var tail = await FabricServiceFraming.ReadAsync(stream, cancellationToken);
            var end = await FabricServiceFraming.ReadAsync(stream, cancellationToken);
            Assert.Equal(FabricFrameKind.Data, first.Kind);
            Assert.Equal((byte)0, first.Channel);
            Assert.Equal(data[..FabricServiceSession.MaximumDataLength], first.Data.ToArray());
            Assert.Equal(FabricFrameKind.Data, tail.Kind);
            Assert.Equal((byte)0, tail.Channel);
            Assert.Equal(data[^tailLength..], tail.Data.ToArray());
            Assert.Equal(FabricFrameKind.End, end.Kind);
            Assert.Equal((byte)0, end.Channel);
            Assert.Equal(stream.Length, stream.Position);
        }
    }

    [Fact]
    public async Task CancellingInsideADataFrameClosesTheStreamBeforeAQueuedFrameCanWrite()
    {
        using var stream = new StalledDataWriteStream();
        await using var session = Create(stream, "service", Call(), Cbor(FabricFrameKind.Accept, FabricCbor.Bytes([])));
        var cancellationToken = TestContext.Current.CancellationToken;
        await session.ReadAsync(cancellationToken);
        var start = stream.Position;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var write = session.SendDataAsync(0, new byte[FabricServiceSession.MaximumDataLength], cancellation.Token);
        Assert.Same(stream.DataWriteStarted.Task, await Task.WhenAny(stream.DataWriteStarted.Task, write).WaitAsync(cancellationToken));
        var partialLength = stream.Position;
        var end = session.EndAsync(cancellationToken: cancellationToken);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => end);
        Assert.False(stream.CanWrite);
        Assert.True(partialLength > start);
        Assert.Equal(partialLength, stream.ToArray().LongLength);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HostedDescribeKeepsItsStructuredResultAndCallKeepsItsCachedTerminal(bool describe)
    {
        var request = describe ? FabricServiceRequests.Describe() : Call();
        JsonNode result = describe ? new JsonArray(new JsonArray(), null) : FabricCbor.Bytes([]);
        var (session, stream) = Create("service", request, Success(result));
        await using (session)
        using (stream)
        {
            var frame = await session.ReadAsync(TestContext.Current.CancellationToken);
            Assert.Equal(FabricFrameKind.Outcome, frame.Kind);
            Assert.True(JsonNode.DeepEquals(result, frame.DecodeCbor()!["1"]));
            Assert.True(session.IsTerminal);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadAsync(TestContext.Current.CancellationToken));
            Assert.True(stream.CanRead);
        }
    }

    [Theory]
    [InlineData("ff")]
    [InlineData("a10000")]
    [InlineData("a200f601f6")]
    [InlineData("a200616101f6")]
    [InlineData("a200000100")]
    public async Task MalformedRemoteOutcomeIsAProtocolFailureAndClosesTheSession(string hex)
        => await AssertFailureAsync(Create("service", Call(),
            new FabricServiceFrame(FabricFrameKind.Outcome, Convert.FromHexString(hex))), 2);

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    public void AgentMessagePreservesValidTextIncludingEmptyContent(string text)
        => Assert.Equal(text, FabricServiceRequests.AgentMessage(text)[1]![0]![1]!.GetValue<string>());

    [Fact]
    public void AgentMessageUsesItsOwnNativeUtf8Bound()
    {
        var text = new string('文', FabricServiceRequests.MaximumAgentMessageBytes / Encoding.UTF8.GetByteCount("文"));
        Assert.Equal(text, FabricServiceRequests.AgentMessage(text)[1]![0]![1]!.GetValue<string>());
        Assert.Throws<ArgumentException>(() => FabricServiceRequests.AgentMessage($"{text}a"));
        Assert.Throws<ArgumentException>(() => FabricServiceRequests.AgentMessage("a\0b"));
    }

    [Fact]
    public void RemotePathBoundsComponentBytesWithoutChargingForTheRootAndSeparators()
    {
        var root = new string('r', 64);
        var component = $"{new string('文', 21)}a";
        var path = $"{root}:/{string.Join('/', Enumerable.Repeat(component, 64))}";
        Assert.Equal(FabricServiceRequests.MaximumRemotePathTextBytes, Encoding.UTF8.GetByteCount(path));
        var decoded = FabricCbor.Decode(FabricCbor.Encode(FabricServiceRequests.Path(path)))!.AsArray();
        Assert.Equal(root, decoded[0]!.GetValue<string>());
        Assert.Equal(64, decoded[1]!.AsArray().Count);
        Assert.Equal(component, decoded[1]![63]!.GetValue<string>());
        Assert.Throws<ArgumentException>(() => FabricServiceRequests.Path($"{path}a"));
    }

    [Theory]
    [InlineData("data:/..")]
    [InlineData("data:/a//b")]
    [InlineData("data:/a/./b")]
    [InlineData("data:/a\\b")]
    public void RemotePathKeepsItsTraversalAndComponentRules(string path)
        => Assert.Throws<ArgumentException>(() => FabricServiceRequests.Path(path));

    private static JsonArray Call() => FabricServiceRequests.ServiceCall("example", 1, "echo", []);
    private static FabricServiceFrame Cbor(FabricFrameKind kind, JsonNode? value) => new(kind, FabricCbor.Encode(value));
    private static FabricServiceFrame Success(JsonNode? result)
        => Cbor(FabricFrameKind.Outcome, new JsonObject { ["0"] = 0, ["1"] = result });
    private static FabricServiceFrame Data(byte channel, byte[] bytes)
    {
        byte[] payload = [channel, ..bytes];
        return new FabricServiceFrame(FabricFrameKind.Data, payload);
    }

    private static (FabricServiceSession Session, MemoryStream Stream) Create(string service, JsonNode request, params FabricServiceFrame[] frames)
    {
        var stream = new MemoryStream();
        return (Create(stream, service, request, frames), stream);
    }

    private static FabricServiceSession Create(MemoryStream stream, string service, JsonNode request, params FabricServiceFrame[] frames)
    {
        // Synthetic protocol boundary inputs exercise the production codec and session, without a replacement Runtime.
        Span<byte> header = stackalloc byte[5];
        foreach (var frame in frames)
        {
            header[0] = (byte)frame.Kind;
            BinaryPrimitives.WriteUInt32BigEndian(header[1..], (uint)frame.Payload.Length);
            stream.Write(header);
            stream.Write(frame.Payload.Span);
        }
        stream.Position = 0;
        return new FabricServiceSession(stream, service, request);
    }

    private sealed class StalledDataWriteStream : MemoryStream
    {
        public TaskCompletionSource DataWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Length < FabricServiceSession.MaximumDataLength)
                return base.WriteAsync(buffer, cancellationToken);
            DataWriteStarted.TrySetResult();
            return new ValueTask(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
        }
    }

    private static async Task DrainAsync(FabricServiceSession session)
    {
        while ((await session.ReadAsync(TestContext.Current.CancellationToken)).Kind != FabricFrameKind.Outcome) { }
    }

    private static async Task AssertFailureAsync((FabricServiceSession Session, MemoryStream Stream) scenario, byte status)
    {
        var (session, stream) = scenario;
        await using (session)
        using (stream)
        {
            var error = await Assert.ThrowsAsync<FabricServiceException>(() => DrainAsync(session));
            Assert.Equal(status, error.Status);
            Assert.False(error.Rejected);
            Assert.False(session.IsTerminal);
            Assert.False(stream.CanRead);
        }
    }
}
