using Dsh.Agent;
using Dsh.Core;
using Dsh.Fleet;
using Dsh.Gui.Services;
using Dsh.Gui.ViewModels;
using Dsh.Interaction;
using Dsh.Llm;
using Dsh.Persistence;
using Dsh.RemoteHost;
using Dsh.Workspace;

namespace Dsh.Tests;

/** 远端会话的 `@` 补全: 候选来自会话所在机器的文件列表与同一台机器的会话, 路径按远端平台风格解析。 */
[Collection(GuiSerialCollection.CollectionName)]
public sealed class RemoteMentionsTests
{
    private static readonly MentionSessionInfo[] Sessions =
    [
        new("abc123", "Workspace question", null),
        new("zzz999", "Other", null),
    ];

    [Fact]
    public async Task PosixSession_ResolvesDirectoriesFilesAndSessionMatches()
    {
        var files = new StubFiles(new Dictionary<string, RemoteDirectoryListing>
        {
            ["/home/pub/forestbat"] = Listing("/home/pub/forestbat", [
                Entry("docs", "/home/pub/forestbat/docs", true),
                Entry("src", "/home/pub/forestbat/src", true),
                Entry("notes.md", "/home/pub/forestbat/notes.md", false),
                Entry("readme.txt", "/home/pub/forestbat/readme.txt", false),
                Entry("setup.md", "/home/pub/forestbat/setup.md", false),
            ]),
            ["/home/pub/forestbat/src"] = Listing("/home/pub/forestbat/src", [
                Entry("tests", "/home/pub/forestbat/src/tests", true),
                Entry("guide.md", "/home/pub/forestbat/src/guide.md", false),
            ]),
        });

        Assert.Equal(["docs", "src", "notes.md", "readme.txt", "setup.md"],
            await RemoteMentions.ResolveCandidatesAsync(files, "", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
        Assert.Equal(["src", "setup.md"],
            await RemoteMentions.ResolveCandidatesAsync(files, "s", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
        Assert.Equal(["src/tests", "src/guide.md"],
            await RemoteMentions.ResolveCandidatesAsync(files, "src/", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
        Assert.Equal(["src/guide.md"],
            await RemoteMentions.ResolveCandidatesAsync(files, "src/g", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
        Assert.Equal(["notes.md"],
            await RemoteMentions.ResolveCandidatesAsync(files, "notes", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
        Assert.Equal(["abc123"],
            await RemoteMentions.ResolveCandidatesAsync(files, "abc", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
        Assert.Equal(["abc123"],
            await RemoteMentions.ResolveCandidatesAsync(files, "Work", "/home/pub/forestbat", RemotePathStyle.Posix, Sessions, CancellationToken.None));
    }

    [Fact]
    public async Task WindowsSession_TrimsDirectorySeparatorsAndUsesRelativeSlashPaths()
    {
        var files = new StubFiles(new Dictionary<string, RemoteDirectoryListing>
        {
            [@"C:\work\proj"] = Listing(@"C:\work\proj", [
                Entry("src", @"C:\work\proj\src", true),
                Entry("notes.md", @"C:\work\proj\notes.md", false),
            ]),
            [@"C:\work\proj\src"] = Listing(@"C:\work\proj\src", [
                Entry("sub", @"C:\work\proj\src\sub", true),
                Entry("a.txt", @"C:\work\proj\src\a.txt", false),
            ]),
        });

        Assert.Equal(["src", "notes.md"],
            await RemoteMentions.ResolveCandidatesAsync(files, "", @"C:\work\proj", RemotePathStyle.Windows, [], CancellationToken.None));
        Assert.Equal(["src/sub", "src/a.txt"],
            await RemoteMentions.ResolveCandidatesAsync(files, "src\\", @"C:\work\proj", RemotePathStyle.Windows, [], CancellationToken.None));
    }

    /** 真实 host.fs.list: 远端会话里输入 `@` 会列出会话 cwd 的目录/文件, 并匹配同一台机器上的会话。 */
    [Fact]
    public async Task RemoteSession_ComposerMentionSuggestionsUseTheMachinesFilesAndSessions() => await HeadlessGui.RunAsync(async () =>
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await HarnessHostFixture.CreateAsync("rm", ct);
        var environment = host.Environment;
        var project = Path.Combine(environment.App.Home.Root, "mention-project");
        Directory.CreateDirectory(Path.Combine(project, "src"));
        File.WriteAllText(Path.Combine(project, "notes.md"), "notes");
        File.WriteAllText(Path.Combine(project, "readme.txt"), "readme");
        File.WriteAllText(Path.Combine(project, "src", "guide.md"), "guide");
        var registry = environment.App.Ctx.Get<AgentRegistry>(AgentRegistry.ServiceName)!;
        var sessionId = SessionId.Create($"session-{Guid.NewGuid()}");
        var handle = await registry.Create(new CreateAgentOptions(sessionId, project, new AgentOptions("test", "test-model")), ct);
        await handle.Agent.WhenIdle();
        await environment.App.Ctx.Get<SessionStore>(SessionStore.ServiceName)!.Flush(handle.Agent.Session);

        var options = FleetConnectionTests.TestOptions with { ClientName = "remote-mention-gui" };
        await using var fleet = new FleetWorkspace(new FleetWorkspaceServices(
            new MachineStore(environment.App.Home), options,
            () => new FleetClient([MachineSpec.Local(host.Root), MachineSpec.Local(host.Root, "remote")], options)));
        var chat = await HostChatSession.OpenAsync(fleet, project, sessionId.Value, ct);
        await chat.SwitchToAsync("remote", sessionId.Value, HostSessionKinds.Harness, ct);
        await GuiTestEnvironment.WaitForAsync(fleet,
            () => fleet.Find("remote")?.Sessions.Any(session => session.SessionId == sessionId.Value) == true);
        await using var viewModel = new MainViewModel(environment.App, chat);
        try
        {
            viewModel.Composer.Input = "@";
            viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
            await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
                () => viewModel.Suggestions.Any(suggestion => suggestion.Label == "@src")
                    && viewModel.Suggestions.Any(suggestion => suggestion.Label == "@notes.md")
                    && viewModel.Suggestions.Any(suggestion => suggestion.Label == "@readme.txt"));

            viewModel.Composer.Input = "@src/";
            viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
            await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
                () => viewModel.Suggestions.Any(suggestion => suggestion.Label == "@src/guide.md"));

            viewModel.Composer.Input = $"@{sessionId.Value}";
            viewModel.Composer.CaretIndex = viewModel.Composer.Input.Length;
            await GuiTestEnvironment.WaitForAsync(viewModel.Suggestions,
                () => viewModel.Suggestions.Any(suggestion => suggestion.Label == $"@{sessionId.Value}"));
        }
        finally
        {
            chat.Dispose();
        }
    });

    private static RemoteDirectoryEntry Entry(string name, string path, bool directory)
        => new(name, path, directory, directory ? 0 : 1);

    private static RemoteDirectoryListing Listing(string path, IReadOnlyList<RemoteDirectoryEntry> entries)
        => new(path, null, entries);

    private sealed class StubFiles(IReadOnlyDictionary<string, RemoteDirectoryListing> listings) : IWorkspaceFiles
    {
        public Task<RemoteDirectoryListing> ListDirectoryAsync(string path, CancellationToken cancellationToken = default)
        {
            if (listings.TryGetValue(path, out var listing)
                || listings.TryGetValue(path.TrimEnd('/', '\\'), out listing))
                return Task.FromResult(listing);
            throw new DirectoryNotFoundException(path);
        }

        public Task<byte[]> ReadFileAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteFileAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteFileStat> StatAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RenameAsync(string from, string to, bool overwrite = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool recursive = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteUploadRef> BeginUploadAsync(string path, bool overwrite = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> UploadChunkAsync(string uploadId, long offset, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteFileStat> CommitUploadAsync(string uploadId, long? size = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AbortUploadAsync(string uploadId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteFileChunk> DownloadChunkAsync(string path, long offset, int? length = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<RemoteFileStat> UploadFileAsync(string path, Stream source, bool overwrite = true, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> DownloadFileAsync(string path, Stream destination, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
