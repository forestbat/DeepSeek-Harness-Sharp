using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Dsh.Sandbox;

[SupportedOSPlatform("windows")]
internal readonly record struct WindowsUsnChange(
    long FileReferenceNumber, long ParentFileReferenceNumber, long Usn, uint Reason,
    uint FileAttributes, string Name);

[SupportedOSPlatform("windows")]
internal sealed class WindowsAclUsnCursor
{
    public long JournalId { get; init; }
    public long NextUsn { get; set; }
    public long LowestValidUsn { get; init; }
}

/// <summary>Reads NTFS USN journal changes for incremental online ACL repair.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsAclUsnJournal
{
    private const uint QueryUsnJournal = 0x000900F4;
    private const uint ReadUsnJournal = 0x000900BB;
    private const int OutputBufferSize = 64 * 1024;
    private const int ErrorInvalidFunction = 1;
    private const int ErrorAccessDenied = 5;
    private const int ErrorNotSupported = 50;
    private const int ErrorJournalDeleteInProgress = 1178;
    private const int ErrorJournalNotActive = 1179;
    private const int ErrorJournalEntryDeleted = 1181;

    /// <summary>Returns the journal cursor, or null when the volume has no active USN journal.</summary>
    internal static WindowsAclUsnCursor? TryQuery(string mountPoint)
    {
        try
        {
            using var handle = OpenVolume(mountPoint);
            var output = Marshal.AllocHGlobal(80);
            try
            {
                if (!WindowsNative.DeviceIoControl(handle, QueryUsnJournal, 0, 0, output, 80, out var returned, 0))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (IsJournalUnavailable(error))
                        return null;
                    throw new Win32Exception(error, "query the NTFS USN journal");
                }
                if (returned < 48)
                    throw new InvalidDataException("the NTFS USN journal query returned too few bytes.");
                return new WindowsAclUsnCursor
                {
                    JournalId = Marshal.ReadInt64(output, 0),
                    NextUsn = Marshal.ReadInt64(output, 16),
                    LowestValidUsn = Marshal.ReadInt64(output, 24),
                };
            }
            finally
            {
                Marshal.FreeHGlobal(output);
            }
        }
        catch (Win32Exception error) when (IsJournalUnavailable(error.NativeErrorCode))
        {
            return null;
        }
    }

    /// <summary>Returns the pending changes, or null when the volume USN journal is unavailable.</summary>
    internal static List<WindowsUsnChange>? TryRead(string mountPoint, WindowsAclUsnCursor cursor, uint reasonMask = 0xFFFFFFFF)
    {
        try
        {
            using var handle = OpenVolume(mountPoint);
            var output = Marshal.AllocHGlobal(OutputBufferSize);
            var input = Marshal.AllocHGlobal(Marshal.SizeOf<WindowsNative.UsnReadJournalData>());
            var result = new List<WindowsUsnChange>();
            try
            {
                while (true)
                {
                    var request = new WindowsNative.UsnReadJournalData
                    {
                        StartUsn = cursor.NextUsn,
                        ReasonMask = reasonMask,
                        ReturnOnlyOnClose = 0,
                        Timeout = 0,
                        BytesToWaitFor = 0,
                        UsnJournalId = cursor.JournalId,
                    };
                    Marshal.StructureToPtr(request, input, false);
                    if (!WindowsNative.DeviceIoControl(handle, ReadUsnJournal, input,
                            Marshal.SizeOf<WindowsNative.UsnReadJournalData>(), output, OutputBufferSize, out var returned, 0))
                    {
                        var error = Marshal.GetLastPInvokeError();
                        if (IsJournalUnavailable(error))
                            return null;
                        throw new Win32Exception(error, "read the NTFS USN journal");
                    }
                    if (returned < 8)
                        break;
                    var nextUsn = Marshal.ReadInt64(output, 0);
                    var offset = 8;
                    var sawRecord = false;
                    while (offset + 60 <= returned)
                    {
                        var recordLength = checked((int)Marshal.ReadInt32(output, offset));
                        if (recordLength < 60 || offset + recordLength > returned)
                            break;
                        var fileReference = Marshal.ReadInt64(output, offset + 8);
                        var parentReference = Marshal.ReadInt64(output, offset + 16);
                        var usn = Marshal.ReadInt64(output, offset + 24);
                        var reason = unchecked((uint)Marshal.ReadInt32(output, offset + 40));
                        var attributes = unchecked((uint)Marshal.ReadInt32(output, offset + 52));
                        var nameLength = unchecked((ushort)Marshal.ReadInt16(output, offset + 56));
                        var nameOffset = unchecked((ushort)Marshal.ReadInt16(output, offset + 58));
                        var name = string.Empty;
                        if (nameLength > 0 && nameOffset + nameLength <= recordLength)
                        {
                            var bytes = new byte[nameLength];
                            Marshal.Copy(output + offset + nameOffset, bytes, 0, nameLength);
                            name = Encoding.Unicode.GetString(bytes);
                        }
                        result.Add(new WindowsUsnChange(fileReference, parentReference, usn, reason, attributes, name));
                        sawRecord = true;
                        offset += recordLength;
                    }
                    if (nextUsn <= cursor.NextUsn)
                        break;
                    cursor.NextUsn = nextUsn;
                    if (!sawRecord || returned < OutputBufferSize)
                        break;
                }
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(input);
                Marshal.FreeHGlobal(output);
            }
        }
        catch (Win32Exception error) when (IsJournalUnavailable(error.NativeErrorCode))
        {
            return null;
        }
    }

    private static bool IsJournalUnavailable(int error)
        => error is ErrorInvalidFunction or ErrorAccessDenied or ErrorNotSupported or ErrorJournalDeleteInProgress
            or ErrorJournalNotActive or ErrorJournalEntryDeleted;

    private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenVolume(string mountPoint)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(mountPoint));
        if (root is null || root.Length != 3 || root[1] != ':' || root[2] != '\\')
            throw new ArgumentException("USN journal access requires a drive-letter volume.", nameof(mountPoint));
        var handle = WindowsNative.CreateFileW($@"\\.\{root[0]}:", 0x80000000 | 0x40000000, 7, 0, 3, 0, 0);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "open the NTFS volume for USN journal access");
        return handle;
    }
}
