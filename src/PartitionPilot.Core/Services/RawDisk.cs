using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PartitionPilot;

/// <summary>
/// A disk addressed by byte offset. Every read and write names its own offset, so a call that fails
/// can't leave the next one pointing somewhere else.
/// </summary>
public interface IRawDisk : IDisposable
{
    long Length { get; }

    /// <summary>The logical sector size: the smallest read or write the disk accepts unbuffered.</summary>
    int SectorSize { get; }

    /// <summary>Writes the whole span at <paramref name="offset"/>, or throws.</summary>
    void WriteAt(long offset, ReadOnlySpan<byte> data);

    /// <summary>Fills the whole span from <paramref name="offset"/>, or throws.</summary>
    void ReadAt(long offset, Span<byte> buffer);
}

/// <summary>
/// A pinned block whose address is a multiple of 4096. Unbuffered disk I/O wants the buffer aligned
/// to the sector size, and an ordinary array promises no such thing.
/// </summary>
public sealed class AlignedBuffer
{
    private const int Alignment = 4096;

    private readonly byte[] _array;
    private readonly int _start;

    public AlignedBuffer(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        _array = GC.AllocateArray<byte>(length + Alignment, pinned: true);
        var address = Marshal.UnsafeAddrOfPinnedArrayElement(_array, 0).ToInt64();
        _start = (int)((Alignment - address % Alignment) % Alignment);
        Length = length;
    }

    public int Length { get; }

    public Span<byte> Span => _array.AsSpan(_start, Length);
}

/// <summary><c>\\.\PhysicalDriveN</c>, opened unbuffered.</summary>
public sealed class PhysicalDisk : IRawDisk
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
    private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
    private const uint IOCTL_DISK_GET_DRIVE_GEOMETRY = 0x00070000;
    private const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        nint lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle hFile, ref byte lpBuffer, int nNumberOfBytesToRead,
        out int lpNumberOfBytesRead, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle hFile, ref byte lpBuffer, int nNumberOfBytesToWrite,
        out int lpNumberOfBytesWritten, ref NativeOverlapped lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        nint lpInBuffer, uint nInBufferSize,
        out long lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        nint lpInBuffer, uint nInBufferSize,
        nint lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        nint lpInBuffer, uint nInBufferSize,
        [Out] byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, nint lpOverlapped);

    private readonly SafeFileHandle _handle;

    private PhysicalDisk(SafeFileHandle handle, long length, int sectorSize)
    {
        _handle = handle;
        Length = length;
        SectorSize = sectorSize;
    }

    public long Length { get; }

    public int SectorSize { get; }

    /// <summary>
    /// Opens the disk. Without <paramref name="writable"/> the handle has read access only, so nothing
    /// done through it can change the disk.
    /// </summary>
    public static PhysicalDisk Open(int diskNumber, bool writable)
    {
        SimulationGuard.ThrowIfActive();

        var access = writable ? GENERIC_READ | GENERIC_WRITE : GENERIC_READ;
        var flags = writable ? FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH : FILE_FLAG_NO_BUFFERING;
        var handle = CreateFileW($@"\\.\PhysicalDrive{diskNumber}", access, FILE_SHARE_READ | FILE_SHARE_WRITE,
            0, OPEN_EXISTING, flags, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, CoreStrings.Format("RawDiskCannotOpen", diskNumber, error));
        }

        if (!DeviceIoControl(handle, IOCTL_DISK_GET_LENGTH_INFO, 0, 0, out long length, sizeof(long), out _, 0)
            || length <= 0)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, CoreStrings.Format("RawDiskNoLength", diskNumber, error));
        }

        // DISK_GEOMETRY: Cylinders (8 bytes), MediaType, TracksPerCylinder, SectorsPerTrack, BytesPerSector.
        var geometry = new byte[24];
        var sectorSize = DeviceIoControl(handle, IOCTL_DISK_GET_DRIVE_GEOMETRY, 0, 0, geometry, (uint)geometry.Length, out _, 0)
            ? BitConverter.ToInt32(geometry, 20)
            : 0;

        return new PhysicalDisk(handle, length, DiskGeometry.NormalizeLogicalSectorSize(sectorSize));
    }

    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            var position = At(offset);
            if (!WriteFile(_handle, ref MemoryMarshal.GetReference(data), data.Length, out var written, ref position))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (written <= 0)
                throw new IOException(CoreStrings.Format("RawDiskNoData", offset));

            offset += written;
            data = data[written..];
        }
    }

    public void ReadAt(long offset, Span<byte> buffer)
    {
        while (!buffer.IsEmpty)
        {
            var position = At(offset);
            if (!ReadFile(_handle, ref MemoryMarshal.GetReference(buffer), buffer.Length, out var read, ref position))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if (read <= 0)
                throw new IOException(CoreStrings.Format("RawDiskNoData", offset));

            offset += read;
            buffer = buffer[read..];
        }
    }

    /// <summary>Asks Windows to read the partition table again after the disk's contents changed.</summary>
    public void RefreshLayout() =>
        DeviceIoControl(_handle, IOCTL_DISK_UPDATE_PROPERTIES, 0, 0, 0, 0, out _, 0);

    public void Dispose() => _handle.Dispose();

    private static NativeOverlapped At(long offset) => new()
    {
        OffsetLow = unchecked((int)(offset & 0xFFFFFFFF)),
        OffsetHigh = (int)(offset >> 32)
    };
}
