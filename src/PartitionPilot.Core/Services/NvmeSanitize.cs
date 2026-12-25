using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PartitionPilot;

/// <summary>
/// The input of <c>IOCTL_STORAGE_REINITIALIZE_MEDIA</c> (ntddstor.h). Version and Size both hold the
/// structure's size, and the sanitize method sits in the low 4 bits of the option field.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct StorageReinitializeMedia
{
    public uint Version;
    public uint Size;
    public uint TimeoutInSeconds;

    /// <summary>Bits 0-3 SanitizeMethod, bit 4 DisallowUnrestrictedSanitizeExit, the rest reserved.</summary>
    public uint SanitizeOption;

    // STORAGE_SANITIZE_METHOD
    private const uint StorageSanitizeMethodBlockErase = 1;
    private const uint StorageSanitizeMethodCryptoErase = 2;

    public static StorageReinitializeMedia For(SecureEraseService.SanitizeMethod method, uint timeoutInSeconds)
    {
        var size = (uint)Marshal.SizeOf<StorageReinitializeMedia>();
        return new StorageReinitializeMedia
        {
            Version = size,
            Size = size,
            TimeoutInSeconds = timeoutInSeconds,
            SanitizeOption = method == SecureEraseService.SanitizeMethod.CryptoErase
                ? StorageSanitizeMethodCryptoErase
                : StorageSanitizeMethodBlockErase
        };
    }
}

/// <summary>The state field of the NVMe Sanitize Status log page (81h).</summary>
public enum SanitizeState
{
    NeverSanitized,
    Completed,
    InProgress,
    Failed,
    Unknown
}

/// <summary>The parts of the NVMe Sanitize Status log page (81h) the app reports.</summary>
public readonly record struct SanitizeStatus(
    SanitizeState State,
    double? PercentComplete,
    bool GlobalDataErased,
    uint? BlockEraseSeconds,
    uint? CryptoEraseSeconds)
{
    public const int LogPageId = 0x81;
    public const int LogLength = 512;

    /// <summary>
    /// Bytes 1:0 are the progress (a fraction of 65536 while a sanitize runs), bytes 3:2 the status with
    /// the state in bits 2:0 and Global Data Erased in bit 8. The estimated times for block erase and
    /// crypto erase are at bytes 15:12 and 19:16, in seconds, with FFFFFFFFh meaning no estimate.
    /// </summary>
    public static SanitizeStatus Parse(ReadOnlySpan<byte> log)
    {
        if (log.Length < 20)
            throw new ArgumentException("The sanitize status log is shorter than 20 bytes.", nameof(log));

        var progress = BinaryPrimitives.ReadUInt16LittleEndian(log);
        var status = BinaryPrimitives.ReadUInt16LittleEndian(log[2..]);
        var state = (status & 0x7) switch
        {
            0 => SanitizeState.NeverSanitized,
            // 4: completed, with the blocks deallocated although No-Deallocate was asked for.
            1 or 4 => SanitizeState.Completed,
            2 => SanitizeState.InProgress,
            3 => SanitizeState.Failed,
            _ => SanitizeState.Unknown
        };

        return new SanitizeStatus(
            state,
            state == SanitizeState.InProgress ? progress * 100.0 / 65536 : null,
            (status & 0x100) != 0,
            Estimate(BinaryPrimitives.ReadUInt32LittleEndian(log[12..])),
            Estimate(BinaryPrimitives.ReadUInt32LittleEndian(log[16..])));
    }

    private static uint? Estimate(uint seconds) => seconds == uint.MaxValue ? null : seconds;
}

/// <summary>What the drive reported after the sanitize request. A null status means it couldn't be read.</summary>
public sealed class SanitizeResult
{
    public required SecureEraseService.SanitizeMethod Method { get; init; }
    public SanitizeStatus? Status { get; init; }

    /// <summary>True only when the drive's own status log says the most recent sanitize completed.</summary>
    public bool Completed => Status?.State == SanitizeState.Completed;

    public string Summary(int diskNumber) => Status switch
    {
        null => CoreStrings.Format("SanitizeResultNoStatus", diskNumber),
        { State: SanitizeState.Completed } => CoreStrings.Format("SanitizeResultCompleted", diskNumber),
        { State: SanitizeState.InProgress } status =>
            CoreStrings.Format("SanitizeResultInProgress", diskNumber, Math.Floor(status.PercentComplete ?? 0)),
        { State: SanitizeState.Failed } => CoreStrings.Format("SanitizeResultFailed", diskNumber),
        _ => CoreStrings.Format("SanitizeResultNotConfirmed", diskNumber)
    };
}

/// <summary>The drive end of a sanitize, so the sequence around it can be tested without a drive.</summary>
public interface INvmeSanitizeDevice : IDisposable
{
    /// <summary>The drive's sanitize status log, or null when the driver doesn't return it.</summary>
    SanitizeStatus? ReadStatus();

    /// <summary>Sends <c>IOCTL_STORAGE_REINITIALIZE_MEDIA</c>; throws when Windows refuses it.</summary>
    void Sanitize(StorageReinitializeMedia request);

    /// <summary>Asks Windows to read the (now empty) disk's layout again.</summary>
    void RefreshLayout();
}

internal sealed class NvmeSanitizeDevice : INvmeSanitizeDevice
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_REINITIALIZE_MEDIA = 0x002D1500;
    private const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;

    private readonly SafeFileHandle _handle;
    private readonly int _diskNumber;
    private readonly IActivityLog? _log;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        nint lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        ref StorageReinitializeMedia lpInBuffer, uint nInBufferSize,
        nint lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, nint lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        nint lpInBuffer, uint nInBufferSize,
        nint lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, nint lpOverlapped);

    private NvmeSanitizeDevice(SafeFileHandle handle, int diskNumber, IActivityLog? log)
    {
        _handle = handle;
        _diskNumber = diskNumber;
        _log = log;
    }

    public static NvmeSanitizeDevice Open(int diskNumber, IActivityLog? log)
    {
        SimulationGuard.ThrowIfActive();
        var devicePath = $@"\\.\PhysicalDrive{diskNumber}";
        var handle = CreateFileW(devicePath, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new InvalidOperationException(CoreStrings.Format("SanitizeCannotOpen", devicePath, error));
        }

        return new NvmeSanitizeDevice(handle, diskNumber, log);
    }

    public SanitizeStatus? ReadStatus()
    {
        var page = NvmeHealthService.ReadLogPage(
            _handle, SanitizeStatus.LogPageId, SanitizeStatus.LogLength, _diskNumber, "sanitize status", _log);
        return page is null ? null : SanitizeStatus.Parse(page);
    }

    public void Sanitize(StorageReinitializeMedia request)
    {
        if (!DeviceIoControl(_handle, IOCTL_STORAGE_REINITIALIZE_MEDIA,
                ref request, request.Size, 0, 0, out _, 0))
            throw new InvalidOperationException(CoreStrings.Format("SanitizeFailed", Marshal.GetLastWin32Error()));
    }

    public void RefreshLayout()
    {
        if (!DeviceIoControl(_handle, IOCTL_DISK_UPDATE_PROPERTIES, 0, 0, 0, 0, out _, 0))
            _log?.Log($"Disk {_diskNumber}: Windows didn't reread the layout (Win32 error {Marshal.GetLastWin32Error()}); a rescan will show the empty disk.");
    }

    public void Dispose() => _handle.Dispose();
}
