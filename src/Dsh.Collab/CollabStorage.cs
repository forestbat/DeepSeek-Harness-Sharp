using System.Text;
using Dsh.Runtime;

namespace Dsh.Collab;

internal static class CollabStorage
{
    public static string? ResolveCollabDirectory(Context ctx, string? overrideDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return Path.GetFullPath(overrideDirectory);
        if (DshPaths.FromContext(ctx) is { } paths)
            return paths.Path("collab");
        return null;
    }

    public static string SanitizeFileSegment(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_');
        return builder.Length > 0 ? builder.ToString() : "default";
    }
}
