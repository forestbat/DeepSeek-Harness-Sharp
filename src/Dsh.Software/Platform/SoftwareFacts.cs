using System.Runtime.InteropServices;
using Dsh.Runtime;

namespace Dsh.Software.Platform;

/** Probed host OS, architecture, helper command availability, and storage environment facts. */
public sealed record SoftwareFacts(
    string Os,
    string Arch,
    string User,
    string HomeDir,
    string StateDir,
    string ConfigDir,
    IReadOnlyList<string>? Commands = null)
{
    private static readonly string[] DefaultHelperCommands = ["brew", "winget", "scoop", "curl", "git", "unzip", "python3"];

    public string VariantKey => Os == "linux" ? Arch : $"{Os}-{Arch}";

    public bool HasCommand(string command)
        => (Commands ?? []).Any(entry => string.Equals(entry, command, StringComparison.OrdinalIgnoreCase));

    public SoftwareFactsSnapshot ToSnapshot() => new(Os, Arch);

    public static SoftwareFacts Probe(
        DshPaths? paths = null,
        string? homeDirOverride = null,
        IEnumerable<string>? requiredCommands = null)
    {
        var os = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "aarch64",
            Architecture.X64 => "x86_64",
            var other => other.ToString().ToLowerInvariant(),
        };

        var homeDir = !string.IsNullOrWhiteSpace(homeDirOverride)
            ? Path.GetFullPath(homeDirOverride)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(homeDir))
            homeDir = Path.GetTempPath();
        var user = Environment.UserName;

        var resolvedPaths = paths ?? DshPaths.Default(Path.Combine(homeDir, ".dsh"));
        var softwareDir = Path.Combine(resolvedPaths.Root, "software");
        var commands = ProbeAvailableCommands(os, requiredCommands ?? DefaultHelperCommands);

        return new SoftwareFacts(
            os,
            arch,
            user,
            homeDir,
            softwareDir,
            softwareDir,
            commands);
    }

    private static IReadOnlyList<string> ProbeAvailableCommands(string os, IEnumerable<string> candidates)
    {
        List<string> found = [];
        foreach (var cmd in candidates)
        {
            if (SoftwareShell.Which(cmd, os: os) is not null)
                found.Add(cmd);
        }
        return found;
    }
}
