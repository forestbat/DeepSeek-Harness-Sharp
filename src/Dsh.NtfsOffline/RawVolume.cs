using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dsh.NtfsOffline;

/// <summary>Exclusive raw access to a mounted volume temporarily locked and dismounted; the drive letter is restored on disposal.</summary>
internal sealed class RawVolume : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly string _mountPoint;
    private readonly string _volumeGuid;
    private readonly int _sectorSize;
    private readonly bool _locked;
    private readonly bool _overlapped;
    private readonly string _devicePath;
    private bool _disposed;

    private RawVolume(SafeFileHandle handle, string mountPoint, string volumeGuid, int sectorSize, bool locked,
        bool overlapped)
    {
        _handle = handle;
        _mountPoint = mountPoint;
        _volumeGuid = volumeGuid;
        _sectorSize = sectorSize;
        _locked = locked;
        _overlapped = overlapped;
        _devicePath = $@"\\.\{mountPoint[0]}:";
    }

    internal bool SupportsConcurrentRead => _overlapped;

    public static RawVolume LockAndDismount(string mountPoint)
    {
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new ArgumentException("volume must be a drive letter root such as G:\\", nameof(mountPoint));
        var volumeName = new StringBuilder(1024);
        Win32.Check(Win32.GetVolumeNameForVolumeMountPointW(mountPoint, volumeName, (uint)volumeName.Capacity),
            $"resolve the volume name for {mountPoint}");
        Win32.Check(Win32.GetDiskFreeSpaceW(mountPoint, out _, out var bytesPerSector, out _, out _),
            $"query the sector size for {mountPoint}");
        var devicePath = $@"\\.\{mountPoint[0]}:";
        var handle = Win32.CreateFileW(devicePath, Win32.GenericRead | Win32.GenericWrite, Win32.FileShareAll, 0,
            Win32.OpenExisting, 0, 0);
        if (handle.IsInvalid)
            throw Win32.Error($"open raw volume {devicePath}");
        try
        {
            if (!Win32.DeviceIoControl(handle, Win32.LockVolume, 0, 0, 0, 0, out _, 0))
            {
                var error = Marshal.GetLastWin32Error();
                var diagnostics = VolumeHandleDiagnostics.DescribeOpenHandles(mountPoint, handle.DangerousGetHandle());
                throw new Win32Exception(error, $"Cannot lock volume {mountPoint} (Win32 error {error}). {diagnostics}");
            }
            if (!Win32.DeviceIoControl(handle, Win32.DismountVolume, 0, 0, 0, 0, out _, 0))
            {
                var error = Marshal.GetLastWin32Error();
                var diagnostics = VolumeHandleDiagnostics.DescribeOpenHandles(mountPoint, handle.DangerousGetHandle());
                throw new Win32Exception(error, $"Cannot dismount volume {mountPoint} (Win32 error {error}). {diagnostics}");
            }
            return new RawVolume(handle, mountPoint, volumeName.ToString(), checked((int)bytesPerSector), locked: true,
                overlapped: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Opens raw read-only access to a mounted volume without locking or dismounting it.</summary>
    public static RawVolume OpenReadOnly(string mountPoint)
    {
        if (mountPoint.Length != 3 || mountPoint[1] != ':' || mountPoint[2] != '\\')
            throw new ArgumentException("volume must be a drive letter root such as G:\\", nameof(mountPoint));
        var volumeName = new StringBuilder(1024);
        Win32.Check(Win32.GetVolumeNameForVolumeMountPointW(mountPoint, volumeName, (uint)volumeName.Capacity),
            $"resolve the volume name for {mountPoint}");
        Win32.Check(Win32.GetDiskFreeSpaceW(mountPoint, out _, out var bytesPerSector, out _, out _),
            $"query the sector size for {mountPoint}");
        var devicePath = $@"\\.\{mountPoint[0]}:";
        var handle = Win32.CreateFileW(devicePath, Win32.GenericRead, Win32.FileShareAll, 0,
            Win32.OpenExisting, Win32.FileFlagOverlapped, 0);
        if (handle.IsInvalid)
            throw Win32.Error($"open raw volume {devicePath}");
        return new RawVolume(handle, mountPoint, volumeName.ToString(), checked((int)bytesPerSector), locked: false,
            overlapped: true);
    }

    internal SafeFileHandle OpenReadOnlyHandle()
    {
        var handle = Win32.CreateFileW(_devicePath, Win32.GenericRead, Win32.FileShareAll, 0,
            Win32.OpenExisting, Win32.FileFlagOverlapped, 0);
        if (handle.IsInvalid)
            throw Win32.Error($"open raw read handle {_devicePath}");
        return handle;
    }

    internal static void ReadAt(SafeFileHandle handle, long offset, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(handle, buffer[total..], offset + total);
            if (read <= 0)
                throw new EndOfStreamException($"unexpected end of raw volume at {offset + total}.");
            total += read;
        }
    }

    public void Read(long offset, Span<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;
        var alignedStart = offset - offset % _sectorSize;
        var alignedEnd = AlignUp(offset + buffer.Length, _sectorSize);
        if (alignedStart == offset && alignedEnd == offset + buffer.Length)
        {
            ReadAligned(offset, buffer);
            return;
        }
        var block = new byte[checked((int)(alignedEnd - alignedStart))];
        ReadAligned(alignedStart, block);
        block.AsSpan(checked((int)(offset - alignedStart)), buffer.Length).CopyTo(buffer);
    }

    public void Write(long offset, ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
            return;
        var alignedStart = offset - offset % _sectorSize;
        var alignedEnd = AlignUp(offset + buffer.Length, _sectorSize);
        if (alignedStart == offset && alignedEnd == offset + buffer.Length)
        {
            WriteAligned(offset, buffer);
            return;
        }
        var block = new byte[checked((int)(alignedEnd - alignedStart))];
        ReadAligned(alignedStart, block);
        buffer.CopyTo(block.AsSpan(checked((int)(offset - alignedStart))));
        WriteAligned(alignedStart, block);
    }

    public void Flush() => Win32.Check(Win32.FlushFileBuffers(_handle), $"flush volume {_mountPoint}");

    private void ReadAligned(long offset, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = RandomAccess.Read(_handle, buffer[total..], offset + total);
            if (read <= 0)
                throw new EndOfStreamException($"unexpected end of volume {_mountPoint} at {offset + total}.");
            total += read;
        }
    }

    private void WriteAligned(long offset, ReadOnlySpan<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            RandomAccess.Write(_handle, buffer[total..], offset + total);
            total += buffer.Length - total;
        }
    }

    private static long AlignUp(long value, int alignment) => (value + alignment - 1) / alignment * alignment;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (!_locked)
        {
            _handle.Dispose();
            return;
        }
        try
        {
            Win32.FlushFileBuffers(_handle);
            Win32.DeviceIoControl(_handle, Win32.UnlockVolume, 0, 0, 0, 0, out _, 0);
        }
        finally
        {
            _handle.Dispose();
            if (!Directory.Exists(_mountPoint))
                Win32.SetVolumeMountPointW(_mountPoint, _volumeGuid);
        }
    }
}
