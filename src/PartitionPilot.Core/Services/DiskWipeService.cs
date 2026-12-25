using System.Diagnostics;
using System.Security.Cryptography;

namespace PartitionPilot;

public enum DiskWipePhase
{
    Writing,
    ReadingBack
}

public sealed class DiskWipeProgress
{
    public DiskWipePhase Phase { get; init; }
    public int Pass { get; init; }
    public int Passes { get; init; }
    public long BytesDone { get; init; }
    public long TotalBytes { get; init; }
    public double BytesPerSecond { get; init; }

    public double PercentComplete => TotalBytes > 0 ? BytesDone * 100.0 / TotalBytes : 0;
}

/// <summary>What a full read of a disk found.</summary>
public sealed class DiskReadBackResult
{
    public long TotalBytes { get; init; }
    public long BytesRead { get; set; }
    public long NonZeroBytes { get; set; }
    public long? FirstNonZeroOffset { get; set; }
    public long? ReadFailedOffset { get; set; }
    public string? ReadError { get; set; }
    public TimeSpan Duration { get; set; }

    public bool AllZero => ReadFailedOffset is null && NonZeroBytes == 0 && BytesRead == TotalBytes;

    public string Summary(int diskNumber)
    {
        if (ReadFailedOffset is { } failedAt)
            return CoreStrings.Format("ReadBackSummaryReadFailed", diskNumber, failedAt, ReadError);

        return NonZeroBytes == 0
            ? CoreStrings.Format("ReadBackSummaryZero", diskNumber, SizeUtil.Format(BytesRead))
            : CoreStrings.Format("ReadBackSummaryNonZero", diskNumber, SizeUtil.Format(BytesRead),
                NonZeroBytes, FirstNonZeroOffset);
    }
}

public sealed class DiskWipeResult
{
    public long TotalBytes { get; init; }
    public int Passes { get; init; }
    public int PassesCompleted { get; set; }
    public long BytesWritten { get; set; }
    public TimeSpan WriteDuration { get; set; }
    public DiskReadBackResult? ReadBack { get; set; }

    /// <summary>
    /// True only when every pass covered the whole disk and the read-back found nothing but zeros.
    /// Anything less is reported as not wiped.
    /// </summary>
    public bool Wiped =>
        PassesCompleted == Passes && BytesWritten == TotalBytes && ReadBack is { AllZero: true };

    public string Summary(int diskNumber)
    {
        var written = SizeUtil.Format(BytesWritten);
        if (ReadBack is null)
            return CoreStrings.Format("WipeSummaryNoReadBack", diskNumber, written);
        if (ReadBack.ReadFailedOffset is { } failedAt)
            return CoreStrings.Format("WipeSummaryReadFailed", diskNumber, written, failedAt, ReadBack.ReadError);

        var readBack = SizeUtil.Format(ReadBack.BytesRead);
        return Wiped
            ? CoreStrings.Format("WipeSummaryVerified", diskNumber, written, readBack)
            : CoreStrings.Format("WipeSummaryNonZero", diskNumber, written, readBack,
                ReadBack.NonZeroBytes, ReadBack.FirstNonZeroOffset);
    }
}

/// <summary>A write that failed partway through a wipe, with the pass and the offset it failed at.</summary>
public sealed class DiskWipeException : IOException
{
    public DiskWipeException(int pass, long offset, string message, Exception inner)
        : base(message, inner)
    {
        Pass = pass;
        Offset = offset;
    }

    public int Pass { get; }
    public long Offset { get; }
}

/// <summary>
/// Overwrites a disk sector by sector and reads it back.
/// <para>
/// Clearing a disk through the Storage provider only removes the partition table and zeroes the first
/// and last megabyte, so the files stay where they were. A wipe has to write every sector itself, and it
/// can only call the disk wiped after reading it back.
/// </para>
/// </summary>
public static class DiskWipeService
{
    public const int BlockSize = 1024 * 1024;
    public const int MaxPasses = 7;

    /// <summary>
    /// Refuses the disk Windows is running from. Its volumes can't be locked, so a wipe would fail
    /// partway through and leave a PC that no longer starts.
    /// </summary>
    public static async Task ValidateTargetAsync(DiskInfo disk, IWmiDiskService wmiService)
    {
        var partitions = await wmiService.GetPartitionsAsync(disk.Number);
        if (partitions.Any(partition => partition.IsBoot || partition.IsSystem))
            throw new InvalidOperationException(CoreStrings.Format("WipeDiskRunsWindows", disk.Number));
    }

    /// <summary>
    /// Removes the partitions without overwriting anything. On its own this is the quick clear; before a
    /// wipe it takes the volumes away, because Windows refuses raw writes into a mounted volume, and an
    /// EFI or recovery partition is mounted even without a drive letter.
    /// <para>
    /// Each lettered volume is locked and dismounted first, which fails with the volume's letter when a
    /// program still has files open on it. The locks are let go before the partitions are deleted, so
    /// Windows can take the volumes down itself.
    /// </para>
    /// </summary>
    public static async Task ClearPartitionTableAsync(
        DiskInfo disk, IWmiDiskService wmiService, IProcessRunner runner, IActivityLog log,
        CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        foreach (var partition in await wmiService.GetPartitionsAsync(disk.Number))
        {
            if (partition.DriveLetter is { } letter)
                VolumeLockService.RequireLock(letter, log, dismount: true).Dispose();
        }

        if (string.Equals(disk.PartitionStyle, "RAW", StringComparison.OrdinalIgnoreCase))
        {
            log.Log($"Disk {disk.Number} has no partition table to clear.");
            return;
        }

        await runner.RunPowerShellAsync(
            $"Clear-Disk -Number {disk.Number} -RemoveData -RemoveOEM -Confirm:$false", log, ct);
        log.Log($"Disk {disk.Number}: partition table cleared.");
    }

    /// <summary>Clears the partition table, overwrites every sector <paramref name="passes"/> times and reads the disk back.</summary>
    public static async Task<DiskWipeResult> WipeDiskAsync(
        DiskInfo disk, int passes, IWmiDiskService wmiService, IProcessRunner runner, IActivityLog log,
        IProgress<DiskWipeProgress>? progress = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(passes, MaxPasses);
        using var awake = KeepAwakeScope.Begin($"wiping Disk {disk.Number}", log);
        await ClearPartitionTableAsync(disk, wmiService, runner, log, ct);

        return await Task.Run(() =>
        {
            using var device = PhysicalDisk.Open(disk.Number, writable: true);
            var result = Wipe(device, passes, log, progress, ct);
            device.RefreshLayout();
            return result;
        }, ct);
    }

    /// <summary>Reads the whole disk through a read-only handle and counts the bytes that are not zero.</summary>
    public static Task<DiskReadBackResult> ReadBackDiskAsync(
        int diskNumber, IActivityLog log,
        IProgress<DiskWipeProgress>? progress = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        return Task.Run(() =>
        {
            using var device = PhysicalDisk.Open(diskNumber, writable: false);
            return ReadBack(device, log, progress, ct);
        }, ct);
    }

    /// <summary>
    /// Writes the disk from the first byte to the last, <paramref name="passes"/> times, then reads it
    /// back. Every pass but the last writes random data; the last writes zeros, which is what the
    /// read-back checks for.
    /// </summary>
    public static DiskWipeResult Wipe(
        IRawDisk disk, int passes, IActivityLog log,
        IProgress<DiskWipeProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentOutOfRangeException.ThrowIfLessThan(passes, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(passes, MaxPasses);

        var total = disk.Length;
        var block = new AlignedBuffer(BlockSize);
        var result = new DiskWipeResult { TotalBytes = total, Passes = passes };
        var clock = Stopwatch.StartNew();

        for (var pass = 1; pass <= passes; pass++)
        {
            var random = pass < passes;
            if (!random)
                block.Span.Clear();

            log.Log($"Wipe pass {pass} of {passes}: writing {(random ? "random data" : "zeros")} to {SizeUtil.Format(total)}...");
            var meter = new ProgressMeter(progress, DiskWipePhase.Writing, pass, passes, total);

            long offset = 0;
            while (offset < total)
            {
                ct.ThrowIfCancellationRequested();

                var data = block.Span[..(int)Math.Min(BlockSize, total - offset)];
                if (random)
                    RandomNumberGenerator.Fill(data);

                try
                {
                    disk.WriteAt(offset, data);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.Log($"Wipe pass {pass} of {passes}: write failed at offset {offset}: {ex.Message}");
                    throw new DiskWipeException(pass, offset,
                        CoreStrings.Format("WipeWriteFailed", pass, passes, offset, ex.Message), ex);
                }

                offset += data.Length;
                meter.Report(offset);
            }

            meter.Finish(offset);
            result.PassesCompleted = pass;
            result.BytesWritten = offset;
        }

        result.WriteDuration = clock.Elapsed;
        log.Log($"Wipe: {passes} pass(es) written in {result.WriteDuration:hh\\:mm\\:ss}. Reading the disk back...");

        result.ReadBack = ReadBack(disk, log, progress, ct);
        return result;
    }

    /// <summary>Reads the disk from the first byte to the last and counts the bytes that are not zero.</summary>
    public static DiskReadBackResult ReadBack(
        IRawDisk disk, IActivityLog log,
        IProgress<DiskWipeProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(log);

        var total = disk.Length;
        var block = new AlignedBuffer(BlockSize);
        var result = new DiskReadBackResult { TotalBytes = total };
        var clock = Stopwatch.StartNew();
        var meter = new ProgressMeter(progress, DiskWipePhase.ReadingBack, 1, 1, total);

        long offset = 0;
        while (offset < total)
        {
            ct.ThrowIfCancellationRequested();

            var data = block.Span[..(int)Math.Min(BlockSize, total - offset)];
            try
            {
                disk.ReadAt(offset, data);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.ReadFailedOffset = offset;
                result.ReadError = ex.Message;
                log.Log($"Read-back stopped at offset {offset}: {ex.Message}");
                break;
            }

            var firstNonZero = data.IndexOfAnyExcept((byte)0);
            if (firstNonZero >= 0)
            {
                result.FirstNonZeroOffset ??= offset + firstNonZero;
                result.NonZeroBytes += data.Length - ((ReadOnlySpan<byte>)data).Count((byte)0);
            }

            offset += data.Length;
            result.BytesRead = offset;
            meter.Report(offset);
        }

        meter.Finish(offset);
        result.Duration = clock.Elapsed;
        log.Log(result.AllZero
            ? $"Read-back: {SizeUtil.Format(result.BytesRead)} read, every byte is zero."
            : result.ReadFailedOffset is null
                ? $"Read-back: {result.NonZeroBytes} non-zero byte(s), the first at offset {result.FirstNonZeroOffset}."
                : $"Read-back: incomplete, {SizeUtil.Format(result.BytesRead)} of {SizeUtil.Format(total)} read.");
        return result;
    }

    private sealed class ProgressMeter(
        IProgress<DiskWipeProgress>? progress, DiskWipePhase phase, int pass, int passes, long total)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TimeSpan _lastReport = TimeSpan.Zero;

        public void Report(long done)
        {
            if (progress is null || _clock.Elapsed - _lastReport < TimeSpan.FromSeconds(1))
                return;

            _lastReport = _clock.Elapsed;
            Send(done);
        }

        public void Finish(long done)
        {
            if (progress is not null)
                Send(done);
        }

        private void Send(long done)
        {
            var seconds = _clock.Elapsed.TotalSeconds;
            progress!.Report(new DiskWipeProgress
            {
                Phase = phase,
                Pass = pass,
                Passes = passes,
                BytesDone = done,
                TotalBytes = total,
                BytesPerSecond = seconds > 0 ? done / seconds : 0
            });
        }
    }
}
