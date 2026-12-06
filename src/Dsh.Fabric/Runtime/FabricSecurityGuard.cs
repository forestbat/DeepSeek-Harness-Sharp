using System.Text.Json;
using Dsh.Runtime;

namespace Dsh.Fabric.Runtime;

/** Enforces host safety blacklists and canonical directory validation across Fabric service endpoints. */
internal sealed class FabricSecurityGuard(PermissionRules? policy)
{
    public void DemandAllowed(
        string toolName,
        JsonElement arguments,
        string workingDirectory,
        string? path = null,
        string? intent = null)
    {
        if (policy is null)
            return;

        var input = new PermissionInput(
            toolName,
            arguments,
            workingDirectory,
            Path: path,
            Intent: intent,
            PathIsCanonical: path is not null);
        var decision = PermissionEngine.Decide(policy, input, static candidate => CanonicalFilePath.Canonicalize(candidate));
        if (string.Equals(decision.Decision, "deny", StringComparison.Ordinal))
        {
            var rule = decision.Match?.RuleId ?? "blacklist";
            throw new UnauthorizedAccessException($"Fabric request blocked by host safety rule '{rule}'.");
        }
    }

    public void DemandFilePathAllowed(string toolName, string path, bool write)
    {
        if (policy is null)
            return;

        var canonical = CanonicalFilePath.Canonicalize(path);
        var workingDirectory = Path.GetDirectoryName(canonical) ?? Directory.GetCurrentDirectory();
        using var args = JsonDocument.Parse("{}");
        DemandAllowed(toolName, args.RootElement, workingDirectory, canonical, write ? "write" : "read");
    }

    public string ResolveValidatedWorkingDirectory(string? workingDirectory, string toolName, string commandSummary)
    {
        var targetDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(workingDirectory);

        if (!Directory.Exists(targetDirectory))
            throw new DirectoryNotFoundException($"Working directory '{targetDirectory}' does not exist.");

        if ((File.GetAttributes(targetDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("Symbolic links and reparse points are not allowed as working directories.");

        var canonicalDirectory = CanonicalFilePath.Canonicalize(targetDirectory);
        if (policy is not null)
        {
            using var args = JsonDocument.Parse(JsonSerializer.Serialize(new { command = commandSummary }));
            DemandAllowed(toolName, args.RootElement, canonicalDirectory, canonicalDirectory, "write");
        }
        return canonicalDirectory;
    }
}
