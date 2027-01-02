using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dsh.NtfsOffline;

/// <summary>Identifies open handles on a volume when an exclusive volume lock fails.</summary>
internal static class VolumeHandleDiagnostics
{
    private const int SystemExtendedHandleInformation = 64;
    private const uint ProcessDupHandle = 0x0040;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint DuplicateSameAccess = 0x00000002;
    private const int ObjectNameInformation = 1;
    private const uint FileTypeDisk = 1;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const uint TokenAdjustPrivileges = 0x00000020;
    private const uint TokenQuery = 0x00000008;
    private const uint SePrivilegeEnabled = 0x00000002;

    [StructLayout(LayoutKind.Explicit)]
    private struct HandleEntry
    {
        [FieldOffset(0)] public nint Object;
        [FieldOffset(8)] public nuint UniqueProcessId;
        [FieldOffset(16)] public nuint HandleValue;
        [FieldOffset(24)] public uint GrantedAccess;
        [FieldOffset(28)] public ushort CreatorBackTraceIndex;
        [FieldOffset(30)] public ushort ObjectTypeIndex;
        [FieldOffset(32)] public uint HandleAttributes;
        [FieldOffset(36)] public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, nint buffer, uint length, out uint returnLength);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryObject(SafeFileHandle handle, int informationClass, nint buffer, uint length, out uint returnLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(nint sourceProcess, nint sourceHandle, nint targetProcess, out nint targetHandle,
        uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint options);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, uint maximumLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    internal static string DescribeOpenHandles(string mountPoint, nint excludeHandle = 0)
    {
        try
        {
            EnableDebugPrivilege();
            var deviceName = QueryDosDevice(mountPoint);
            using var probe = File.OpenHandle(Environment.ProcessPath
                    ?? throw new InvalidOperationException("current process path is unavailable."),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entries = ReadHandleTable();
            var fileType = FindFileObjectTypeIndex(entries, probe.DangerousGetHandle());
            if (fileType is null)
                return "diagnostics unavailable (File object type index not found).";
            var matches = new List<string>();
            foreach (var entry in entries)
            {
                if (entry.ObjectTypeIndex != fileType)
                    continue;
                if (entry.UniqueProcessId == (nuint)Environment.ProcessId && entry.HandleValue == (nuint)excludeHandle)
                    continue;
                var name = ResolveName(entry);
                if (name is null || !IsVolumeObject(name, deviceName))
                    continue;
                var processName = ProcessName((int)entry.UniqueProcessId);
                matches.Add($"pid={(uint)entry.UniqueProcessId} process={processName} handle=0x{(ulong)entry.HandleValue:x} name={name}");
            }
            if (matches.Count == 0)
                return $"no open handles found for {deviceName}.";
            matches.Sort(StringComparer.Ordinal);
            return $"{matches.Count} open handle(s) on {deviceName}: " + string.Join("; ", matches);
        }
        catch (Exception error)
        {
            return $"diagnostics failed: {error.Message}";
        }
    }

    private static string QueryDosDevice(string mountPoint)
    {
        var device = mountPoint.Length >= 2 ? mountPoint[..2] : mountPoint;
        var target = new StringBuilder(1024);
        var length = QueryDosDeviceW(device, target, (uint)target.Capacity);
        if (length == 0)
            throw Win32.Error($"resolve the device path of {mountPoint}");
        var name = target.ToString();
        var terminator = name.IndexOf('\0');
        return terminator >= 0 ? name[..terminator] : name;
    }

    private static List<HandleEntry> ReadHandleTable()
    {
        var size = 1024 * 1024u;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal((int)size);
            try
            {
                var status = NtQuerySystemInformation(SystemExtendedHandleInformation, buffer, size, out var needed);
                if (status == StatusInfoLengthMismatch)
                {
                    size = Math.Max(needed + 65536, size * 2);
                    continue;
                }
                if (status < 0)
                    throw new Win32Exception(unchecked((int)RtlNtStatusToDosError(status)),
                        $"query system handles failed with NTSTATUS 0x{status:x8}.");
                var count = checked((int)Marshal.ReadIntPtr(buffer).ToInt64());
                var entries = new List<HandleEntry>(count);
                // SYSTEM_HANDLE_INFORMATION_EX has NumberOfHandles followed by Reserved before the entries.
                var pointer = buffer + nint.Size * 2;
                var entrySize = Marshal.SizeOf<HandleEntry>();
                for (var index = 0; index < count; index++)
                {
                    entries.Add(Marshal.PtrToStructure<HandleEntry>(pointer + index * entrySize));
                }
                return entries;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static ushort? FindFileObjectTypeIndex(List<HandleEntry> entries, nint handle)
    {
        var value = (nuint)handle.ToInt64();
        foreach (var entry in entries)
        {
            if (entry.UniqueProcessId == (nuint)Environment.ProcessId && entry.HandleValue == value)
                return entry.ObjectTypeIndex;
        }
        return null;
    }

    private static string? ResolveName(HandleEntry entry)
    {
        var process = OpenProcess(ProcessDupHandle | ProcessQueryLimitedInformation, false, (uint)entry.UniqueProcessId);
        if (process == 0)
            return null;
        try
        {
            if (!DuplicateHandle(process, (nint)entry.HandleValue, Win32.GetCurrentProcess(), out var duplicated,
                    0, false, DuplicateSameAccess))
                return null;
            using var safe = new SafeFileHandle(duplicated, ownsHandle: true);
            if (GetFileType(safe) != FileTypeDisk)
                return null;
            var size = 4096u;
            while (true)
            {
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    var status = NtQueryObject(safe, ObjectNameInformation, buffer, size, out var needed);
                    if (status == StatusInfoLengthMismatch)
                    {
                        size = Math.Max(needed + 512, size * 2);
                        continue;
                    }
                    if (status < 0)
                        return null;
                    var text = Marshal.PtrToStructure<UnicodeString>(buffer);
                    if (text.Buffer == 0 || text.Length == 0)
                        return null;
                    return Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            Win32.CloseHandle(process);
        }
    }

    private static bool IsVolumeObject(string name, string deviceName)
        => string.Equals(name, deviceName, StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(deviceName + "\\", StringComparison.OrdinalIgnoreCase);

    private static string ProcessName(int processId)
    {
        try
        {
            return Process.GetProcessById(processId).ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return "<unknown>";
        }
    }

    private static void EnableDebugPrivilege()
    {
        if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
            return;
        try
        {
            if (!Win32.LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid))
                return;
            var privileges = new Win32.TokenPrivileges
            {
                PrivilegeCount = 1,
                Luid = luid,
                Attributes = SePrivilegeEnabled,
            };
            _ = Win32.AdjustTokenPrivileges(token, false, ref privileges, 0, 0, 0);
        }
        finally
        {
            Win32.CloseHandle(token);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
