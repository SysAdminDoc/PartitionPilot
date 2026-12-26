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

public static class RawDiskReads
{
    /// <summary>
    /// Fills <paramref name="block"/> one sector at a time after a whole-block read failed. Sectors that
    /// still can't be read are zeroed in the block and recorded, next to each other as one range.
    /// <paramref name="onNewRange"/> hears about the first sector of each new range.
    /// </summary>
    public static void ReadSectorsSkippingErrors(this IRawDisk source, Span<byte> block, long blockOffset,
        List<SkippedRange> skipped, Action<long, Exception>? onNewRange = null)
    {
        var sectorSize = source.SectorSize;
        for (var at = 0; at < block.Length; at += sectorSize)
        {
            var sector = block.Slice(at, Math.Min(sectorSize, block.Length - at));
            var sectorOffset = blockOffset + at;
            try
            {
                source.ReadAt(sectorOffset, sector);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                sector.Clear();
                if (skipped.Count > 0 && skipped[^1].End == sectorOffset)
                    skipped[^1] = skipped[^1] with { Length = skipped[^1].Length + sector.Length };
                else
                {
                    skipped.Add(new SkippedRange(sectorOffset, sector.Length));
                    onNewRange?.Invoke(sectorOffset, ex);
                }
            }
        }
    }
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        ref long lpInBuffer, uint nInBufferSize,
        [Out] byte[] lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, nint lpOverlapped);

    private const uint FSCTL_GET_VOLUME_BITMAP = 0x0009006F;
    private const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;
    private const int ERROR_MORE_DATA = 234;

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
    public static PhysicalDisk Open(int diskNumber, bool writable) =>
        OpenPath($@"\\.\PhysicalDrive{diskNumber}", writable, "RawDiskCannotOpen", "RawDiskNoLength", diskNumber);

    /// <summary>
    /// Opens the volume behind <paramref name="driveLetter"/> as a run of sectors. Reading needs no lock,
    /// so the volume stays mounted; writing would need it locked or dismounted first.
    /// </summary>
    public static PhysicalDisk OpenVolume(char driveLetter, bool writable)
    {
        var letter = char.ToUpperInvariant(driveLetter);
        if (letter is < 'A' or > 'Z')
            throw new ArgumentOutOfRangeException(nameof(driveLetter));

        var volume = OpenPath($@"\\.\{letter}:", writable, "RawVolumeCannotOpen", "RawVolumeNoLength", $"{letter}:");

        // A mounted NTFS volume refuses reads past the size its file system reports, and that stops one
        // sector short of the length the handle reports (NTFS keeps its backup boot sector there), so a
        // whole-volume read ended in a "Reached the end of the file" error. This lets the handle read up to
        // the partition's end. Only a read-only handle asks for it, so nothing can be written past the file system.
        if (!writable)
            DeviceIoControl(volume._handle, FSCTL_ALLOW_EXTENDED_DASD_IO, 0, 0, 0, 0, out _, 0);
        return volume;
    }

    /// <summary>
    /// Opens a VSS shadow copy (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN</c>) read-only, as the
    /// volume looked when the copy was taken. <paramref name="volumeBytes"/> stands in when the device won't
    /// report its length, and <paramref name="sectorSize"/> is the sector size of the disk under it.
    /// </summary>
    public static PhysicalDisk OpenShadowCopy(string deviceObject, long volumeBytes, int sectorSize)
    {
        SimulationGuard.ThrowIfActive();
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceObject);

        var path = deviceObject.TrimEnd('\\');
        var handle = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING,
            FILE_FLAG_NO_BUFFERING, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, CoreStrings.Format("RawVolumeCannotOpen", path, error));
        }

        var length = DeviceIoControl(handle, IOCTL_DISK_GET_LENGTH_INFO, 0, 0, out long reported, sizeof(long), out _, 0)
            && reported > 0
                ? reported
                : volumeBytes;
        return new PhysicalDisk(handle, length, DiskGeometry.NormalizeLogicalSectorSize(sectorSize));
    }

    /// <summary>
    /// The volume's cluster bitmap from <c>FSCTL_GET_VOLUME_BITMAP</c>, one bit per cluster with the lowest
    /// bit first, set where the cluster is in use. Only works on a volume handle (a drive letter or a shadow
    /// copy), never on a whole disk.
    /// </summary>
    public byte[] ReadVolumeBitmap(out long clusterCount)
    {
        const int header = 16; // StartingLcn, BitmapSize
        var output = new byte[header + 1024 * 1024];
        using var bitmap = new MemoryStream();
        long startingLcn = 0;
        clusterCount = 0;
        while (true)
        {
            var input = startingLcn;
            var ok = DeviceIoControl(_handle, FSCTL_GET_VOLUME_BITMAP, ref input, sizeof(long),
                output, (uint)output.Length, out var returned, 0);
            var error = ok ? 0 : Marshal.GetLastWin32Error();
            if (!ok && error != ERROR_MORE_DATA)
                throw new Win32Exception(error);
            if (returned < header)
                throw new IOException(CoreStrings.Format("RawDiskNoData", startingLcn));

            var returnedStart = BitConverter.ToInt64(output, 0);
            if (startingLcn == 0)
                clusterCount = BitConverter.ToInt64(output, 8) + returnedStart;
            if (returnedStart != startingLcn)
                throw new IOException(CoreStrings.Format("RawDiskNoData", startingLcn));

            var bytes = (int)returned - header;
            bitmap.Write(output, header, bytes);
            if (ok)
                return bitmap.ToArray();

            startingLcn += bytes * 8L;
        }
    }

    private static PhysicalDisk OpenPath(string path, bool writable, string cannotOpenKey, string noLengthKey, object name)
    {
        SimulationGuard.ThrowIfActive();

        var access = writable ? GENERIC_READ | GENERIC_WRITE : GENERIC_READ;
        var flags = writable ? FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH : FILE_FLAG_NO_BUFFERING;
        var handle = CreateFileW(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, flags, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, CoreStrings.Format(cannotOpenKey, name, error));
        }

        if (!DeviceIoControl(handle, IOCTL_DISK_GET_LENGTH_INFO, 0, 0, out long length, sizeof(long), out _, 0)
            || length <= 0)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error, CoreStrings.Format(noLengthKey, name, error));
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
