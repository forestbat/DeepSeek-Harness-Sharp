using System.Runtime.Versioning;

namespace Dsh.Sandbox;

internal readonly record struct WindowsAclPlanEntry(
    string Path, int Access, int DeniedAccess, bool Directory, bool Writable)
{
    public bool Ephemeral { get; init; }
    public bool Durable { get; init; }
    public bool Ancestor { get; init; }
}

/// <summary>Shared plan of filesystem objects and access masks consumed by the Windows sandbox ACL lease.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAclPlan
{
    internal const int ReadExecute = 0x1200a9;
    internal const int Modify = 0x1301bf;
    internal const int Delete = 0x10000;
    internal const int DeleteChild = 0x40;
    internal const int WriteAccess = (Modify & ~ReadExecute) | DeleteChild;
    internal const int AncestorAccess = ReadExecute & ~0x1;

    public IReadOnlyList<WindowsAclPlanEntry> Entries { get; }

    private WindowsAclPlan(IReadOnlyList<WindowsAclPlanEntry> entries) => Entries = entries;

    public static WindowsAclPlan Create(SandboxPolicy policy)
    {
        var entries = new List<WindowsAclPlanEntry>();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var grant in policy.Writable)
        {
            if (SandboxPolicy.Contains(windows, grant.Source))
                continue;
            if (grant.RootOnly)
                entries.Add(new WindowsAclPlanEntry(grant.Source, Modify, 0, false, false));
            else
                entries.Add(new WindowsAclPlanEntry(grant.Source, Modify, 0, grant.IsDirectory, true)
                {
                    Ephemeral = grant.Ephemeral,
                    Durable = grant.Durable,
                });
        }
        foreach (var grant in policy.Readable)
        {
            if (!SandboxPolicy.Contains(windows, grant.Source))
            {
                if (grant.RootOnly)
                    entries.Add(new WindowsAclPlanEntry(grant.Source, ReadExecute, 0, false, false));
                else
                    entries.Add(new WindowsAclPlanEntry(grant.Source, ReadExecute, WriteAccess, grant.IsDirectory, false)
                    {
                        Ephemeral = grant.Ephemeral,
                        Durable = grant.Durable,
                    });
            }
            AddAncestorProtection(entries, policy, grant.Source);
        }
        foreach (var denied in policy.Denied)
            AddAncestorProtection(entries, policy, denied);
        foreach (var denied in policy.Denied)
        {
            if (File.Exists(denied) || Directory.Exists(denied))
                entries.Add(new WindowsAclPlanEntry(denied, ReadExecute, WriteAccess, Directory.Exists(denied), false));
            else if (policy.Writable.Any(write => SandboxPolicy.Contains(write.Source, denied)))
                throw new NotSupportedException("A denied path within a writable grant must exist before launch.");
        }
        AddWorkingDirectoryAncestors(entries, policy);
        return new WindowsAclPlan(entries);
    }

    private static void AddWorkingDirectoryAncestors(List<WindowsAclPlanEntry> entries, SandboxPolicy policy)
    {
        var working = Path.GetFullPath(policy.WorkingDirectory);
        foreach (var parent in Ancestors(working))
            entries.Add(new WindowsAclPlanEntry(parent, AncestorAccess, 0, false, false)
            {
                Ephemeral = true,
                Ancestor = true,
            });
    }

    private static IEnumerable<string> Ancestors(string path)
    {
        for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
        {
            if (Directory.Exists(parent))
                yield return parent;
        }
    }

    private static void AddAncestorProtection(List<WindowsAclPlanEntry> entries, SandboxPolicy policy, string protectedPath)
    {
        foreach (var write in policy.Writable)
        {
            if (write.RootOnly || !SandboxPolicy.Contains(write.Source, protectedPath))
                continue;
            for (var parent = Path.GetDirectoryName(protectedPath); parent is not null && SandboxPolicy.Contains(write.Source, parent);
                 parent = Path.GetDirectoryName(parent))
                entries.Add(new WindowsAclPlanEntry(parent, 0, Delete | DeleteChild, false, false));
        }
    }
}
