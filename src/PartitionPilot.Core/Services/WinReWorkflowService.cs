using System.Globalization;
using System.Text.RegularExpressions;

namespace PartitionPilot;

public enum WinReAction
{
    /// <summary>KB5028997: take 250 MB from Windows and rebuild the Recovery partition with it.</summary>
    MakeRoom,

    /// <summary>Delete Recovery, give the free space behind it to Windows, and rebuild Recovery at the end.</summary>
    MoveToEnd
}

/// <summary>The running Windows partition and the Recovery partition directly after it.</summary>
public sealed record WinReLayout(int DiskNumber, bool IsGpt, PartitionInfo Windows, PartitionInfo Recovery)
{
    public char WindowsDrive => char.ToUpperInvariant(Windows.DriveLetter!.Value);

    /// <summary>Where reagentc /disable puts the Windows RE image back.</summary>
    public string WinReImagePath => $@"{WindowsDrive}:\Windows\System32\Recovery\Winre.wim";
}

public sealed record WinReLocation(int Disk, int Partition);

public sealed class WinReWorkflowResult
{
    public required WinReAction Action { get; init; }
    public required WinReLayout Layout { get; init; }
    public WinReLocation? LocationAfter { get; init; }
    public long RecoverySizeBytes { get; init; }
    public long WindowsGrowthBytes { get; init; }

    /// <summary>Windows RE came back on a partition of this disk other than Windows itself.</summary>
    public bool WinReOnRecoveryPartition =>
        LocationAfter is { } location &&
        location.Disk == Layout.DiskNumber &&
        location.Partition != Layout.Windows.PartitionNumber;

    public string Summary()
    {
        if (LocationAfter is null)
            return CoreStrings.Format("WinReOffAfter");
        if (!WinReOnRecoveryPartition)
            return CoreStrings.Format("WinReLandedOnWindows", Layout.WindowsDrive);
        return Action == WinReAction.MakeRoom
            ? CoreStrings.Format("WinReMadeRoom", SizeUtil.Format(RecoverySizeBytes))
            : CoreStrings.Format("WinReMoved", Layout.WindowsDrive, SizeUtil.Format(WindowsGrowthBytes), SizeUtil.Format(RecoverySizeBytes));
    }
}

/// <summary>
/// Rebuilds the Recovery partition the way KB5028997 does: reagentc /disable, the diskpart steps, the Recovery
/// type id and attributes, format as "Windows RE tools", reagentc /enable, then reagentc /info to see where
/// Windows RE landed. Works only on the running Windows, because reagentc /disable and /enable do.
/// </summary>
public static class WinReWorkflowService
{
    public const string GptRecoveryTypeId = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";

    /// <summary>Platform-required plus no drive letter, as KB5028997 sets them.</summary>
    public const string GptRecoveryAttributes = "0x8000000000000001";

    public const long MakeRoomBytes = 250L * Mib;

    private const long Mib = 1024 * 1024;

    /// <summary>Alignment slack allowed between the end of Windows and the start of Recovery.</summary>
    private const long MaxGapBytes = Mib;

    // The Windows RE location always ends in \Recovery\WindowsRE, whatever language reagentc prints in, and
    // that tells it apart from a "Recovery image location" on the same screen.
    private static readonly Regex LocationPattern = new(
        @"harddisk(\d+)\\partition(\d+)\\Recovery\\WindowsRE",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static WinReLocation? ParseLocation(string reagentcInfo)
    {
        var match = LocationPattern.Match(reagentcInfo);
        return match.Success
            ? new WinReLocation(
                int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture),
                int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>Why the workflow can't run on this Recovery partition, or null (with the layout) when it can.</summary>
    public static string? CheckLayout(
        DiskInfo disk, IReadOnlyList<PartitionInfo> partitions, PartitionInfo recovery, char runningWindowsDrive, out WinReLayout? layout)
    {
        layout = null;
        var isGpt = disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase);
        if (!isGpt && !disk.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase))
            return CoreStrings.Format("WinReNeedsGptOrMbr", disk.Number);

        var ordered = partitions
            .Where(p => p.DiskNumber == recovery.DiskNumber)
            .OrderBy(p => p.Offset)
            .ToList();
        var index = ordered.FindIndex(p => p.PartitionNumber == recovery.PartitionNumber);
        var windows = index > 0 ? ordered[index - 1] : null;
        var drive = char.ToUpperInvariant(runningWindowsDrive);
        if (windows?.DriveLetter is not { } letter ||
            char.ToUpperInvariant(letter) != drive ||
            recovery.Offset - (windows.Offset + windows.Size) is < 0 or > MaxGapBytes)
            return CoreStrings.Format("WinReNotAfterWindows", drive);

        if (BitLockerPreflight.IsProtected(windows.EncryptionStatus))
            return BitLockerPreflight.BuildMutationBlockedMessage(
                CoreStrings.Get("WinReOperation"), windows.PartitionDisplay, windows.EncryptionStatus);

        layout = new WinReLayout(disk.Number, isGpt, windows, recovery);
        return null;
    }

    public static string BuildShrinkAndDeleteScript(WinReLayout layout) => $"""
        select disk {layout.DiskNumber}
        select partition {layout.Windows.PartitionNumber}
        shrink desired={MakeRoomBytes / Mib} minimum={MakeRoomBytes / Mib}
        select partition {layout.Recovery.PartitionNumber}
        delete partition override
        """;

    public static string BuildDeleteScript(WinReLayout layout) => $"""
        select disk {layout.DiskNumber}
        select partition {layout.Recovery.PartitionNumber}
        delete partition override
        """;

    public static string BuildExtendScript(WinReLayout layout, long growMb) => $"""
        select disk {layout.DiskNumber}
        select partition {layout.Windows.PartitionNumber}
        extend size={growMb}
        """;

    /// <summary>
    /// Creates the Recovery partition at an explicit offset (in KB) right after Windows. Without one diskpart
    /// picks the first free extent that fits, which isn't always the one behind Windows.
    /// </summary>
    public static string BuildCreateScript(WinReLayout layout, long offsetKb)
    {
        var lines = new List<string>
        {
            $"select disk {layout.DiskNumber}",
            layout.IsGpt
                ? $"create partition primary offset={offsetKb} id={GptRecoveryTypeId}"
                : $"create partition primary offset={offsetKb} id=27"
        };
        if (layout.IsGpt)
            lines.Add($"gpt attributes={GptRecoveryAttributes}");
        lines.Add("format quick fs=ntfs label=\"Windows RE tools\"");
        return string.Join("\n", lines);
    }

    /// <summary>Prints "SizeMin|SizeMax" for the partition.</summary>
    public static string SupportedSizeQuery(int diskNumber, int partitionNumber) =>
        $"$s = Get-PartitionSupportedSize -DiskNumber {diskNumber} -PartitionNumber {partitionNumber}; \"$($s.SizeMin)|$($s.SizeMax)\"";

    /// <summary>Prints "SizeRemaining|Size" for the partition's volume (works without a drive letter).</summary>
    public static string VolumeFreeQuery(int diskNumber, int partitionNumber) =>
        $"$v = Get-Partition -DiskNumber {diskNumber} -PartitionNumber {partitionNumber} | Get-Volume; \"$($v.SizeRemaining)|$($v.Size)\"";

    /// <summary>Prints "Offset|Size" for the partition.</summary>
    public static string ExtentQuery(int diskNumber, int partitionNumber) =>
        $"$p = Get-Partition -DiskNumber {diskNumber} -PartitionNumber {partitionNumber}; \"$($p.Offset)|$($p.Size)\"";

    public static string FileExistsQuery(string path) =>
        $"if (Test-Path -LiteralPath {ProcessRunner.EscapePowerShellString(path)}) {{ 'true' }} else {{ 'false' }}";

    public static async Task<WinReWorkflowResult> RunAsync(
        WinReAction action, WinReLayout layout, IProcessRunner runner, IActivityLog log, CancellationToken ct = default)
    {
        var disk = layout.DiskNumber;
        var windows = layout.Windows.PartitionNumber;

        // Where Windows RE is now: on this Recovery partition, or off with its image back in Windows.
        var before = await runner.RunExeAsync("reagentc", "/info", log, ct: ct);
        log.Log($"reagentc /info before: {before.Trim()}");
        var location = ParseLocation(before);
        if (location is not null && location != new WinReLocation(disk, layout.Recovery.PartitionNumber))
            throw new InvalidOperationException(CoreStrings.Format("WinReNotOnThisPartition", location.Disk, location.Partition));
        if (location is null && !await FileExistsAsync(runner, layout.WinReImagePath, log, ct))
            throw new InvalidOperationException(CoreStrings.Format("WinReImageMissing", layout.WinReImagePath));

        // Room checks, before anything changes.
        long growBytes = 0;
        if (action == WinReAction.MakeRoom)
        {
            // KB5028997 is for a Recovery partition with less than 250 MB free. Running it on one that already
            // has room would take another 250 MB from Windows each time for nothing.
            if (location is not null &&
                await TryReadFreeAsync(runner, VolumeFreeQuery(disk, layout.Recovery.PartitionNumber), log, ct) is { } free &&
                free >= MakeRoomBytes)
                throw new InvalidOperationException(CoreStrings.Format("WinReAlreadyHasRoom", SizeUtil.Format(free)));

            var (sizeMin, _) = await ReadPairAsync(runner, SupportedSizeQuery(disk, windows), log, ct);
            var spare = layout.Windows.Size - sizeMin;
            if (spare < MakeRoomBytes)
                throw new InvalidOperationException(CoreStrings.Format(
                    "WinReNoRoomToShrink", layout.WindowsDrive, SizeUtil.Format(Math.Max(spare, 0))));
        }
        else
        {
            var (_, sizeMax) = await ReadPairAsync(runner, SupportedSizeQuery(disk, layout.Recovery.PartitionNumber), log, ct);
            growBytes = (sizeMax - layout.Recovery.Size) / Mib * Mib;
            if (growBytes < Mib)
                throw new InvalidOperationException(CoreStrings.Format("WinReNoSpaceAfterRecovery", layout.WindowsDrive));
        }

        // From here on the run doesn't stop halfway for a cancel: a half-rebuilt Recovery partition is worse.
        var none = CancellationToken.None;
        if (location is not null)
        {
            log.Log($"reagentc /disable: {(await runner.RunExeAsync("reagentc", "/disable", log, ct: none)).Trim()}");
            if (!await FileExistsAsync(runner, layout.WinReImagePath, log, none))
            {
                await TryEnableAsync(runner, log);
                throw new InvalidOperationException(CoreStrings.Format("WinReImageNotCopied", layout.WinReImagePath));
            }
        }

        try
        {
            if (action == WinReAction.MakeRoom)
            {
                await runner.RunDiskpartAsync(BuildShrinkAndDeleteScript(layout), log, none);
            }
            else
            {
                await runner.RunDiskpartAsync(BuildDeleteScript(layout), log, none);
                await runner.RunDiskpartAsync(BuildExtendScript(layout, growBytes / Mib), log, none);
            }

            var (offset, size) = await ReadPairAsync(runner, ExtentQuery(disk, windows), log, none);
            await runner.RunDiskpartAsync(BuildCreateScript(layout, (offset + size) / 1024), log, none);
        }
        catch (Exception ex)
        {
            // Windows RE goes back on anyway: onto what's left of the Recovery partition, or into Windows.
            log.Log($"Recovery partition rebuild failed: {ex.Message}");
            await TryEnableAsync(runner, log);
            throw new InvalidOperationException(CoreStrings.Format("WinReStepFailed", ex.Message), ex);
        }

        log.Log($"reagentc /enable: {(await runner.RunExeAsync("reagentc", "/enable", log, ct: none)).Trim()}");
        var after = await runner.RunExeAsync("reagentc", "/info", log, ct: none);
        log.Log($"reagentc /info after: {after.Trim()}");

        var locationAfter = ParseLocation(after);
        var recoverySize = 0L;
        if (locationAfter is { } landed && landed.Disk == disk && landed.Partition != windows)
            (_, recoverySize) = await ReadPairAsync(runner, ExtentQuery(disk, landed.Partition), log, none);

        return new WinReWorkflowResult
        {
            Action = action,
            Layout = layout,
            LocationAfter = locationAfter,
            WindowsGrowthBytes = growBytes,
            RecoverySizeBytes = recoverySize
        };
    }

    private static async Task TryEnableAsync(IProcessRunner runner, IActivityLog log)
    {
        try
        {
            log.Log($"reagentc /enable: {(await runner.RunExeAsync("reagentc", "/enable", log)).Trim()}");
        }
        catch (Exception ex)
        {
            log.Log($"reagentc /enable failed too: {ex.Message}");
        }
    }

    private static async Task<bool> FileExistsAsync(IProcessRunner runner, string path, IActivityLog log, CancellationToken ct) =>
        (await runner.RunPowerShellAsync(FileExistsQuery(path), log, ct)).Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    /// <summary>The volume's free bytes, or null when Windows doesn't report them (the check is skipped then).</summary>
    private static async Task<long?> TryReadFreeAsync(IProcessRunner runner, string query, IActivityLog log, CancellationToken ct)
    {
        var output = (await runner.RunPowerShellAsync(query, log, ct)).Trim();
        var first = output.Split('|')[0].Trim();
        return long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var free) ? free : null;
    }

    private static async Task<(long First, long Second)> ReadPairAsync(IProcessRunner runner, string query, IActivityLog log, CancellationToken ct)
    {
        var output = (await runner.RunPowerShellAsync(query, log, ct)).Trim();
        var parts = output.Split('|');
        if (parts.Length == 2 &&
            long.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var first) &&
            long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var second))
            return (first, second);

        throw new InvalidOperationException(CoreStrings.Format("WinReUnreadableSize", output));
    }
}
