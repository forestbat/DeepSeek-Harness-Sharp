using Dsh.Gui.Services;

namespace Dsh.Tests;

public sealed class SessionCatalogTests
{
    [Fact]
    public void WorkspacePath_NormalizesOrFallsBackToPlaceholder()
    {
        Assert.Equal(SessionCatalog.UnspecifiedWorkspace, SessionCatalog.WorkspacePath(null));
        Assert.Equal(SessionCatalog.UnspecifiedWorkspace, SessionCatalog.WorkspacePath("  "));

        var path = SessionCatalog.WorkspacePath(Path.Combine(Path.GetTempPath(), "dsh-ws", "..", "dsh-ws"));
        Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dsh-ws")), path);
    }

    [Fact]
    public void WorkspacePath_KeepsRemotePathsVerbatim()
    {
        // 远端路径不能交给本机 Path.GetFullPath: 它会把 "~/x" 变成 "<本机 cwd>\~/x", 在 Windows 上还会把 "/home/x" 变成 "D:\home\x"。
        Assert.Equal("~/pub/x", SessionCatalog.WorkspacePath(" ~/pub/x ", localMachine: false));
        Assert.Equal("/home/pub/forestbat/x", SessionCatalog.WorkspacePath("/home/pub/forestbat/x", localMachine: false));
        Assert.Equal(SessionCatalog.UnspecifiedWorkspace, SessionCatalog.WorkspacePath("   ", localMachine: false));
    }

    [Fact]
    public void WorkspaceDisplayName_UsesLastSegment()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dsh-ws-display"));
        Assert.Equal("dsh-ws-display", SessionCatalog.WorkspaceDisplayName(root));
        Assert.Equal(SessionCatalog.UnspecifiedWorkspace, SessionCatalog.WorkspaceDisplayName(SessionCatalog.UnspecifiedWorkspace));
    }
}
