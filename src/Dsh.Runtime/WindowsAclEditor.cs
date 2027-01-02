using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;

namespace Dsh.Runtime;

/// <summary>Shared managed ACL edits used by offline NTFS tools and the online Windows sandbox lease.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsAclEditor
{
    private const byte SystemMandatoryLabelAceType = 0x11;
    private const uint LowIntegrityNoWriteUp = 0x1;
    private const string LowIntegritySid = "S-1-16-4096";
    private static readonly AceFlags InheritFlags = AceFlags.ContainerInherit | AceFlags.ObjectInherit;
    private const string DirectoryLowLabelSddl = "S:(ML;OICI;NW;;;LW)";
    private const string FileLowLabelSddl = "S:(ML;;NW;;;LW)";

    public static RawAcl Clone(RawAcl? source)
    {
        if (source is null)
            return new RawAcl(GenericAcl.AclRevision, 4);
        var bytes = new byte[source.BinaryLength];
        source.GetBinaryForm(bytes, 0);
        return new RawAcl(bytes, 0);
    }

    public static bool Same(RawAcl first, RawAcl second)
    {
        if (first.BinaryLength != second.BinaryLength)
            return false;
        var firstBytes = new byte[first.BinaryLength];
        var secondBytes = new byte[second.BinaryLength];
        first.GetBinaryForm(firstBytes, 0);
        second.GetBinaryForm(secondBytes, 0);
        return firstBytes.AsSpan().SequenceEqual(secondBytes);
    }

    public static void RemoveSidAces(RawAcl acl, SecurityIdentifier sid)
    {
        for (var index = acl.Count - 1; index >= 0; index--)
            if (acl[index] is KnownAce ace && ace.SecurityIdentifier == sid)
                acl.RemoveAce(index);
    }

    public static RawAcl SetSidAccess(RawAcl acl, SecurityIdentifier sid, int access, int deniedAccess,
        bool directory, out RawAcl? unprotectedAcl)
    {
        var objectAccess = access;
        var childAccess = directory ? access : 0;
        var protectInheritance = false;
        for (var index = acl.Count - 1; index >= 0; index--)
            if (acl[index] is CommonAce ace && ace.SecurityIdentifier == sid)
            {
                if (ace.AceQualifier == AceQualifier.AccessAllowed)
                {
                    if ((ace.AceFlags & AceFlags.InheritOnly) == 0)
                        objectAccess |= ace.AccessMask;
                    if ((ace.AceFlags & (AceFlags.ContainerInherit | AceFlags.ObjectInherit)) != 0)
                        childAccess |= ace.AccessMask;
                    protectInheritance |= (ace.AceFlags & AceFlags.Inherited) != 0 && (ace.AccessMask & deniedAccess) != 0;
                }
                acl.RemoveAce(index);
            }
        unprotectedAcl = null;
        if (protectInheritance)
        {
            unprotectedAcl = acl;
            acl = new RawAcl(acl.Revision, acl.Count + 2);
            for (var index = 0; index < unprotectedAcl.Count; index++)
                acl.InsertAce(index, unprotectedAcl[index]);
        }
        objectAccess &= ~deniedAccess;
        if (directory)
            childAccess &= ~deniedAccess;
        var insertion = 0;
        while (insertion < acl.Count && (acl[insertion].AceFlags & AceFlags.Inherited) == 0)
            insertion++;
        if (objectAccess == childAccess && objectAccess != 0)
            acl.InsertAce(insertion, new CommonAce(InheritFlags, AceQualifier.AccessAllowed, objectAccess, sid, false, null));
        else
        {
            if (objectAccess != 0)
                acl.InsertAce(insertion++, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, objectAccess, sid, false, null));
            if (childAccess != 0)
                acl.InsertAce(insertion, new CommonAce(InheritFlags | AceFlags.InheritOnly, AceQualifier.AccessAllowed, childAccess, sid, false, null));
        }
        return acl;
    }

    public static RawAcl SetSidAccess(RawAcl acl, SecurityIdentifier sid, int access, bool directory)
        => SetSidAccess(acl, sid, access, 0, directory, out _);

    public static void RestoreInheritedAces(RawAcl acl, RawAcl? original)
    {
        if (original is null)
            return;
        for (var index = 0; index < original.Count; index++)
        {
            if ((original[index].AceFlags & AceFlags.Inherited) == 0)
                continue;
            var converted = original[index].Copy();
            converted.AceFlags &= ~AceFlags.Inherited;
            var retainedExplicit = 0;
            for (var before = 0; before < original.Count; before++)
                if (original[before].Equals(converted))
                    retainedExplicit++;
            for (var current = acl.Count - 1; current >= 0; current--)
                if (acl[current].Equals(converted) && retainedExplicit-- <= 0)
                {
                    acl.RemoveAce(current);
                    break;
                }
        }
    }

    public static string LowIntegrityLabelSddl(bool directory) => directory ? DirectoryLowLabelSddl : FileLowLabelSddl;

    public static GenericAce BuildLowIntegrityAce(bool isDirectory)
    {
        var sid = new SecurityIdentifier(LowIntegritySid);
        var sidBytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(sidBytes, 0);
        var bytes = new byte[8 + sidBytes.Length];
        bytes[0] = SystemMandatoryLabelAceType;
        bytes[1] = (byte)(isDirectory ? InheritFlags : AceFlags.None);
        BitConverter.TryWriteBytes(bytes.AsSpan(2), (ushort)bytes.Length);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), LowIntegrityNoWriteUp);
        sidBytes.CopyTo(bytes, 8);
        return GenericAce.CreateFromBinaryForm(bytes, 0);
    }
}
