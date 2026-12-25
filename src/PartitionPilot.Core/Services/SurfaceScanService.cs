using System.Globalization;
using System.Text;

namespace PartitionPilot;

/// <summary>A block that read back correctly but took longer than the scan's limit.</summary>
public readonly record struct SlowRead(long Offset, int Length, TimeSpan Duration);

public readonly record struct SurfaceScanProgress(long BytesDone, long TotalBytes)
{
    public double PercentComplete => TotalBytes > 0 ? BytesDone * 100.0 / TotalBytes : 100;
}

public sealed class SurfaceScanReport
{
    /// <summary>"Disk 2" or "E:".</summary>
    public required string Target { get; init; }

    public long TotalBytes { get; init; }
    public long BytesScanned { get; set; }
    public TimeSpan SlowLimit { get; init; }
    public TimeSpan Elapsed { get; set; }

    /// <summary>True when the scan was cancelled before the last block.</summary>
    public bool Stopped { get; set; }

    public List<SkippedRange> Unreadable { get; } = [];
    public List<SlowRead> SlowReads { get; } = [];

    public long UnreadableBytes => Unreadable.Sum(range => range.Length);

    public bool Clean => !Stopped && Unreadable.Count == 0 && SlowReads.Count == 0;

    public string Summary()
    {
        var elapsed = FormatElapsed(Elapsed);
        var limit = (long)SlowLimit.TotalMilliseconds;
        var summary = Unreadable.Count == 0 && SlowReads.Count == 0
            ? CoreStrings.Format("SurfaceScanClean", Target, SizeUtil.Format(BytesScanned), elapsed, limit)
            : CoreStrings.Format("SurfaceScanFound", Target, Unreadable.Count, SizeUtil.Format(UnreadableBytes),
                SlowReads.Count, limit, SizeUtil.Format(BytesScanned), elapsed);

        return Stopped
            ? summary + " " + CoreStrings.Format("SurfaceScanStopped", SizeUtil.Format(BytesScanned), SizeUtil.Format(TotalBytes))
            : summary;
    }

    /// <summary>The summary followed by every unreadable range and slow block, by offset.</summary>
    public string FormatReport()
    {
        var report = new StringBuilder(Summary());
        foreach (var range in Unreadable)
            report.Append('\n').Append(CoreStrings.Format("SurfaceScanUnreadableLine", range.Offset, range.Length));
        foreach (var slow in SlowReads)
            report.Append('\n').Append(CoreStrings.Format("SurfaceScanSlowLine", slow.Offset, (long)slow.Duration.TotalMilliseconds));
        return report.ToString();
    }

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? elapsed.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : elapsed.ToString(@"m\:ss", CultureInfo.InvariantCulture);
}

/// <summary>Opens disks and volumes as runs of sectors. The seam lets tests see how a target was opened.</summary>
public interface IRawDeviceOpener
{
    IRawDisk OpenDisk(int diskNumber, bool writable);
    IRawDisk OpenVolume(char driveLetter, bool writable);
}

public sealed class PhysicalDeviceOpener : IRawDeviceOpener
{
    public static PhysicalDeviceOpener Instance { get; } = new();

    public IRawDisk OpenDisk(int diskNumber, bool writable) => PhysicalDisk.Open(diskNumber, writable);

    public IRawDisk OpenVolume(char driveLetter, bool writable) => PhysicalDisk.OpenVolume(driveLetter, writable);
}

/// <summary>
/// Reads a disk or volume from start to end without writing anything, and lists the sectors that
/// can't be read and the blocks that take too long. The volume stays mounted throughout.
/// </summary>
public static class SurfaceScanService
{
    public const int BlockSize = 1024 * 1024;

    public static readonly TimeSpan DefaultSlowLimit = TimeSpan.FromMilliseconds(500);

    public static Task<SurfaceScanReport> ScanDiskAsync(
        int diskNumber,
        IActivityLog log,
        IProgress<SurfaceScanProgress>? progress = null,
        CancellationToken ct = default,
        TimeSpan? slowLimit = null,
        IRawDeviceOpener? opener = null) =>
        Task.Run(() =>
        {
            using var awake = KeepAwakeScope.Begin($"surface-scanning Disk {diskNumber}", log);
            using var device = (opener ?? PhysicalDeviceOpener.Instance).OpenDisk(diskNumber, writable: false);
            return Scan(device, $"Disk {diskNumber}", slowLimit ?? DefaultSlowLimit, TimeProvider.System, log, progress, ct);
        }, CancellationToken.None);

    public static Task<SurfaceScanReport> ScanVolumeAsync(
        char driveLetter,
        IActivityLog log,
        IProgress<SurfaceScanProgress>? progress = null,
        CancellationToken ct = default,
        TimeSpan? slowLimit = null,
        IRawDeviceOpener? opener = null) =>
        Task.Run(() =>
        {
            var letter = char.ToUpperInvariant(driveLetter);
            using var awake = KeepAwakeScope.Begin($"surface-scanning {letter}:", log);
            using var device = (opener ?? PhysicalDeviceOpener.Instance).OpenVolume(letter, writable: false);
            return Scan(device, $"{letter}:", slowLimit ?? DefaultSlowLimit, TimeProvider.System, log, progress, ct);
        }, CancellationToken.None);

    /// <summary>Cancelling ends the scan early with what it found so far, marked as stopped.</summary>
    internal static SurfaceScanReport Scan(
        IRawDisk device,
        string target,
        TimeSpan slowLimit,
        TimeProvider clock,
        IActivityLog log,
        IProgress<SurfaceScanProgress>? progress,
        CancellationToken ct)
    {
        var report = new SurfaceScanReport { Target = target, TotalBytes = device.Length, SlowLimit = slowLimit };
        var started = clock.GetTimestamp();
        var buffer = new AlignedBuffer(BlockSize);
        log.Log($"Surface scan of {target}: reading {device.Length:N0} bytes in 1 MiB blocks, read-only. " +
                $"Blocks slower than {slowLimit.TotalMilliseconds:F0} ms are listed.");

        for (long offset = 0; offset < device.Length;)
        {
            if (ct.IsCancellationRequested)
            {
                report.Stopped = true;
                break;
            }

            var length = (int)Math.Min(BlockSize, device.Length - offset);
            var block = buffer.Span[..length];
            var before = clock.GetTimestamp();
            try
            {
                device.ReadAt(offset, block);
                var took = clock.GetElapsedTime(before);
                if (took > slowLimit)
                {
                    report.SlowReads.Add(new SlowRead(offset, length, took));
                    log.Log($"Slow read at offset {offset}: {took.TotalMilliseconds:F0} ms.");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Log($"Read failed at offset {offset} ({ex.Message}). Re-reading that block one sector at a time.");
                device.ReadSectorsSkippingErrors(block, offset, report.Unreadable, (at, error) =>
                    log.Log($"Unreadable sector at offset {at}: {error.Message}"));
            }

            offset += length;
            report.BytesScanned = offset;
            progress?.Report(new SurfaceScanProgress(offset, device.Length));
        }

        report.Elapsed = clock.GetElapsedTime(started);
        log.Log(report.Summary());
        return report;
    }

    /// <summary>Writes the report to ProgramData\PartitionPilot\reports (or the temp folder) and returns its path.</summary>
    public static string SaveReport(SurfaceScanReport report, string? directory = null)
    {
        directory ??= DefaultReportDirectory();
        Directory.CreateDirectory(directory);
        var name = report.Target.Replace(":", "", StringComparison.Ordinal).Replace(' ', '-').ToLowerInvariant();
        var path = Path.Combine(directory,
            $"surface-scan-{name}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.txt");
        File.WriteAllText(path, report.FormatReport() + "\n");
        return path;
    }

    private static string DefaultReportDirectory()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionPilot", "reports");
        try
        {
            Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return Path.Combine(Path.GetTempPath(), "PartitionPilot", "reports");
        }
    }
}
