using Dsh.Interaction;
using Dsh.RemoteHost;
using Dsh.Runtime;
using Dsh.Workspace;

namespace Dsh.Gui.Services;

/** Synchronizes the standalone GUI process's local plugin manager when Host plugin commands mutate shared local state. */
public sealed class GuiPluginCoordinator(Context ctx, HostChatSession chat)
{
    public async Task<string> RunAsync(string line)
    {
        var result = await ExecuteAsync(line);
        return result.Known ? result.Text ?? "" : $"未知命令: {line}";
    }

    public Task<RemoteCommandResult> ExecuteAsync(string line)
        => PluginCommand.ExecuteWithLocalManagerSyncAsync(
            ctx,
            skipLocalManager: chat.Machine != MachineSpec.LocalName,
            line,
            () => chat.ExecuteAsync(line));
}
