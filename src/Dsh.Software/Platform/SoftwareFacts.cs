using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Dsh.Software.Platform;

public enum PrivilegeKind
{
    None,
    Admin,
    Root,
    PasswordlessSudo,
    Sudo,
}

/** Probed host OS, architecture, shell, and privilege environment facts. */
public sealed record SoftwareFacts(
    string Os,
    string DistroId,
    string DistroName,
    IReadOnlyList<string> Families,
    string Arch,
    PrivilegeKind Privilege,
    bool Gpu,
    bool Container,
    bool Wsl,
    IReadOnlyList<string> Shells,
    string Hostname,
    string User,
    string HomeDir,
    bool UserMode,
    string StateDir,
    string ConfigDir)
{
    public bool CanElevate => !UserMode && Privilege is PrivilegeKind.Root or PrivilegeKind.PasswordlessSudo or PrivilegeKind.Admin;

    public bool IsRoot => Privilege == PrivilegeKind.Root;

    public string VariantKey => Os == "linux" ? Arch : $"{Os}-{Arch}";

    public SoftwareFactsSnapshot ToSnapshot() => new(Os, DistroId, DistroName, Arch, Wsl, UserMode);

    public static SoftwareFacts Probe(string? stateDirOverride = null, string? configDirOverride = null, bool userMode = true)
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

        var (distroId, distroName, families) = ProbeDistro(os);
        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(homeDir))
            homeDir = Path.GetTempPath();
        var user = Environment.UserName;
        var hostname = Environment.MachineName;

        var stateDir = !string.IsNullOrWhiteSpace(stateDirOverride)
            ? Path.GetFullPath(stateDirOverride)
            : DefaultStateDir(homeDir);
        var configDir = !string.IsNullOrWhiteSpace(configDirOverride)
            ? Path.GetFullPath(configDirOverride)
            : DefaultConfigDir(homeDir);

        var shells = ProbeShells(os);
        var privilege = ProbePrivilege(os);
        var wsl = os == "linux" && ProbeWsl();
        var container = os == "linux" && (File.Exists("/.dockerenv") || File.Exists("/run/.containerenv"));
        var gpu = ProbeGpu(os);

        return new SoftwareFacts(
            os,
            distroId,
            distroName,
            families,
            arch,
            privilege,
            gpu,
            container,
            wsl,
            shells,
            hostname,
            user,
            homeDir,
            userMode,
            stateDir,
            configDir);
    }

    public static string DefaultStateDir(string homeDir)
    {
        if (OperatingSystem.IsWindows())
        {
            var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = string.IsNullOrWhiteSpace(localApp) ? Path.Combine(homeDir, "AppData", "Local") : localApp;
            return Path.Combine(root, "dsh-software", "state");
        }
        return Path.Combine(homeDir, ".local", "state", "dsh-software");
    }

    public static string DefaultConfigDir(string homeDir)
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var root = string.IsNullOrWhiteSpace(appData) ? Path.Combine(homeDir, "AppData", "Roaming") : appData;
            return Path.Combine(root, "dsh-software");
        }
        return Path.Combine(homeDir, ".config", "dsh-software");
    }

    private static (string Id, string Name, IReadOnlyList<string> Families) ProbeDistro(string os)
    {
        if (os == "windows")
            return ("windows", Environment.OSVersion.VersionString, ["windows"]);
        if (os == "macos")
            return ("macos", "macOS", ["macos", "darwin"]);

        const string osReleasePath = "/etc/os-release";
        if (!File.Exists(osReleasePath))
            return ("linux", "Linux", ["linux"]);

        string id = "linux";
        string name = "Linux";
        List<string> families = [];
        foreach (var rawLine in File.ReadLines(osReleasePath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = line[..eq].Trim();
            var value = UnquoteOsRelease(line[(eq + 1)..]);
            switch (key)
            {
                case "ID":
                    id = value.ToLowerInvariant();
                    break;
                case "PRETTY_NAME":
                    name = value;
                    break;
                case "ID_LIKE":
                    foreach (var token in value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var lowered = token.ToLowerInvariant();
                        if (!families.Contains(lowered, StringComparer.Ordinal))
                            families.Add(lowered);
                    }
                    break;
            }
        }
        if (!families.Contains(id, StringComparer.Ordinal))
            families.Insert(0, id);
        return (id, name, families);
    }

    private static string UnquoteOsRelease(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            return trimmed[1..^1];
        return trimmed;
    }

    private static IReadOnlyList<string> ProbeShells(string os)
    {
        string[] candidates = os == "windows"
            ? ["pwsh", "powershell", "bash"]
            : ["bash", "zsh", "pwsh"];
        return [.. candidates.Where(shell => SoftwareShell.Which(shell, os: os) is not null)];
    }

    private static PrivilegeKind ProbePrivilege(string os)
    {
        if (os == "windows")
        {
            if (OperatingSystem.IsWindows())
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator) ? PrivilegeKind.Admin : PrivilegeKind.None;
            }
            return PrivilegeKind.None;
        }
        return Environment.IsPrivilegedProcess ? PrivilegeKind.Root : PrivilegeKind.None;
    }

    private static bool ProbeWsl()
    {
        const string osrelease = "/proc/sys/kernel/osrelease";
        if (!File.Exists(osrelease))
            return false;
        return File.ReadAllText(osrelease).Contains("microsoft", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ProbeGpu(string os)
    {
        if (os == "linux" && Directory.Exists("/proc/driver/nvidia"))
            return true;
        return SoftwareShell.Which("nvidia-smi", os: os) is not null;
    }
}
