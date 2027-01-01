using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Dsh.Lsp.Client;
using Dsh.Lsp.Model;
using Dsh.Lsp.Protocol;
using Dsh.Lsp.Tools;
using Dsh.Lsp.Workspace;

namespace Dsh.Tests;

/**
 * refactor 的写路径契约: 默认是预览, 预览既不落盘也不执行服务器命令。
 *
 * 这里用一个内存里的分帧对端跑真实的 LspClientSession 与 LspWorkspace, 只把语言服务器换成脚本。
 */
public sealed class LspRefactorContractTests
{
    [Fact]
    public async Task CodeActionPreview_ReportsTheCommandWithoutRunningIt()
    {
        using var server = new FakeLanguageServer();
        var directory = TempTree.CreateDirectory("lsp-code-action-preview");
        try
        {
            var path = Path.Combine(directory, "Demo.cs");
            await File.WriteAllTextAsync(path, "class C { void M() { } }", TestContext.Current.CancellationToken);
            await using var workspace = server.CreateWorkspace(directory);

            var result = await workspace.ApplyCodeActionAsync(
                path,
                new LspRange(new LspPosition(0, 0), new LspPosition(0, 5)),
                "Run demo command",
                writeToDisk: false,
                TestContext.Current.CancellationToken);

            Assert.True(result.IsValid);
            Assert.Equal("demo.cmd", result.PendingCommand?.Command);
            Assert.Null(result.Command);
            Assert.DoesNotContain("workspace/executeCommand", server.Methods);
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    [Fact]
    public async Task CodeActionApply_ExecutesTheCommandOnce()
    {
        using var server = new FakeLanguageServer();
        var directory = TempTree.CreateDirectory("lsp-code-action-apply");
        try
        {
            var path = Path.Combine(directory, "Demo.cs");
            await File.WriteAllTextAsync(path, "class C { void M() { } }", TestContext.Current.CancellationToken);
            await using var workspace = server.CreateWorkspace(directory);

            var result = await workspace.ApplyCodeActionAsync(
                path,
                new LspRange(new LspPosition(0, 0), new LspPosition(0, 5)),
                "Run demo command",
                writeToDisk: true,
                TestContext.Current.CancellationToken);

            Assert.True(result.IsValid);
            Assert.Null(result.PendingCommand);
            Assert.Equal("demo.cmd", result.Command?.Command);
            Assert.Null(result.Command?.Error);
            Assert.Single(server.Methods, method => method == "workspace/executeCommand");
        }
        finally
        {
            TempTree.Delete(directory);
        }
    }

    /** written 只表示真的写了盘: 无效编辑与预览都不算写过。 */
    [Fact]
    public void Applied_OnlyClaimsWrittenWhenTheEditWasValid()
    {
        var valid = LspRefactorTool.Applied(
            new WorkspaceEditApplyResult([new DocumentEditResult("file:///a.cs", "new", [])]),
            apply: true);
        Assert.True(valid["applied"]!.GetValue<bool>());
        Assert.True(valid["written"]!.GetValue<bool>());

        var invalid = LspRefactorTool.Applied(
            new WorkspaceEditApplyResult([
                new DocumentEditResult("file:///a.cs", null, [new ValidationIssue("edit-overlap", "overlap", null)]),
            ]),
            apply: true);
        Assert.False(invalid["applied"]!.GetValue<bool>());
        Assert.False(invalid["written"]!.GetValue<bool>());

        var preview = LspRefactorTool.Applied(
            new WorkspaceEditApplyResult([], PendingCommand: new CommandFact("Run demo command", "demo.cmd")),
            apply: false);
        Assert.False(preview["written"]!.GetValue<bool>());
        Assert.Equal("demo.cmd", preview["pendingCommand"]!["command"]!.GetValue<string>());
    }

    /** 只回答 initialize、codeAction 与 executeCommand 的语言服务器。 */
    private sealed class FakeLanguageServer : IDisposable
    {
        private readonly PipeStream _clientToServer = new();
        private readonly PipeStream _serverToClient = new();
        private readonly List<string> _methods = [];
        private readonly CancellationTokenSource _stop = new();
        private Task? _loop;

        public IReadOnlyList<string> Methods
        {
            get
            {
                lock (_methods)
                    return [.. _methods];
            }
        }

        public LspWorkspace CreateWorkspace(string root)
        {
            var options = new LspClientOptions(root);
            return new LspWorkspace(root, options, sessionStarter: async (_, token) =>
            {
                var connection = new LspMessageConnection(_serverToClient, _clientToServer, requestTimeout: TimeSpan.FromSeconds(10));
                var session = new LspClientSession(connection, options);
                _loop ??= Task.Run(() => ServeAsync(_stop.Token));
                await session.InitializeAsync(token).ConfigureAwait(false);
                return session;
            });
        }

        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _loop?.Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
                // 取消时对端循环以 cancel 退出, 不影响测试结论。
            }

            _stop.Dispose();
        }

        private async Task ServeAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var frame = await LspFrameCodec.ReadAsync(_clientToServer, token).ConfigureAwait(false);
                    if (frame is null)
                        break;
                    var method = LspJson.String(frame.Value, "method");
                    if (method is null || !frame.Value.TryGetProperty("id", out var id))
                        continue;
                    lock (_methods)
                        _methods.Add(method);
                    var response = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(id.GetRawText()),
                        ["result"] = Result(method),
                    };
                    await LspFrameCodec.WriteAsync(_serverToClient, response, token).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or LspProtocolException or ObjectDisposedException)
            {
            }
        }

        private static JsonNode? Result(string method)
            => method switch
            {
                "initialize" => JsonNode.Parse("""{"capabilities":{"codeActionProvider":true}}"""),
                "textDocument/codeAction" => JsonNode.Parse(
                    """[{"title":"Run demo command","command":{"title":"Run demo command","command":"demo.cmd"}}]"""),
                _ => null,
            };
    }

    /** 内存里的单向管道: 写入的字节按顺序从另一端读出, 让分帧协议不依赖真实进程。 */
    private sealed class PipeStream : Stream
    {
        private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
        private byte[] _current = [];
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count)).GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            while (_offset >= _current.Length)
            {
                if (!await _chunks.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                    return 0;
                if (_chunks.Reader.TryRead(out var chunk))
                {
                    _current = chunk;
                    _offset = 0;
                }
            }

            var take = Math.Min(destination.Length, _current.Length - _offset);
            _current.AsMemory(_offset, take).CopyTo(destination);
            _offset += take;
            return take;
        }

        public override void Write(byte[] buffer, int offset, int count)
            => _chunks.Writer.TryWrite(buffer.AsSpan(offset, count).ToArray());

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _chunks.Writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
