using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PartitionPilot;

public class SectorCloneProgress
{
    public long BytesCopied { get; set; }
    public long TotalBytes { get; set; }
    public double PercentComplete => TotalBytes > 0 ? (double)BytesCopied / TotalBytes * 100 : 0;
    public double BytesPerSecond { get; set; }
    public TimeSpan Elapsed { get; set; }
    public TimeSpan EstimatedRemaining { get; set; }
    public string Phase { get; set; } = "Copying";

    public string RateText => BytesPerSecond > 0 ? $"{SizeUtil.Format((long)BytesPerSecond)}/s" : "";
    public string ProgressText => $"{Phase}: {SizeUtil.Format(BytesCopied)} / {SizeUtil.Format(TotalBytes)} ({PercentComplete:F1}%)";
}

public class SectorCloneResult
{
    public long BytesCopied { get; set; }
    public long TotalBytes { get; set; }
    public TimeSpan CopyDuration { get; set; }
    /// <summary>Source ranges that couldn't be read even one sector at a time. They are zeros on the copy.</summary>
    public List<SkippedRange> SkippedRanges { get; set; } = new();
    public bool VerificationPassed { get; set; }
    public int VerificationMismatches { get; set; }
    public TimeSpan VerifyDuration { get; set; }
    public GptRepairResult? GptRepair { get; set; }

    public bool HasBadSectors => SkippedRanges.Count > 0;

    public long SkippedBytes => SkippedRanges.Sum(range => range.Length);

    public string FormatReport()
    {
        var lines = new List<string>
        {
            $"Clone: {SizeUtil.Format(BytesCopied)} of {SizeUtil.Format(TotalBytes)} in {CopyDuration:hh\\:mm\\:ss}"
        };

        if (HasBadSectors)
        {
            lines.Add($"Unreadable: {SizeUtil.Format(SkippedBytes)} in {SkippedRanges.Count} range(s), zeros on the copy and left out of verification:");
            const int shown = 20;
            foreach (var range in SkippedRanges.Take(shown))
                lines.Add($"  offset {range.Offset}, {range.Length} bytes");
            if (SkippedRanges.Count > shown)
                lines.Add($"  ...and {SkippedRanges.Count - shown} more (see the log)");
        }

        if (VerifyDuration > TimeSpan.Zero)
        {
            lines.Add(VerificationPassed
                ? $"Verification: PASSED in {VerifyDuration:hh\\:mm\\:ss}"
                : $"Verification: FAILED — {VerificationMismatches} mismatched block(s) in {VerifyDuration:hh\\:mm\\:ss}");
        }

        if (GptRepair is not null)
            lines.Add($"GPT: {GptRepair.Detail}");

        return string.Join("\n", lines);
    }
}

/// <summary>A byte range of the source disk that could not be read.</summary>
public readonly record struct SkippedRange(long Offset, long Length)
{
    public long End => Offset + Length;
}

public static class SectorCloneService
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;
    private const int BUFFER_SIZE = 1024 * 1024;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    public static void ValidateClone(DiskInfo source, DiskInfo destination)
    {
        if (source.Number == destination.Number)
            throw new InvalidOperationException(CoreStrings.Get("CloneSameDisk"));

        if (destination.Size < source.Size)
            throw new InvalidOperationException(
                CoreStrings.Format("CloneDestinationTooSmall", SizeUtil.Format(destination.Size), SizeUtil.Format(source.Size)));

        if (source.IsPooled)
            throw new InvalidOperationException(CoreStrings.Get("CloneFromPooled"));

        if (destination.IsPooled)
            throw new InvalidOperationException(CoreStrings.Get("CloneToPooled"));
    }

    /// <summary>
    /// <see cref="ValidateClone"/>, plus the check that the source can be read at rest. A disk that holds
    /// the running Windows or a page file can't be locked and keeps changing under the copy, so the clone
    /// would be inconsistent and its verification pass would report mismatches.
    /// </summary>
    public static async Task ValidateCloneAsync(DiskInfo source, DiskInfo destination, IWmiDiskService wmiService)
    {
        ValidateClone(source, destination);

        var partitions = await wmiService.GetPartitionsAsync(source.Number);
        if (partitions.Any(partition => partition.IsBoot || partition.IsSystem))
            throw new InvalidOperationException(CoreStrings.Format("CloneSourceRunsWindows", source.Number));

        var pageFileLetters = await wmiService.GetPagefileLocationsAsync();
        foreach (var partition in partitions)
        {
            if (partition.DriveLetter is { } letter && pageFileLetters.Contains(char.ToUpperInvariant(letter)))
                throw new InvalidOperationException(
                    CoreStrings.Format("CloneSourceHasPageFile", source.Number, char.ToUpperInvariant(letter)));
        }
    }

    public static async Task<SectorCloneResult> CloneAsync(int sourceDiskNumber, int destDiskNumber, long sourceSize,
        long destinationSize, int logicalSectorSize,
        IActivityLog log, IProgress<SectorCloneProgress>? progress = null, CancellationToken ct = default,
        bool rescue = false, bool verify = true)
    {
        SimulationGuard.ThrowIfActive();
        var result = new SectorCloneResult { TotalBytes = sourceSize };

        log.Log($"Starting sector clone: Disk {sourceDiskNumber} -> Disk {destDiskNumber} ({SizeUtil.Format(sourceSize)}){(rescue ? " [rescue mode]" : "")}");

        var copied = await Task.Run(() =>
        {
            using var source = OpenOrThrow(sourceDiskNumber, writable: false, "CloneCannotOpenSource");
            using var destination = OpenOrThrow(destDiskNumber, writable: true, "CloneCannotOpenDestination");
            return CloneDevices(source, destination, sourceSize, log, progress, ct, rescue, verify);
        }, ct);

        result.BytesCopied = copied.BytesCopied;
        result.CopyDuration = copied.CopyDuration;
        result.SkippedRanges = copied.SkippedRanges;
        result.VerificationPassed = copied.VerificationPassed;
        result.VerificationMismatches = copied.VerificationMismatches;
        result.VerifyDuration = copied.VerifyDuration;

        // After verification, never before: the repair rewrites LBA 1, which a byte-for-byte
        // comparison against the smaller source would then report as a mismatch.
        result.GptRepair = await RepairDestinationGptAsync(
            destDiskNumber, sourceSize, destinationSize, logicalSectorSize, log, ct);

        return result;
    }

    /// <summary>
    /// Moves the cloned backup GPT to the end of the destination. A raw clone leaves it where the
    /// source disk ended, so on a larger destination Windows reports the disk as needing repair and
    /// the trailing space is unusable.
    /// </summary>
    private static async Task<GptRepairResult?> RepairDestinationGptAsync(
        int destDiskNumber, long sourceSize, long destinationSize, int logicalSectorSize,
        IActivityLog log, CancellationToken ct)
    {
        if (destinationSize <= 0)
            return null;

        var sectorSize = DiskGeometry.NormalizeLogicalSectorSize(logicalSectorSize);

        try
        {
            return await Task.Run(() =>
            {
                var destPath = $"\\\\.\\PhysicalDrive{destDiskNumber}";
                using var handle = CreateFileW(destPath, GENERIC_READ | GENERIC_WRITE,
                    FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING,
                    FILE_FLAG_WRITE_THROUGH, IntPtr.Zero);
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(),
                        CoreStrings.Format("CloneCannotReopenForGpt", destDiskNumber));

                using var stream = new FileStream(handle, FileAccess.ReadWrite, sectorSize);
                return GptRepairService.RelocateBackupHeader(
                    stream, sectorSize, destinationSize / sectorSize, sourceSize / sectorSize, log);
            }, ct);
        }
        catch (Exception ex)
        {
            log.Log($"GPT repair failed on disk {destDiskNumber}: {ex.Message}. " +
                    "Run 'diskpart' and inspect the destination before relying on its partition table.");
            return new GptRepairResult(GptRepairOutcome.PrimaryHeaderInvalid,
                $"Backup GPT could not be relocated: {ex.Message}");
        }
    }

    public static async Task<VerifyResult> VerifyAsync(int sourceDiskNumber, int destDiskNumber, long totalBytes,
        IActivityLog log, IProgress<SectorCloneProgress>? progress = null, CancellationToken ct = default,
        IReadOnlyList<SkippedRange>? skipped = null)
    {
        SimulationGuard.ThrowIfActive();
        return await Task.Run(() =>
        {
            using var source = OpenOrThrow(sourceDiskNumber, writable: false, "CloneCannotOpenSourceForVerify");
            using var destination = OpenOrThrow(destDiskNumber, writable: false, "CloneCannotOpenDestinationForVerify");
            return VerifyLoop(source, destination, totalBytes, skipped ?? [], progress, ct);
        }, ct);
    }

    private static PhysicalDisk OpenOrThrow(int diskNumber, bool writable, string messageKey)
    {
        try
        {
            return PhysicalDisk.Open(diskNumber, writable);
        }
        catch (Win32Exception ex)
        {
            throw new Win32Exception(ex.NativeErrorCode, CoreStrings.Format(messageKey, diskNumber));
        }
    }

    /// <summary>
    /// Copies <paramref name="totalBytes"/> from one disk to the other and, when asked, compares them.
    /// Every read and write names its offset, so a failed read can't shift the rest of the copy.
    /// </summary>
    internal static SectorCloneResult CloneDevices(IRawDisk source, IRawDisk destination, long totalBytes,
        IActivityLog log, IProgress<SectorCloneProgress>? progress, CancellationToken ct, bool rescue, bool verify)
    {
        var result = new SectorCloneResult { TotalBytes = totalBytes };

        EraseTargetSignatures(destination, log);

        var copy = CopyLoop(source, destination, totalBytes, log, progress, ct, rescue);
        result.BytesCopied = copy.BytesCopied;
        result.CopyDuration = copy.CopyDuration;
        result.SkippedRanges = copy.Skipped;

        if (result.HasBadSectors)
            log.Log($"Sector clone completed with {SizeUtil.Format(result.SkippedBytes)} unreadable in {result.SkippedRanges.Count} range(s), zeroed on the copy");
        log.Log($"Sector clone complete: {SizeUtil.Format(result.BytesCopied)} copied");

        if (verify)
        {
            log.Log("Starting post-clone verification...");
            var verified = VerifyLoop(source, destination, totalBytes, result.SkippedRanges, progress, ct);
            result.VerificationPassed = verified.Passed;
            result.VerificationMismatches = verified.Mismatches;
            result.VerifyDuration = verified.Duration;

            log.Log(verified.Passed
                ? $"Verification passed: {SizeUtil.Format(totalBytes)} verified in {verified.Duration:hh\\:mm\\:ss}"
                : $"Verification FAILED: {verified.Mismatches} mismatched block(s) detected");
        }

        return result;
    }

    private static void EraseTargetSignatures(IRawDisk destination, IActivityLog log)
    {
        const int eraseSize = 65536;
        try
        {
            destination.WriteAt(0, new AlignedBuffer(eraseSize).Span);
            log.Log("Erased first 64KB of destination to clear existing filesystem signatures");
        }
        catch (Exception ex)
        {
            log.Log($"Warning: could not erase destination signatures (clone will overwrite anyway): {ex.Message}");
        }
    }

    private static (long BytesCopied, TimeSpan CopyDuration, List<SkippedRange> Skipped) CopyLoop(
        IRawDisk source, IRawDisk destination, long totalBytes,
        IActivityLog log, IProgress<SectorCloneProgress>? progress, CancellationToken ct, bool rescue)
    {
        var buffer = new AlignedBuffer(BUFFER_SIZE);
        var skipped = new List<SkippedRange>();
        long offset = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lastReport = sw.Elapsed;

        while (offset < totalBytes)
        {
            ct.ThrowIfCancellationRequested();

            var block = buffer.Span[..(int)Math.Min(BUFFER_SIZE, totalBytes - offset)];
            try
            {
                source.ReadAt(offset, block);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!rescue)
                    throw new IOException(CoreStrings.Format("CloneReadFailed", offset), ex);

                log.Log($"Read failed at offset {offset} ({ex.Message}). Re-reading that block one sector at a time.");
                RescueBlock(source, block, offset, skipped, log);
            }

            try
            {
                destination.WriteAt(offset, block);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException(CoreStrings.Format("CloneWriteFailed", offset), ex);
            }

            offset += block.Length;
            ReportProgress(progress, offset, totalBytes, sw, ref lastReport, "Copying");
        }

        progress?.Report(new SectorCloneProgress
        {
            BytesCopied = offset,
            TotalBytes = totalBytes,
            BytesPerSecond = sw.Elapsed.TotalSeconds > 0 ? offset / sw.Elapsed.TotalSeconds : 0,
            Elapsed = sw.Elapsed,
            EstimatedRemaining = TimeSpan.Zero,
            Phase = "Copying"
        });

        return (offset, sw.Elapsed, skipped);
    }

    /// <summary>
    /// Fills <paramref name="block"/> one sector at a time after a whole-block read failed. Sectors that
    /// still can't be read are zeroed in the block and recorded, next to each other as one range.
    /// </summary>
    private static void RescueBlock(IRawDisk source, Span<byte> block, long blockOffset,
        List<SkippedRange> skipped, IActivityLog log)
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
                    log.Log($"Unreadable sector at offset {sectorOffset}: {ex.Message}. Writing zeros there.");
                }
            }
        }
    }

    private static VerifyResult VerifyLoop(IRawDisk source, IRawDisk destination, long totalBytes,
        IReadOnlyList<SkippedRange> skipped, IProgress<SectorCloneProgress>? progress, CancellationToken ct)
    {
        var sourceBuffer = new AlignedBuffer(BUFFER_SIZE);
        var destBuffer = new AlignedBuffer(BUFFER_SIZE);
        long offset = 0;
        int mismatches = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lastReport = sw.Elapsed;

        while (offset < totalBytes)
        {
            ct.ThrowIfCancellationRequested();

            var length = (int)Math.Min(BUFFER_SIZE, totalBytes - offset);
            var src = sourceBuffer.Span[..length];
            var dst = destBuffer.Span[..length];

            try
            {
                destination.ReadAt(offset, dst);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException(CoreStrings.Format("CloneVerifyDestinationReadFailed", offset), ex);
            }

            if (!skipped.Any(range => range.Offset < offset + length && range.End > offset))
            {
                try
                {
                    source.ReadAt(offset, src);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new IOException(CoreStrings.Format("CloneVerifySourceReadFailed", offset), ex);
                }

                if (!src.SequenceEqual(dst))
                    mismatches++;
            }
            else if (!SectorsMatchOutsideSkipped(source, src, dst, offset, skipped))
            {
                mismatches++;
            }

            offset += length;
            ReportProgress(progress, offset, totalBytes, sw, ref lastReport, "Verifying");
        }

        progress?.Report(new SectorCloneProgress
        {
            BytesCopied = offset,
            TotalBytes = totalBytes,
            BytesPerSecond = sw.Elapsed.TotalSeconds > 0 ? offset / sw.Elapsed.TotalSeconds : 0,
            Elapsed = sw.Elapsed,
            EstimatedRemaining = TimeSpan.Zero,
            Phase = "Verifying"
        });

        return new VerifyResult { Passed = mismatches == 0, Mismatches = mismatches, Duration = sw.Elapsed };
    }

    /// <summary>
    /// Compares a block that overlaps a skipped range sector by sector, never reading the skipped sectors
    /// from the source again.
    /// </summary>
    private static bool SectorsMatchOutsideSkipped(IRawDisk source, Span<byte> src, ReadOnlySpan<byte> dst,
        long blockOffset, IReadOnlyList<SkippedRange> skipped)
    {
        var sectorSize = source.SectorSize;
        for (var at = 0; at < src.Length; at += sectorSize)
        {
            var sectorOffset = blockOffset + at;
            if (skipped.Any(range => sectorOffset >= range.Offset && sectorOffset < range.End))
                continue;

            var length = Math.Min(sectorSize, src.Length - at);
            try
            {
                source.ReadAt(sectorOffset, src.Slice(at, length));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException(CoreStrings.Format("CloneVerifySourceReadFailed", sectorOffset), ex);
            }

            if (!src.Slice(at, length).SequenceEqual(dst.Slice(at, length)))
                return false;
        }

        return true;
    }

    private static void ReportProgress(IProgress<SectorCloneProgress>? progress,
        long processed, long total, System.Diagnostics.Stopwatch sw, ref TimeSpan lastReport, string phase)
    {
        if (sw.Elapsed - lastReport <= TimeSpan.FromSeconds(1)) return;

        var rate = processed / sw.Elapsed.TotalSeconds;
        var remaining = rate > 0 ? TimeSpan.FromSeconds((total - processed) / rate) : TimeSpan.Zero;
        progress?.Report(new SectorCloneProgress
        {
            BytesCopied = processed,
            TotalBytes = total,
            BytesPerSecond = rate,
            Elapsed = sw.Elapsed,
            EstimatedRemaining = remaining,
            Phase = phase
        });
        lastReport = sw.Elapsed;
    }

    public class VerifyResult
    {
        public bool Passed { get; set; }
        public int Mismatches { get; set; }
        public TimeSpan Duration { get; set; }
    }
}
