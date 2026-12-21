using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Dsh.Runtime;

/// <summary>Ordinary filesystem object checks shared by host services.</summary>
public static class FilePathAccess
{
    private const int IdentityBufferSize = 512;
    private const int LinuxCurrentDirectory = -100;
    private const uint LinuxInodeMask = 0x100;
    private const int LinuxInodeOffset = 32;
    private const int LinuxDeviceMajorOffset = 136;
    private const int LinuxDeviceMinorOffset = 140;
    private const int DarwinInodeOffset = 8;
    private const string WindowsExtendedPrefix = @"\\?\";
    private const int WindowsFileNotFound = 2;
    private const int WindowsPathNotFound = 3;
    private const uint WindowsOpenExisting = 3;
    private const uint WindowsBackupSemantics = 0x02000000;
    private const int WindowsFileIdInfo = 18;
    private const uint WindowsFileIdInfoSize = 24;
    private const int WindowsInitialPathChars = 260;
    private const uint WindowsVolumeNameDos = 0;
    private const int TransientIoRetryAttempts = 10;
    private static readonly TimeSpan TransientIoRetryDelay = TimeSpan.FromMilliseconds(50);

    private readonly record struct FileIdentity(ulong Volume, ulong IdLow, ulong IdHigh);

    /** Retries directory moves or deletes when Windows briefly holds handles during close unwind. */
    public static void RetryTransientIo(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception error) when (attempt < TransientIoRetryAttempts && error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(TransientIoRetryDelay);
            }
        }
    }

    /** Compares existing directories by filesystem object identity, independently of path casing. */
    public static bool SameDirectory(string left, string right)
        => Directory.Exists(left) && Directory.Exists(right) && DirectoryIdentity(left) == DirectoryIdentity(right);

    private static unsafe FileIdentity DirectoryIdentity(string path)
    {
        if (OperatingSystem.IsWindows())
            return WindowsDirectoryIdentity(path);
        var buffer = stackalloc byte[IdentityBufferSize];
        new Span<byte>(buffer, IdentityBufferSize).Clear();
        if (OperatingSystem.IsLinux())
        {
            if (statx(LinuxCurrentDirectory, path, 0, LinuxInodeMask, buffer) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot inspect the requested directory identity.");
            if ((*(uint*)buffer & LinuxInodeMask) == 0)
                throw new NotSupportedException("The filesystem does not expose directory inode identities.");
            var volume = ((ulong)*(uint*)(buffer + LinuxDeviceMajorOffset) << 32) | *(uint*)(buffer + LinuxDeviceMinorOffset);
            return new FileIdentity(volume, *(ulong*)(buffer + LinuxInodeOffset), 0);
        }
        if (OperatingSystem.IsMacOS())
        {
            if ((RuntimeInformation.ProcessArchitecture == Architecture.X64 ? statInode64(path, buffer) : stat(path, buffer)) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot inspect the requested directory identity.");
            return new FileIdentity(*(uint*)buffer, *(ulong*)(buffer + DarwinInodeOffset), 0);
        }
        throw new PlatformNotSupportedException("Directory identities require Windows, Linux or macOS.");
    }

    private static unsafe FileIdentity WindowsDirectoryIdentity(string path)
    {
        using var handle = OpenWindowsDirectory(path);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot open the requested directory for identity lookup.");
        var identity = stackalloc ulong[3];
        if (!GetFileInformationByHandleEx(handle, WindowsFileIdInfo, identity, WindowsFileIdInfoSize))
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot inspect the requested directory identity.");
        return new FileIdentity(identity[0], identity[1], identity[2]);
    }

    /// <summary>Gets the OS-resolved DOS path or reports that opening a local directory found no entry.</summary>
    /// <exception cref="DriveNotFoundException">The local drive has no mounted volume.</exception>
    [SupportedOSPlatform("windows")]
    public static unsafe (string? Path, bool Missing) ResolveWindowsLocalDirectoryPath(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        var drive = root.StartsWith(WindowsExtendedPrefix, StringComparison.Ordinal) ? root[WindowsExtendedPrefix.Length..] : root;
        if (drive.Length != 3 || !char.IsAsciiLetter(drive[0]) || drive[1] != ':')
            return (null, false);
        var driveType = new DriveInfo(drive).DriveType;
        if (driveType == DriveType.NoRootDirectory)
            throw new DriveNotFoundException($"The drive '{drive}' is unavailable. Check that it is mounted or choose a different directory.");
        if (driveType == DriveType.Network)
            return (null, false);
        using var handle = OpenWindowsDirectory(Path.TrimEndingDirectorySeparator(path));
        if (handle.IsInvalid)
            return (null, Marshal.GetLastPInvokeError() is WindowsFileNotFound or WindowsPathNotFound);
        Span<char> buffer = stackalloc char[WindowsInitialPathChars];
        while (true)
        {
            uint count;
            fixed (char* destination = buffer)
                count = GetFinalPathNameByHandleW(handle, destination, (uint)buffer.Length, WindowsVolumeNameDos);
            if (count == 0)
                return (null, false);
            if (count < buffer.Length)
                return (new string(buffer[..(int)count]), false);
            buffer = new char[checked((int)count)];
        }
    }

    private static SafeFileHandle OpenWindowsDirectory(string path)
    {
        var fullPath = Path.GetFullPath(path).Replace('/', '\\');
        if (!fullPath.StartsWith(WindowsExtendedPrefix, StringComparison.Ordinal))
            fullPath = fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                ? $@"\\?\UNC\{fullPath.AsSpan(2)}" : $"{WindowsExtendedPrefix}{fullPath}";
        return CreateFile(fullPath, 0, FileShare.ReadWrite | FileShare.Delete, 0,
            WindowsOpenExisting, WindowsBackupSemantics, 0);
    }

    public static bool IsReparsePoint(FileAttributes attributes)
        => attributes != (FileAttributes)(-1) && (attributes & FileAttributes.ReparsePoint) != 0;

    public static bool IsReparsePoint(string path)
        => IsReparsePoint(File.GetAttributes(path));

    public static bool IsSymbolicLinkOrReparsePoint(string path)
    {
        var info = new FileInfo(path);
        return info.LinkTarget is not null || IsReparsePoint(info.Attributes);
    }

    public static void DemandOrdinaryFile(string path, bool allowMissing)
    {
        CanonicalFilePath.DemandFilePath(path);
        var exists = File.Exists(path);
        if (exists && !IsOrdinaryFile(path) || Directory.Exists(path))
            throw new NotSupportedException("Plugin file capabilities require an ordinary file.");
        if (!exists && !allowMissing)
            throw new FileNotFoundException("The requested plugin file does not exist.");
        if (!OperatingSystem.IsLinux())
            return;
        var probe = exists ? path : Path.GetDirectoryName(path);
        while (probe is not null && !Directory.Exists(probe) && !File.Exists(probe))
            probe = Path.GetDirectoryName(probe);
        LinuxMountTable.DemandOrdinaryPath(probe ?? Path.GetPathRoot(path)!);
    }

    public static unsafe bool IsOrdinaryFile(string path)
    {
        if (OperatingSystem.IsWindows())
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device)) == 0;
        var buffer = stackalloc byte[512];
        new Span<byte>(buffer, 512).Clear();
        if (OperatingSystem.IsLinux())
        {
            if (statx(-100, path, 0, 1, buffer) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot inspect the requested file type.");
            return (*(ushort*)(buffer + 28) & 0xf000) == 0x8000;
        }
        if (OperatingSystem.IsMacOS())
        {
            if ((RuntimeInformation.ProcessArchitecture == Architecture.X64 ? statInode64(path, buffer) : stat(path, buffer)) != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Cannot inspect the requested file type.");
            return (*(ushort*)(buffer + 4) & 0xf000) == 0x8000;
        }
        throw new PlatformNotSupportedException("Ordinary file capabilities require Windows, Linux or macOS.");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern unsafe int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, byte* buffer);
    [DllImport("libc", EntryPoint = "stat", SetLastError = true)]
    private static extern unsafe int stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);
    [DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)]
    private static extern unsafe int statInode64([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* buffer);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe uint GetFinalPathNameByHandleW(SafeFileHandle handle, char* path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass,
        void* information, uint size);
}
