using System.Security.AccessControl;
using System.Security.Principal;

namespace Dsh.NtfsOffline;

/// <summary>Derives an ACL from an existing object's security descriptor without discarding its owner, SACL or DACL entries.</summary>
internal static class NtfsAclPreserver
{
    private const uint FullSecurityInformation = Win32.OwnerSecurityInformation | Win32.GroupSecurityInformation
        | Win32.DaclSecurityInformation | Win32.SaclSecurityInformation | Win32.LabelSecurityInformation;
    private const byte SystemMandatoryLabelAceType = 0x11;
    private const uint LowIntegrityNoWriteUp = 0x1;
    private const string LowIntegritySid = "S-1-16-4096";
    private const uint TokenAdjustPrivileges = 0x00000020;
    private const uint TokenQuery = 0x00000008;
    private const uint SePrivilegeEnabled = 0x00000002;

    public static byte[] ReadSecurityDescriptor(string path)
    {
        EnablePrivilege("SeSecurityPrivilege");
        _ = Win32.GetFileSecurityW(path, FullSecurityInformation, null, 0, out var needed);
        if (needed == 0)
            throw Win32.Error($"size the security descriptor of {path}");
        var buffer = new byte[needed];
        if (!Win32.GetFileSecurityW(path, FullSecurityInformation, buffer, (uint)buffer.Length, out needed))
            throw Win32.Error($"read the security descriptor of {path}");
        return buffer.AsSpan(0, (int)needed).ToArray();
    }

    public static byte[] Derive(byte[] existingDescriptor, bool isDirectory, SecurityIdentifier sid,
        int accessMask, bool lowIntegrityLabel)
    {
        var source = new RawSecurityDescriptor(existingDescriptor, 0);
        var dacl = CloneAcl(source.DiscretionaryAcl);
        for (var index = dacl.Count - 1; index >= 0; index--)
            if (dacl[index] is KnownAce ace && ace.SecurityIdentifier == sid)
                dacl.RemoveAce(index);
        var inheritFlags = isDirectory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None;
        var insertion = 0;
        while (insertion < dacl.Count && (dacl[insertion].AceFlags & AceFlags.Inherited) == 0)
            insertion++;
        dacl.InsertAce(insertion, new CommonAce(inheritFlags, AceQualifier.AccessAllowed, accessMask, sid, false, null));
        var controlFlags = source.ControlFlags | ControlFlags.DiscretionaryAclPresent;
        var sacl = source.SystemAcl;
        if (lowIntegrityLabel)
        {
            sacl = CloneAcl(source.SystemAcl);
            for (var index = sacl.Count - 1; index >= 0; index--)
                if ((byte)sacl[index].AceType == SystemMandatoryLabelAceType)
                    sacl.RemoveAce(index);
            sacl.InsertAce(0, BuildLowIntegrityAce(isDirectory));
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
        if (!Win32.SetFileSecurityW(path, FullSecurityInformation, descriptor, (uint)descriptor.Length))
            throw Win32.Error($"write the security descriptor of {path}");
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

    private static RawAcl CloneAcl(RawAcl? source)
    {
        if (source is null)
            return new RawAcl(GenericAcl.AclRevision, 4);
        var bytes = new byte[source.BinaryLength];
        source.GetBinaryForm(bytes, 0);
        return new RawAcl(bytes, 0);
    }

    private static GenericAce BuildLowIntegrityAce(bool isDirectory)
    {
        var sid = new SecurityIdentifier(LowIntegritySid);
        var sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);
        var bytes = new byte[8 + sidBytes.Length];
        bytes[0] = SystemMandatoryLabelAceType;
        bytes[1] = (byte)(isDirectory ? AceFlags.ContainerInherit | AceFlags.ObjectInherit : AceFlags.None);
        BitConverter.TryWriteBytes(bytes.AsSpan(2), (ushort)bytes.Length);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), LowIntegrityNoWriteUp);
        sidBytes.CopyTo(bytes, 8);
        return GenericAce.CreateFromBinaryForm(bytes, 0);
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
