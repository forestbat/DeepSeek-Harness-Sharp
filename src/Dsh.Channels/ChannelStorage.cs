using Dsh.Runtime;

namespace Dsh.Channels;

internal static class ChannelStorage
{
    public static string? ResolveChannelsDirectory(Context ctx, string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return Path.GetFullPath(overrideDirectory);
        if (DshPaths.FromContext(ctx) is { } paths)
            return paths.Path("channels");
        return null;
    }
}
