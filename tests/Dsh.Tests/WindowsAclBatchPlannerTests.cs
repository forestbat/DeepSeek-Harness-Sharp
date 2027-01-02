using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Dsh.Runtime;
using Dsh.Sandbox;

namespace Dsh.Tests;

[Collection(SerialProcessCollection.Name)]
[SupportedOSPlatform("windows")]
public sealed class WindowsAclBatchPlannerTests
{
    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public async Task OnlineBatchPlan_AppliesRestoresAndReadsRealUsnJournal()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("This consumer requires Windows NTFS file IDs and USN journal.");
        var root = Path.Combine(TempTree.RepositoryRoot, "src", "Dsh.Sandbox");
        var sample = Path.Combine(root, "Dsh.Sandbox.csproj");
        var sid = WindowsSandboxIdentity.Shared().Sid;
        var originalRoot = ReadDacl(root);
        var originalSample = ReadDacl(sample);
        var journal = WindowsAclUsnJournal.TryQuery(root);
        var watch = Stopwatch.StartNew();
        var result = WindowsAclBatchPlanner.ApplyDirectory(root, sid, WindowsAclPlan.Modify,
            lowIntegrityLabel: false, TestContext.Current.CancellationToken);
        watch.Stop();
        try
        {
            Assert.Contains(sid.Value, ReadDacl(root), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(sid.Value, ReadDacl(sample), StringComparison.OrdinalIgnoreCase);
            if (journal is not null)
            {
                var changes = WindowsAclUsnJournal.TryRead(root, journal);
                Assert.NotNull(changes);
                Assert.NotEmpty(changes);
                var after = WindowsAclUsnJournal.TryQuery(root);
                Assert.NotNull(after);
                var repaired = WindowsAclBatchPlanner.RepairFromUsn(root, sid, WindowsAclPlan.Modify, after,
                    TestContext.Current.CancellationToken);
                Assert.Equal(0, repaired);
                await Console.Out.WriteLineAsync(
                    $"batch root={root} entries={result.Changes.Count} ms={watch.ElapsedMilliseconds} usn={changes.Count}");
            }
            else
            {
                await Console.Out.WriteLineAsync(
                    $"batch root={root} entries={result.Changes.Count} ms={watch.ElapsedMilliseconds} usn=unavailable");
            }
            Assert.True(result.Changes.Count > 2);
        }
        finally
        {
            WindowsAclBatchPlanner.Restore(result);
        }
        Assert.Equal(originalRoot, ReadDacl(root));
        Assert.Equal(originalSample, ReadDacl(sample));
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public async Task ProjFsLazyWorkspace_CreatesWithoutFullIndexOnReal500kTree()
    {
        const string realRoot = @"I:\real-500k";
        if (!OperatingSystem.IsWindows() || !Directory.Exists(realRoot))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        var policy = SandboxPolicy.Create(new SandboxProcessOptions
        {
            Executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = realRoot,
            WritablePaths = [realRoot],
            PersistentSandboxIdentity = true,
        });
        var watch = Stopwatch.StartNew();
        using var workspace = WindowsProjFsWorkspace.TryCreate(policy);
        watch.Stop();
        Assert.NotNull(workspace);
        var effective = workspace.MapPolicy(policy);
        Assert.NotEqual(Path.GetFullPath(realRoot), Path.GetFullPath(effective.WorkingDirectory));
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(effective.WorkingDirectory),
            StringComparison.OrdinalIgnoreCase);
        var directories = Directory.GetDirectories(effective.WorkingDirectory).Length;
        Assert.Equal(2, directories);
        await Console.Out.WriteLineAsync($"projfs_lazy_create_ms={watch.ElapsedMilliseconds} root_dirs={directories}");
        Assert.True(watch.ElapsedMilliseconds < 5000);
    }

    [Fact(Timeout = 60000)]
    [Trait("Category", "SandboxNative")]
    public void OnlineBatchPlan_RestoresLegacyChildAclControlFlags()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Skip("This consumer requires Windows NTFS file IDs and ACLs.");
        var root = TempTree.CreateDirectory("windows-acl-legacy");
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var rawAcl = new RawAcl(GenericAcl.AclRevision, 4);
            rawAcl.InsertAce(rawAcl.Count, new CommonAce(AceFlags.ContainerInherit | AceFlags.ObjectInherit,
                AceQualifier.AccessAllowed, (int)FileSystemRights.FullControl, new SecurityIdentifier("S-1-5-18"), false, null));
            rawAcl.InsertAce(rawAcl.Count, new CommonAce(AceFlags.ContainerInherit | AceFlags.ObjectInherit,
                AceQualifier.AccessAllowed, (int)FileSystemRights.FullControl, new SecurityIdentifier("S-1-5-32-544"), false, null));
            rawAcl.InsertAce(rawAcl.Count, new CommonAce(AceFlags.ContainerInherit | AceFlags.ObjectInherit,
                AceQualifier.AccessAllowed, (int)FileSystemRights.FullControl, identity.User!, false, null));
            var descriptor = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent, null, null, null, rawAcl);
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            WindowsAclNative.WriteFileSecurityDescriptor(root, WindowsAclNative.DaclSecurityInformation, bytes);
            var nested = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
            var file = Path.Combine(nested, "file.txt");
            File.WriteAllText(file, "legacy");
            var originalRoot = ReadDacl(root);
            var originalNested = ReadDacl(nested);
            var originalFile = ReadDacl(file);
            var sid = WindowsSandboxIdentity.Shared().Sid;
            var result = WindowsAclBatchPlanner.ApplyDirectory(root, sid, WindowsAclPlan.Modify,
                lowIntegrityLabel: false, TestContext.Current.CancellationToken);
            try
            {
                Assert.Contains(sid.Value, ReadDacl(nested), StringComparison.OrdinalIgnoreCase);
                Assert.Contains(sid.Value, ReadDacl(file), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                WindowsAclBatchPlanner.Restore(result);
            }
            Assert.Equal(originalRoot, ReadDacl(root));
            Assert.Equal(originalNested, ReadDacl(nested));
            Assert.Equal(originalFile, ReadDacl(file));
        }
        finally
        {
            TempTree.Delete(root);
        }
    }

    [Fact(Timeout = 300000)]
    [Trait("Category", "SandboxNative")]
    public async Task ReFsVhdx_OnlineBatchPlan_AppliesAndRestoresRealNodeModules()
    {
        const string root = @"I:\real-500k\Users\k6789\AppData\Roaming\npm\node_modules";
        if (!OperatingSystem.IsWindows() || !Directory.Exists(root))
            Assert.Skip("The real ReFS VHDX node_modules tree is not mounted.");
        if (!string.Equals(new DriveInfo(Path.GetPathRoot(root)!).DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
            Assert.Skip("The real validation mount is not ReFS.");
        var sample = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).First();
        var originalRoot = ReadDacl(root);
        var originalSample = ReadDacl(sample);
        var sid = WindowsSandboxIdentity.Shared().Sid;
        var watch = Stopwatch.StartNew();
        var result = WindowsAclBatchPlanner.ApplyDirectory(root, sid, WindowsAclPlan.Modify,
            lowIntegrityLabel: false, TestContext.Current.CancellationToken);
        var applyMs = watch.ElapsedMilliseconds;
        try
        {
            Assert.Contains(sid.Value, ReadDacl(root), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(sid.Value, ReadDacl(sample), StringComparison.OrdinalIgnoreCase);
            Assert.True(result.Changes.Count > 20000, $"changes={result.Changes.Count}");
            await Console.Out.WriteLineAsync($"refs_planner root={root} entries={result.Changes.Count} apply_ms={applyMs}");
        }
        finally
        {
            WindowsAclBatchPlanner.Restore(result);
        }
        Assert.Equal(originalRoot, ReadDacl(root));
        Assert.Equal(originalSample, ReadDacl(sample));
        await Console.Out.WriteLineAsync($"refs_planner_total_ms={watch.ElapsedMilliseconds}");
    }

    [Fact(Timeout = 900000)]
    [Trait("Category", "SandboxNative")]
    public async Task ReFsVhdx_OnlineBatchPlan_AppliesAndRestoresReal500kTree()
    {
        const string root = @"I:\real-500k";
        if (!OperatingSystem.IsWindows() || !Directory.Exists(root))
            Assert.Skip("The real >500k-file ReFS validation tree is not mounted.");
        if (!string.Equals(new DriveInfo(Path.GetPathRoot(root)!).DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
            Assert.Skip("The real validation mount is not ReFS.");
        var sample = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).First();
        var originalRoot = ReadDacl(root);
        var originalSample = ReadDacl(sample);
        var sid = WindowsSandboxIdentity.Shared().Sid;
        var watch = Stopwatch.StartNew();
        var result = WindowsAclBatchPlanner.ApplyDirectory(root, sid, WindowsAclPlan.Modify,
            lowIntegrityLabel: false, TestContext.Current.CancellationToken);
        var applyMs = watch.ElapsedMilliseconds;
        try
        {
            Assert.Contains(sid.Value, ReadDacl(root), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(sid.Value, ReadDacl(sample), StringComparison.OrdinalIgnoreCase);
            Assert.True(result.Changes.Count > 600000, $"changes={result.Changes.Count}");
            await Console.Out.WriteLineAsync($"refs_planner_500k root={root} entries={result.Changes.Count} apply_ms={applyMs}");
        }
        finally
        {
            WindowsAclBatchPlanner.Restore(result);
        }
        Assert.Equal(originalRoot, ReadDacl(root));
        Assert.Equal(originalSample, ReadDacl(sample));
        await Console.Out.WriteLineAsync($"refs_planner_500k_total_ms={watch.ElapsedMilliseconds}");
    }

    private static string ReadDacl(string path) => Directory.Exists(path)
        ? new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access)
        : new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorSddlForm(AccessControlSections.Access);
}
