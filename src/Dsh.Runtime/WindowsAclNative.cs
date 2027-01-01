using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace Dsh.Runtime;

/// <summary>Shared native handle-based DACL, label and file security descriptor I/O.</summary>
[SupportedOSPlatform("windows")]
public static class WindowsAclNative
{
    public const uint OwnerSecurityInformation = 0x00000001;
    public const uint GroupSecurityInformation = 0x00000002;
    public const uint DaclSecurityInformation = 0x00000004;
    public const uint SaclSecurityInformation = 0x00000008;
    public const uint LabelSecurityInformation = 0x00000010;
    public const int SeFileObject = 1;
    private const uint AutoInheritRequest = 0x100;
    private const uint SecurityAccess = 0x160000;
    private const uint ReadAttributes = 0x80;
    private const uint WriteOwner = 0x80000;
    private const uint ShareAll = 7;
    private const uint CaseInsensitive = 0x40;
    private const uint SynchronousOpenReparsePoint = 0x200020;

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint Root;
        public nint Name;
        public uint Attributes;
        public nint Security;
        public nint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus
    {
        public nint Status;
        public nuint Information;
    }

    /// <summary>How a DACL write should handle the protected DACL control bit.</summary>
    public enum DaclControl
    {
        Preserve,
        Protect,
        Inherit,
    }

    [DllImport("ntdll.dll")]
    private static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatus status, uint share, uint options);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("ntdll.dll")]
    private static extern int NtSetSecurityObject(SafeFileHandle handle, uint securityInformation, nint securityDescriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint information, out nint owner,
        out nint group, out nint dacl, out nint sacl, out nint descriptor);
    [DllImport("advapi32.dll")]
    private static extern uint SetSecurityInfo(SafeFileHandle handle, int type, uint information, nint owner,
        nint group, nint dacl, nint sacl);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string descriptor, uint revision,
        out nint converted, out uint size);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorSacl(nint descriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool present, out nint sacl,
        [MarshalAs(UnmanagedType.Bool)] out bool defaulted);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileSecurityW(string path, uint information, byte[]? descriptor, uint length,
        out uint needed);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileSecurityW(string path, uint information, byte[] descriptor, uint length);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint value);

    public static unsafe SafeFileHandle OpenSecurityHandle(string path, bool writable)
    {
        var dosPath = path.Replace('/', '\\').AsSpan();
        var nativePath = dosPath.StartsWith(@"\\?\", StringComparison.Ordinal) ? $@"\??\{dosPath[4..]}"
            : dosPath.StartsWith(@"\\", StringComparison.Ordinal) ? $@"\??\UNC\{dosPath[2..]}" : $@"\??\{dosPath}";
        fixed (char* text = nativePath)
        {
            var name = new UnicodeString
            {
                Length = checked((ushort)(nativePath.Length * 2)),
                MaximumLength = checked((ushort)(nativePath.Length * 2)),
                Buffer = (nint)text,
            };
            var attributes = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes),
                Name = (nint)(&name),
                Attributes = CaseInsensitive,
            };
            var status = NtOpenFile(out var handle, SecurityAccess | ReadAttributes | (writable ? WriteOwner : 0),
                ref attributes, out _, ShareAll, SynchronousOpenReparsePoint);
            if (status >= 0)
                return handle;
            handle.Dispose();
            throw new Win32Exception((int)RtlNtStatusToDosError(status),
                "Cannot open the declared path for its ACL operation.");
        }
    }

    public static byte[]? ReadAclBytes(SafeFileHandle handle, uint information, out ushort controlFlags,
        string errorMessage)
    {
        controlFlags = 0;
        nint descriptor = 0;
        try
        {
            var error = GetSecurityInfo(handle, SeFileObject, information, out _, out _, out var dacl,
                out var sacl, out descriptor);
            if (error != 0)
                throw new Win32Exception((int)error, errorMessage);
            if (descriptor != 0)
                controlFlags = unchecked((ushort)Marshal.ReadInt16(descriptor, 2));
            var pointer = information == DaclSecurityInformation ? dacl : sacl;
            if (pointer == 0)
                return null;
            var bytes = new byte[(ushort)Marshal.ReadInt16(pointer, 2)];
            Marshal.Copy(pointer, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            if (descriptor != 0)
                LocalFree(descriptor);
        }
    }

    public static RawAcl? ReadDacl(SafeFileHandle handle, out ushort controlFlags, string errorMessage,
        string? missingAclMessage = null)
    {
        var bytes = ReadAclBytes(handle, DaclSecurityInformation, out controlFlags, errorMessage);
        if (bytes is null)
        {
            if (missingAclMessage is not null)
                throw new NotSupportedException(missingAclMessage);
            return null;
        }
        return new RawAcl(bytes, 0);
    }

    public static void WriteDacl(SafeFileHandle handle, RawAcl acl, ushort controlFlags, DaclControl control,
        string errorMessage, bool preserveAutoInherit = true)
    {
        var flags = (ControlFlags)((controlFlags & ~0x8000) | (ushort)ControlFlags.DiscretionaryAclPresent);
        if (!preserveAutoInherit)
            flags &= ~ControlFlags.DiscretionaryAclAutoInherited;
        else if ((controlFlags & (ushort)ControlFlags.DiscretionaryAclAutoInherited) != 0)
            flags |= (ControlFlags)AutoInheritRequest;
        if (control == DaclControl.Protect)
            flags |= ControlFlags.DiscretionaryAclProtected;
        else if (control == DaclControl.Inherit)
            flags &= ~ControlFlags.DiscretionaryAclProtected;
        var descriptor = new RawSecurityDescriptor(flags, null, null, null, acl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        SetSecurityDescriptor(handle, bytes, errorMessage);
    }

    public static void RestoreDacl(SafeFileHandle handle, byte[]? oldDaclBytes, ushort oldControlFlags,
        string errorMessage)
    {
        if (oldDaclBytes is null)
        {
            var empty = new RawSecurityDescriptor(0, null, null, null, null);
            var bytes = new byte[empty.BinaryLength];
            empty.GetBinaryForm(bytes, 0);
            SetSecurityDescriptor(handle, bytes, errorMessage);
            return;
        }
        WriteDacl(handle, new RawAcl(oldDaclBytes, 0), oldControlFlags, DaclControl.Preserve, errorMessage);
    }

    public static unsafe void SetSecurityDescriptor(SafeFileHandle handle, byte[] bytes, string errorMessage)
    {
        fixed (byte* pointer = bytes)
        {
            var status = NtSetSecurityObject(handle, DaclSecurityInformation, (nint)pointer);
            if (status < 0)
                throw new Win32Exception((int)RtlNtStatusToDosError(status), errorMessage);
        }
    }

    public static byte[]? ReadLabel(SafeFileHandle handle, string errorMessage)
        => ReadAclBytes(handle, LabelSecurityInformation, out _, errorMessage);

    public static unsafe void WriteLabelBytes(SafeFileHandle handle, byte[]? labelBytes, string errorMessage)
    {
        fixed (byte* pointer = labelBytes)
        {
            var error = SetSecurityInfo(handle, SeFileObject, LabelSecurityInformation, 0, 0, 0, (nint)pointer);
            if (error != 0)
                throw new Win32Exception((int)error, errorMessage);
        }
    }

    public static void ClearLabel(SafeFileHandle handle, string errorMessage)
    {
        var emptyAcl = new RawAcl(GenericAcl.AclRevision, 1);
        var bytes = new byte[emptyAcl.BinaryLength];
        emptyAcl.GetBinaryForm(bytes, 0);
        WriteLabelBytes(handle, bytes, errorMessage);
    }

    public static byte[] LowIntegrityLabelSacl(bool directory)
    {
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(WindowsAclEditor.LowIntegrityLabelSddl(directory), 1,
                out var descriptor, out _))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot construct the low integrity label.");
        try
        {
            if (!GetSecurityDescriptorSacl(descriptor, out _, out var sacl, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot read the low integrity label.");
            if (sacl == 0)
                throw new InvalidOperationException("The low integrity label has no SACL.");
            var bytes = new byte[(ushort)Marshal.ReadInt16(sacl, 2)];
            Marshal.Copy(sacl, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    public static void WriteLowIntegrityLabel(SafeFileHandle handle, bool directory, string errorMessage)
        => WriteLabelBytes(handle, LowIntegrityLabelSacl(directory), errorMessage);

    public static byte[] ReadFileSecurityDescriptor(string path, uint information)
    {
        _ = GetFileSecurityW(path, information, null, 0, out var needed);
        if (needed == 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot size the security descriptor of {path}.");
        var buffer = new byte[needed];
        if (!GetFileSecurityW(path, information, buffer, (uint)buffer.Length, out needed))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot read the security descriptor of {path}.");
        return buffer.AsSpan(0, (int)needed).ToArray();
    }

    public static void WriteFileSecurityDescriptor(string path, uint information, byte[] descriptor)
    {
        if (!SetFileSecurityW(path, information, descriptor, (uint)descriptor.Length))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), $"Cannot write the security descriptor of {path}.");
    }
}
