using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Dsh.NtfsOffline;

/// <summary>Creates a shared NTFS security descriptor through the Windows API and resolves its MFT record number.</summary>
internal static class AclTemplate
{
    internal const int ReadExecuteMask = 0x1200A9;
    internal const int ModifyMask = 0x1301BF;
    private const int AclHeaderSizeOffset = 2;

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
        using var handle = OpenDirectory(path, 0);
        Win32.Check(Win32.GetFileInformationByHandle(handle, out var information), $"query the file ID of {path}");
        var fileId = ((ulong)information.FileIndexHigh << 32) | information.FileIndexLow;
        return fileId & 0x0000FFFFFFFFFFFFUL;
    }

    private static SafeFileHandle OpenDirectory(string path, uint access)
    {
        var handle = Win32.CreateFileW(path, access, Win32.FileShareAll, 0, Win32.OpenExisting,
            Win32.FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
            throw Win32.Error($"open {path}");
        return handle;
    }

    private static unsafe void ApplyDacl(SafeFileHandle handle, SecurityIdentifier sid, int accessMask)
    {
        var error = Win32.GetSecurityInfo(handle, Win32.SeFileObject, Win32.DaclSecurityInformation,
            out _, out _, out var daclPointer, out _, out var descriptor);
        Win32.CheckError(error, "read the template directory DACL");
        RawAcl acl;
        try
        {
            if (daclPointer == 0)
                acl = new RawAcl(GenericAcl.AclRevision, 4);
            else
            {
                var size = (ushort)Marshal.ReadInt16(daclPointer, AclHeaderSizeOffset);
                var bytes = new byte[size];
                Marshal.Copy(daclPointer, bytes, 0, bytes.Length);
                acl = new RawAcl(bytes, 0);
            }
        }
        finally
        {
            if (descriptor != 0)
                Win32.LocalFree(descriptor);
        }
        for (var index = acl.Count - 1; index >= 0; index--)
            if (acl[index] is KnownAce ace && ace.SecurityIdentifier == sid)
                acl.RemoveAce(index);
        const AceFlags inherit = AceFlags.ContainerInherit | AceFlags.ObjectInherit;
        var insertion = 0;
        while (insertion < acl.Count && (acl[insertion].AceFlags & AceFlags.Inherited) == 0)
            insertion++;
        acl.InsertAce(insertion, new CommonAce(inherit, AceQualifier.AccessAllowed, accessMask, sid, false, null));
        var binary = new byte[acl.BinaryLength];
        acl.GetBinaryForm(binary, 0);
        fixed (byte* pointer = binary)
        {
            error = Win32.SetSecurityInfo(handle, Win32.SeFileObject, Win32.DaclSecurityInformation,
                0, 0, (nint)pointer, 0);
        }
        Win32.CheckError(error, "write the template directory DACL");
    }

    private static void ApplyLowLabel(SafeFileHandle handle)
    {
        // Directory label propagates to descendants and files created inside the directory.
        Win32.Check(Win32.ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;OICI;NW;;;LW)", 1,
            out var descriptor, out _), "construct the low integrity label");
        try
        {
            Win32.Check(Win32.GetSecurityDescriptorSacl(descriptor, out _, out var sacl, out _),
                "read the low integrity label");
            var error = Win32.SetSecurityInfo(handle, Win32.SeFileObject, Win32.LabelSecurityInformation,
                0, 0, 0, sacl);
            Win32.CheckError(error, "write the low integrity label");
        }
        finally
        {
            Win32.LocalFree(descriptor);
        }
    }
}
