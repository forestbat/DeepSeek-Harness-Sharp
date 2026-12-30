using System.Security.AccessControl;
using System.Security.Principal;
using Dsh.Runtime;

namespace Dsh.NtfsOffline;

/// <summary>Derives an ACL from an existing object's security descriptor without discarding its owner, SACL or DACL entries.</summary>
internal static class NtfsAclPreserver
{
    private const uint FullSecurityInformation = WindowsAclNative.OwnerSecurityInformation
        | WindowsAclNative.GroupSecurityInformation | WindowsAclNative.DaclSecurityInformation
        | WindowsAclNative.SaclSecurityInformation | WindowsAclNative.LabelSecurityInformation;
    private const uint TokenAdjustPrivileges = 0x00000020;
    private const uint TokenQuery = 0x00000008;
    private const uint SePrivilegeEnabled = 0x00000002;

    public static byte[] ReadSecurityDescriptor(string path)
    {
        EnablePrivilege("SeSecurityPrivilege");
        return WindowsAclNative.ReadFileSecurityDescriptor(path, FullSecurityInformation);
    }

    public static byte[] Derive(byte[] existingDescriptor, bool isDirectory, SecurityIdentifier sid,
        int accessMask, bool lowIntegrityLabel)
    {
        var source = new RawSecurityDescriptor(existingDescriptor, 0);
        var dacl = WindowsAclEditor.Clone(source.DiscretionaryAcl);
        dacl = WindowsAclEditor.SetSidAccess(dacl, sid, accessMask, isDirectory);
        var controlFlags = source.ControlFlags | ControlFlags.DiscretionaryAclPresent;
        var sacl = source.SystemAcl;
        if (lowIntegrityLabel)
        {
            sacl = WindowsAclEditor.Clone(source.SystemAcl);
            for (var index = sacl.Count - 1; index >= 0; index--)
                if ((byte)sacl[index].AceType == 0x11)
                    sacl.RemoveAce(index);
            sacl.InsertAce(0, WindowsAclEditor.BuildLowIntegrityAce(isDirectory));
            controlFlags |= ControlFlags.SystemAclPresent;
        }
        var descriptor = new RawSecurityDescriptor(controlFlags, source.Owner, source.Group, sacl, dacl);
        var result = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(result, 0);
        return result;
    }

    public static void ApplySecurityDescriptor(string path, byte[] descriptor)
    {
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeSecurityPrivilege");
        WindowsAclNative.WriteFileSecurityDescriptor(path, FullSecurityInformation, descriptor);
    }

    public static string CreateTemplate(string templateRoot, uint oldSecurityId, bool isDirectory, byte[] descriptor)
    {
        Directory.CreateDirectory(templateRoot);
        var name = $"dsh-preserve-{oldSecurityId:x}-{(isDirectory ? 'd' : 'f')}";
        var path = Path.Combine(templateRoot, name);
        if (isDirectory)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
            Directory.CreateDirectory(path);
        }
        else
        {
            if (File.Exists(path))
                File.Delete(path);
            File.WriteAllText(path, string.Empty);
        }
        ApplySecurityDescriptor(path, descriptor);
        return path;
    }

    private static void EnablePrivilege(string name)
    {
        if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
            throw Win32.Error($"open the process token for {name}");
        try
        {
            if (!Win32.LookupPrivilegeValueW(null, name, out var luid))
                throw Win32.Error($"look up privilege {name}");
            var privileges = new Win32.TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled,
            };
            Win32.Check(Win32.AdjustTokenPrivileges(token, false, ref privileges, 0, 0, 0),
                $"enable privilege {name}");
        }
        finally
        {
            Win32.CloseHandle(token);
        }
    }
}
