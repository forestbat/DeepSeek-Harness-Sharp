using System.Runtime.InteropServices;

namespace Dsh.NtfsOffline;

/// <summary>Queries and reads USN journal changes for directory index cache validation.</summary>
internal static class RefsUsnJournal
{
    private const uint QueryUsnJournal = 0x000900F4;
    private const uint ReadUsnJournal = 0x000900BB;
    private const uint SecurityChangeReason = 0x00000800;
    private const int OutputBufferSize = 64 * 1024;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;

    internal readonly record struct Cursor(long JournalId, long NextUsn, long LowestValidUsn);

    internal readonly record struct Change(ulong FileReferenceNumber, ulong ParentFileReferenceNumber, uint Reason);

    internal static Cursor? TryQuery(string mountPoint)
    {
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            return null;
        var handle = Win32.CreateFileW($@"\\.\{mountPoint[0]}:", GenericRead | GenericWrite,
            Win32.FileShareAll, 0, Win32.OpenExisting, 0, 0);
        if (handle.IsInvalid)
            return null;
        try
        {
            var output = Marshal.AllocHGlobal(80);
            try
            {
                if (!Win32.DeviceIoControl(handle, QueryUsnJournal, 0, 0, output, 80, out var returned, 0)
                    || returned < 48)
                    return null;
                var firstUsn = Marshal.ReadInt64(output, 8);
                var lowestValidUsn = Marshal.ReadInt64(output, 24);
                return new Cursor(Marshal.ReadInt64(output, 0), Marshal.ReadInt64(output, 16),
                    Math.Max(firstUsn, lowestValidUsn));
            }
            finally
            {
                Marshal.FreeHGlobal(output);
            }
        }
        finally
        {
            handle.Dispose();
        }
    }

    internal static List<Change>? ReadChanges(string mountPoint, Cursor from, long targetNextUsn)
    {
        if (targetNextUsn <= from.NextUsn)
            return [];
        var handle = Win32.CreateFileW($@"\\.\{mountPoint[0]}:", GenericRead | GenericWrite,
            Win32.FileShareAll, 0, Win32.OpenExisting, 0, 0);
        if (handle.IsInvalid)
            return null;
        var output = Marshal.AllocHGlobal(OutputBufferSize);
        var input = Marshal.AllocHGlobal(40);
        var changes = new List<Change>();
        try
        {
            var startUsn = from.NextUsn;
            while (startUsn < targetNextUsn)
            {
                Marshal.WriteInt64(input, 0, startUsn);
                Marshal.WriteInt32(input, 8, unchecked((int)(0xFFFFFFFFu & ~SecurityChangeReason)));
                Marshal.WriteInt32(input, 12, 0);
                Marshal.WriteInt64(input, 16, 0);
                Marshal.WriteInt64(input, 24, 0);
                Marshal.WriteInt64(input, 32, from.JournalId);
                if (!Win32.DeviceIoControl(handle, ReadUsnJournal, input, 40, output, OutputBufferSize,
                        out var returned, 0))
                    return null;
                if (returned < 8)
                    break;
                var nextUsn = Marshal.ReadInt64(output, 0);
                var offset = 8;
                while (offset + 60 <= returned)
                {
                    var recordLength = checked((int)Marshal.ReadInt32(output, offset));
                    if (recordLength < 60 || offset + recordLength > returned)
                        break;
                    var reason = unchecked((uint)Marshal.ReadInt32(output, offset + 40));
                    var effective = reason & ~0x80000000u;
                    if (effective != 0 && (effective & ~SecurityChangeReason) != 0)
                    {
                        changes.Add(new Change(
                            unchecked((ulong)Marshal.ReadInt64(output, offset + 8)),
                            unchecked((ulong)Marshal.ReadInt64(output, offset + 16)),
                            reason));
                    }
                    offset += recordLength;
                }
                if (nextUsn <= startUsn)
                    break;
                startUsn = nextUsn;
            }
            return startUsn >= targetNextUsn ? changes : null;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
            handle.Dispose();
        }
    }
}
