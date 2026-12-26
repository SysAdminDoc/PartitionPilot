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
    /// <summary>The disk ID the copy shares with the source, or null when they differ.</summary>
    public DiskId? SharedDiskId { get; set; }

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

        if (SharedDiskId is not null)
            lines.Add(CoreStrings.Format("CloneSharedDiskId", SharedDiskId.Value));

        return string.Join("\n", lines);
    }
}

/// <summary>A byte range of the source disk that could not be read.</summary>
public readonly record struct SkippedRange(long Offset, long Length)
{
    public long End => Offset + Length;
}

/// <summary>
/// Where a rescue clone keeps its <see cref="RescueMap"/>, and the two disks it belongs to. A map written
/// for other disks is refused, since its finished ranges were never copied to this destination.
/// </summary>
public sealed record RescueMapOptions(string Path, string SourceIdentity, string DestinationIdentity)
{
    /// <summary>Name, serial and size: what stays the same when a failing disk comes back under another number.</summary>
    public static string Describe(DiskInfo disk) =>
        $"{disk.FriendlyName.Trim()}, serial {disk.SerialNumber.Trim()}, {disk.Size} bytes";

    public static RescueMapOptions For(string path, DiskInfo source, DiskInfo destination) =>
        new(path, Describe(source), Describe(destination));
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
    private static readonly TimeSpan MapSaveInterval = TimeSpan.FromSeconds(5);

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
    public static async Task ValidateCloneAsync(DiskInfo source, DiskInfo destination, IWmiDiskService wmiService,
        string? mapPath = null)
    {
        // The running-Windows and page file refusals come before the size check: they hold whatever the
        // destination is, so "too small" would only send someone off to buy a disk that still gets refused.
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

        ValidateClone(source, destination);

        // The copy overwrites the destination and the source may die under it, so a map kept on either is
        // lost exactly when it's needed.
        if (!string.IsNullOrWhiteSpace(mapPath) && MapDriveLetter(mapPath) is { } mapLetter)
        {
            var destinationPartitions = await wmiService.GetPartitionsAsync(destination.Number);
            foreach (var (disk, list) in new[] { (source.Number, partitions), (destination.Number, destinationPartitions) })
            {
                if (list.Any(partition => partition.DriveLetter is { } letter && char.ToUpperInvariant(letter) == mapLetter))
                    throw new InvalidOperationException(CoreStrings.Format("RescueMapOnClonedDisk", mapLetter, disk));
            }
        }
    }

    private static char? MapDriveLetter(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return root is { Length: >= 2 } && root[1] == ':' && char.IsAsciiLetter(root[0])
            ? char.ToUpperInvariant(root[0])
            : null;
    }

    /// <summary>
    /// The map a rescue clone will use: the one at <see cref="RescueMapOptions.Path"/> when it exists and fits
    /// these disks, or a new one with every byte untried. Throws when the file isn't a ddrescue map, covers a
    /// different size, isn't aligned to <paramref name="sectorSize"/>, or names other disks.
    /// </summary>
    public static RescueMap OpenRescueMap(RescueMapOptions options, long totalBytes, int sectorSize)
    {
        if (!File.Exists(options.Path))
        {
            var created = RescueMap.Create(totalBytes);
            created.SourceIdentity = options.SourceIdentity;
            created.DestinationIdentity = options.DestinationIdentity;
            return created;
        }

        var map = RescueMap.Load(options.Path);
        if (map.Size != totalBytes)
            throw new InvalidOperationException(CoreStrings.Format("RescueMapWrongSize", options.Path, map.Size, totalBytes));
        if (map.SourceIdentity is { } source && !string.Equals(source, options.SourceIdentity, StringComparison.Ordinal))
            throw new InvalidOperationException(CoreStrings.Format("RescueMapOtherSource", options.Path, source, options.SourceIdentity));
        if (map.DestinationIdentity is { } destination && !string.Equals(destination, options.DestinationIdentity, StringComparison.Ordinal))
            throw new InvalidOperationException(CoreStrings.Format("RescueMapOtherDestination", options.Path, destination, options.DestinationIdentity));

        var sector = DiskGeometry.NormalizeLogicalSectorSize(sectorSize);
        if (map.Blocks.Any(block => block.Offset % sector != 0 || block.Length % sector != 0))
            throw new InvalidOperationException(CoreStrings.Format("RescueMapNotAligned", options.Path, sector));

        map.SourceIdentity ??= options.SourceIdentity;
        map.DestinationIdentity ??= options.DestinationIdentity;
        return map;
    }

    /// <summary>One line for a plan or the log: what an existing map says is done and what's left.</summary>
    public static string DescribeRescueMap(RescueMap map, string path) =>
        map.BytesWith(RescueMap.NonTried) == map.Size
            ? CoreStrings.Format("RescueMapNew", path)
            : CoreStrings.Format("RescueMapResume", path,
                SizeUtil.Format(map.BytesWith(RescueMap.Finished)),
                SizeUtil.Format(map.BytesWith(RescueMap.NonTried)),
                SizeUtil.Format(map.BytesWith(RescueMap.NonTrimmed) + map.BytesWith(RescueMap.NonScraped) + map.BytesWith(RescueMap.BadSector)));

    public static async Task<SectorCloneResult> CloneAsync(int sourceDiskNumber, int destDiskNumber, long sourceSize,
        long destinationSize, int logicalSectorSize,
        IActivityLog log, IProgress<SectorCloneProgress>? progress = null, CancellationToken ct = default,
        bool rescue = false, bool verify = true, RescueMapOptions? map = null)
    {
        SimulationGuard.ThrowIfActive();
        using var awake = KeepAwakeScope.Begin($"cloning Disk {sourceDiskNumber} to Disk {destDiskNumber}", log);
        var result = new SectorCloneResult { TotalBytes = sourceSize };

        log.Log($"Starting sector clone: Disk {sourceDiskNumber} -> Disk {destDiskNumber} ({SizeUtil.Format(sourceSize)}){(rescue || map is not null ? " [rescue mode]" : "")}");

        var copied = await Task.Run(() =>
        {
            using var source = OpenOrThrow(sourceDiskNumber, writable: false, "CloneCannotOpenSource");
            using var destination = OpenOrThrow(destDiskNumber, writable: true, "CloneCannotOpenDestination");
            return CloneDevices(source, destination, sourceSize, log, progress, ct, rescue, verify, map);
        }, ct);

        result.BytesCopied = copied.BytesCopied;
        result.CopyDuration = copied.CopyDuration;
        result.SkippedRanges = copied.SkippedRanges;
        result.VerificationPassed = copied.VerificationPassed;
        result.VerificationMismatches = copied.VerificationMismatches;
        result.VerifyDuration = copied.VerifyDuration;
        result.SharedDiskId = copied.SharedDiskId;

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
        IActivityLog log, IProgress<SectorCloneProgress>? progress, CancellationToken ct, bool rescue, bool verify,
        RescueMapOptions? map = null)
    {
        var result = new SectorCloneResult { TotalBytes = totalBytes };

        RescueMap? rescueMap = null;
        if (map is not null)
        {
            rescueMap = OpenRescueMap(map, totalBytes, source.SectorSize);
            log.Log(DescribeRescueMap(rescueMap, map.Path));
            // Saved before the first write, so a path that can't be written stops the clone before it starts.
            rescueMap.Save(map.Path);
        }

        // A resumed copy already holds data at the start of the destination.
        if (rescueMap is null || rescueMap.BytesWith(RescueMap.NonTried) == totalBytes)
            EraseTargetSignatures(destination, log);

        var copy = rescueMap is null
            ? CopyLoop(source, destination, totalBytes, log, progress, ct, rescue)
            : MappedCopy(source, destination, totalBytes, rescueMap, map!.Path, log, progress, ct);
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

        result.SharedDiskId = DiskIdService.FindShared(source, destination, log);
        if (result.SharedDiskId is { } shared)
            log.Log($"Both disks now carry the disk ID {shared.Value}.");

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
                source.ReadSectorsSkippingErrors(block, offset, skipped, (at, error) =>
                    log.Log($"Unreadable sector at offset {at}: {error.Message}. Writing zeros there."));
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
    /// A rescue copy that keeps <paramref name="map"/> up to date. The first pass reads only untried ranges
    /// in whole blocks and sets a block that fails aside (zeros on the copy) instead of slowing down on it.
    /// The second pass rereads those blocks, and the bad sectors an earlier run gave up on, one sector at a
    /// time. The map is saved every few seconds and once more however the copy ends.
    /// </summary>
    private static (long BytesCopied, TimeSpan CopyDuration, List<SkippedRange> Skipped) MappedCopy(
        IRawDisk source, IRawDisk destination, long totalBytes, RescueMap map, string mapPath,
        IActivityLog log, IProgress<SectorCloneProgress>? progress, CancellationToken ct)
    {
        var buffer = new AlignedBuffer(BUFFER_SIZE);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var lastReport = sw.Elapsed;
        var lastSave = sw.Elapsed;
        var doneAtStart = map.BytesDone;
        var phase = "Copying";

        void Tick(long position)
        {
            map.CurrentPosition = position;
            var now = sw.Elapsed;
            if (now - lastSave >= MapSaveInterval)
            {
                try
                {
                    map.Save(mapPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException(CoreStrings.Format("RescueMapSaveFailed", mapPath, ex.Message), ex);
                }
                lastSave = now;
            }
            if (progress is null || now - lastReport <= TimeSpan.FromSeconds(1))
                return;
            var done = map.BytesDone;
            var rate = (done - doneAtStart) / now.TotalSeconds;
            progress.Report(new SectorCloneProgress
            {
                BytesCopied = done,
                TotalBytes = totalBytes,
                BytesPerSecond = rate,
                Elapsed = now,
                EstimatedRemaining = rate > 0 ? TimeSpan.FromSeconds((totalBytes - done) / rate) : TimeSpan.Zero,
                Phase = phase
            });
            lastReport = now;
        }

        void Write(long offset, ReadOnlySpan<byte> block)
        {
            try
            {
                destination.WriteAt(offset, block);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new IOException(CoreStrings.Format("CloneWriteFailed", offset), ex);
            }
        }

        try
        {
            map.CurrentStatus = RescueMap.NonTried;
            map.CurrentPass = 1;
            foreach (var range in map.BlocksWith(RescueMap.NonTried))
            {
                for (var offset = range.Offset; offset < range.End;)
                {
                    ct.ThrowIfCancellationRequested();
                    var block = buffer.Span[..(int)Math.Min(BUFFER_SIZE, range.End - offset)];
                    var status = RescueMap.Finished;
                    try
                    {
                        source.ReadAt(offset, block);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.Log($"Read failed at offset {offset} ({ex.Message}). Coming back to that block one sector at a time once the rest is copied.");
                        block.Clear();
                        status = RescueMap.NonTrimmed;
                    }

                    Write(offset, block);
                    map.Mark(offset, block.Length, status);
                    offset += block.Length;
                    Tick(offset);
                }
            }

            var retry = map.BlocksWith(RescueMap.NonTrimmed, RescueMap.NonScraped, RescueMap.BadSector);
            if (retry.Count > 0)
            {
                phase = "Retrying";
                map.CurrentStatus = RescueMap.NonScraped;
                log.Log($"Rereading {SizeUtil.Format(retry.Sum(range => range.Length))} in {retry.Count} range(s) one sector at a time.");
                foreach (var range in retry)
                {
                    for (var offset = range.Offset; offset < range.End;)
                    {
                        ct.ThrowIfCancellationRequested();
                        var block = buffer.Span[..(int)Math.Min(BUFFER_SIZE, range.End - offset)];
                        var bad = new List<SkippedRange>();
                        source.ReadSectorsSkippingErrors(block, offset, bad, (at, error) =>
                            log.Log($"Unreadable sector at offset {at}: {error.Message}. Writing zeros there."));

                        Write(offset, block);
                        map.Mark(offset, block.Length, RescueMap.Finished);
                        foreach (var sectors in bad)
                            map.Mark(sectors.Offset, sectors.Length, RescueMap.BadSector);
                        offset += block.Length;
                        Tick(offset);
                    }
                }
            }

            map.CurrentStatus = RescueMap.Finished;
            map.CurrentPosition = 0;
        }
        finally
        {
            try
            {
                map.Save(mapPath);
                log.Log($"Rescue map saved: {mapPath}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.Log($"Warning: the rescue map couldn't be saved to {mapPath}: {ex.Message}");
            }
        }

        progress?.Report(new SectorCloneProgress
        {
            BytesCopied = totalBytes,
            TotalBytes = totalBytes,
            BytesPerSecond = sw.Elapsed.TotalSeconds > 0 ? (map.BytesDone - doneAtStart) / sw.Elapsed.TotalSeconds : 0,
            Elapsed = sw.Elapsed,
            EstimatedRemaining = TimeSpan.Zero,
            Phase = phase
        });

        var skipped = map.BlocksWith(RescueMap.BadSector)
            .Select(block => new SkippedRange(block.Offset, block.Length))
            .ToList();
        return (totalBytes, sw.Elapsed, skipped);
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
