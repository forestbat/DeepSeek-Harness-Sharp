using System.Security.AccessControl;
using System.Security.Principal;
using Dsh.Runtime;
using Microsoft.Win32.SafeHandles;

namespace Dsh.NtfsOffline;

/// <summary>Creates a shared NTFS security descriptor through the Windows API and resolves its MFT record number.</summary>
internal static class AclTemplate
{
    internal const int ReadExecuteMask = 0x1200A9;
    internal const int ModifyMask = 0x1301BF;

    public static void Apply(string directory, SecurityIdentifier sid, int accessMask, bool lowIntegrityLabel)
    {
        Directory.CreateDirectory(directory);
        using var handle = OpenDirectory(directory, Win32.ReadControl | Win32.WriteDacl | Win32.WriteOwner);
        ApplyDacl(handle, sid, accessMask);
        if (lowIntegrityLabel)
            ApplyLowLabel(handle);
    }

    public static ulong GetRecordNumber(string path)
    {
        return GetFileId(path) & 0x0000FFFFFFFFFFFFUL;
    }

    public static ulong GetFileId(string path)
    {
        using var handle = OpenDirectory(path, 0);
        Win32.Check(Win32.GetFileInformationByHandle(handle, out var information), $"query the file ID of {path}");
        return ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
    }

    private static SafeFileHandle OpenDirectory(string path, uint access)
    {
        var handle = Win32.CreateFileW(path, access, Win32.FileShareAll, 0, Win32.OpenExisting,
            Win32.FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
            throw Win32.Error($"open {path}");
        return handle;
    }

    private static void ApplyDacl(SafeFileHandle handle, SecurityIdentifier sid, int accessMask)
    {
        var acl = WindowsAclNative.ReadDacl(handle, out var controlFlags, "read the template directory DACL")
            ?? new RawAcl(GenericAcl.AclRevision, 4);
        acl = WindowsAclEditor.SetSidAccess(acl, sid, accessMask, directory: true);
        WindowsAclNative.WriteDacl(handle, acl, controlFlags, WindowsAclNative.DaclControl.Preserve,
            "write the template directory DACL");
    }

    private static void ApplyLowLabel(SafeFileHandle handle)
        // Directory label propagates to descendants and files created inside the directory.
        => WindowsAclNative.WriteLowIntegrityLabel(handle, directory: true, "write the low integrity label");
}
