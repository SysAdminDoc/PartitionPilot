using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace PartitionPilot;

public enum BootabilityAuditStatus
{
    Pass,
    Warning,
    Fail,

    /// <summary>Worth knowing, nothing wrong yet. A note never changes the report's status.</summary>
    Note
}

public static class BootabilityAuditExitCode
{
    public static int FromStatus(BootabilityAuditStatus status) => status switch
    {
        BootabilityAuditStatus.Pass or BootabilityAuditStatus.Warning or BootabilityAuditStatus.Note => 0,
        _ => 2
    };
}

/// <summary>A top-level folder under the EFI System Partition's \EFI and the bytes its files take.</summary>
public sealed record EspFolderUsage(string Name, long Bytes);

public sealed class BootabilityAuditIssue
{
    public BootabilityAuditStatus Severity { get; set; }
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
    public string Remediation { get; set; } = "";

    private string? _messageDisplay;
    private string? _remediationDisplay;

    /// <summary>The message in the interface language. Issues that have no translation yet show the English text.</summary>
    [JsonIgnore]
    public string MessageDisplay
    {
        get => _messageDisplay ?? Message;
        set => _messageDisplay = value;
    }

    [JsonIgnore]
    public string RemediationDisplay
    {
        get => _remediationDisplay ?? Remediation;
        set => _remediationDisplay = value;
    }
}

public sealed class BootabilityAuditReport
{
    public int DiskNumber { get; set; }
    public string PartitionStyle { get; set; } = "";
    public BootabilityAuditStatus Status { get; set; } = BootabilityAuditStatus.Warning;
    public bool WindowsDetected { get; set; }
    public char? WindowsDriveLetter { get; set; }
    public bool SystemPartitionFound { get; set; }
    public char? SystemPartitionDriveLetter { get; set; }
    public bool BcdStoreFound { get; set; }
    public string WinReStatus { get; set; } = "Not checked";
    public string SuggestedBootRepairPlan { get; set; } = "";

    /// <summary>
    /// This PC's Secure Boot state, read for a GPT disk with Windows on it. It describes the firmware
    /// the audit ran on, which is where the disk will start unless it moves to another PC.
    /// </summary>
    public SecureBootState? SecureBoot { get; set; }

    /// <summary>The EFI System Partition's size and free space, when Windows reported its volume.</summary>
    public long? EspSizeBytes { get; set; }
    public long? EspFreeBytes { get; set; }

    /// <summary>What fills the EFI System Partition, largest first. Empty when \EFI couldn't be listed.</summary>
    public List<EspFolderUsage> EspFolders { get; set; } = new();

    /// <summary>
    /// Where Windows RE lives and how full that partition is, read for the running Windows when Windows RE is on
    /// a partition of its own.
    /// </summary>
    public WinReLocation? WinReLocation { get; set; }
    public long? WinReSizeBytes { get; set; }
    public long? WinReFreeBytes { get; set; }

    public List<BootabilityAuditIssue> Issues { get; set; } = new();

    public string Summary =>
        $"Bootability audit {Status}: Disk {DiskNumber} {(string.IsNullOrWhiteSpace(PartitionStyle) ? "Unknown" : PartitionStyle)}; " +
        (WindowsDetected
            ? $"Windows at {WindowsDriveLetter}:; system partition {(SystemPartitionFound ? "found" : "missing")}; BCD {(BcdStoreFound ? "found" : "missing")}; WinRE {WinReStatus}."
            : "no Windows installation detected.");

    public string FormatReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine(Summary);
        if (SecureBoot is not null)
            sb.AppendLine(SecureBootService.FormatLine(SecureBoot, localized: true));
        if (EspSizeBytes is { } espSize && EspFreeBytes is { } espFree)
        {
            sb.AppendLine(CoreStrings.Format("BootAuditEspLine", SizeUtil.Format(espSize), SizeUtil.Format(espFree)));
            foreach (var folder in EspFolders)
                sb.AppendLine($@"  \EFI\{folder.Name}: {SizeUtil.Format(folder.Bytes)}");
        }
        if (WinReLocation is { } winRe && WinReSizeBytes is { } winReSize && WinReFreeBytes is { } winReFree)
            sb.AppendLine(CoreStrings.Format("BootAuditWinReLine", winRe.Disk, winRe.Partition, SizeUtil.Format(winReSize), SizeUtil.Format(winReFree)));
        foreach (var issue in Issues)
            sb.AppendLine($"- {issue.Severity}: {issue.MessageDisplay}{(string.IsNullOrWhiteSpace(issue.RemediationDisplay) ? "" : $" Fix: {issue.RemediationDisplay}")}");
        if (!string.IsNullOrWhiteSpace(SuggestedBootRepairPlan))
        {
            sb.AppendLine("Suggested non-destructive boot repair plan:");
            sb.AppendLine(SuggestedBootRepairPlan);
        }
        return sb.ToString().TrimEnd();
    }
}

public static class BootabilityAuditService
{
    public static async Task<BootabilityAuditReport> AuditAsync(
        int diskNumber,
        IWmiDiskService wmi,
        IProcessRunner runner,
        IActivityLog log,
        char? knownWindowsDrive = null,
        CancellationToken ct = default,
        IOfflineSystemHiveReader? hiveReader = null)
    {
        var disks = await wmi.GetDisksAsync();
        var disk = disks.FirstOrDefault(d => d.Number == diskNumber);
        if (disk is null)
        {
            return new BootabilityAuditReport
            {
                DiskNumber = diskNumber,
                PartitionStyle = "Unknown",
                Status = BootabilityAuditStatus.Fail,
                SuggestedBootRepairPlan = "Refresh disk inventory and rerun the audit.",
                Issues =
                {
                    new BootabilityAuditIssue
                    {
                        Severity = BootabilityAuditStatus.Fail,
                        Code = "DiskMissing",
                        Message = $"Disk {diskNumber} is not present after the operation.",
                        Remediation = "Refresh disk inventory and verify the target disk identity."
                    }
                }
            };
        }

        var partitions = await wmi.GetPartitionsAsync(diskNumber);
        return await AuditAsync(disk, partitions, runner, log, knownWindowsDrive, ct, hiveReader);
    }

    /// <param name="hiveReader">
    /// Reads the copied Windows' SYSTEM hive for the storage driver and drive letter checks. Without one those
    /// checks are skipped.
    /// </param>
    public static async Task<BootabilityAuditReport> AuditAsync(
        DiskInfo disk,
        IReadOnlyList<PartitionInfo> partitions,
        IProcessRunner runner,
        IActivityLog log,
        char? knownWindowsDrive = null,
        CancellationToken ct = default,
        IOfflineSystemHiveReader? hiveReader = null)
    {
        var report = new BootabilityAuditReport
        {
            DiskNumber = disk.Number,
            PartitionStyle = string.IsNullOrWhiteSpace(disk.PartitionStyle) ? "Unknown" : disk.PartitionStyle
        };

        if (disk.IsRaw || partitions.Count == 0)
        {
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Fail,
                Code = "NoPartitions",
                Message = "The target disk has no readable partition layout after the operation.",
                Remediation = "Review the operation log and rerun restore/clone before attempting boot repair."
            });
            FinalizeReport(report);
            return report;
        }

        var windowsDrive = await FindWindowsDriveAsync(partitions, runner, log, knownWindowsDrive, ct);
        report.WindowsDriveLetter = windowsDrive;
        report.WindowsDetected = windowsDrive.HasValue;

        var isGpt = disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase);
        var isMbr = disk.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase);
        if (!isGpt && !isMbr)
        {
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Fail,
                Code = "UnsupportedPartitionStyle",
                Message = $"Unsupported partition style for Windows boot audit: {report.PartitionStyle}.",
                Remediation = "Convert or initialize the disk as GPT or MBR before expecting Windows bootability."
            });
        }

        var systemPartition = isGpt
            ? FindGptSystemPartition(partitions)
            : FindMbrSystemPartition(partitions);
        report.SystemPartitionFound = systemPartition is not null;
        report.SystemPartitionDriveLetter = systemPartition?.DriveLetter;

        if (windowsDrive is not { } detectedWindowsDrive)
        {
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Warning,
                Code = "NoWindowsInstall",
                Message = "No Windows installation was detected on the target disk.",
                Remediation = "If this was a data-only image or clone, no boot repair is required."
            });
            FinalizeReport(report);
            return report;
        }

        if (systemPartition is null)
        {
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Fail,
                Code = isGpt ? "MissingEfiSystemPartition" : "MissingActiveSystemPartition",
                Message = isGpt
                    ? "No EFI/System partition was detected on the restored or cloned GPT disk."
                    : "No active/system partition was detected on the restored or cloned MBR disk.",
                Remediation = "Run boot repair to create or repair boot files after confirming the restored Windows volume."
            });
        }
        else
        {
            var bcdFound = await CheckBcdStoreAsync(systemPartition, detectedWindowsDrive, isGpt, runner, log, ct);
            report.BcdStoreFound = bcdFound == true;
            if (bcdFound != true)
            {
                report.Issues.Add(new BootabilityAuditIssue
                {
                    Severity = bcdFound == false ? BootabilityAuditStatus.Fail : BootabilityAuditStatus.Warning,
                    Code = "BcdStoreMissing",
                    Message = bcdFound == false
                        ? "Boot Configuration Data was not found on the detected system partition."
                        : "A system partition exists, but it has no drive letter so BCD files could not be inspected.",
                    Remediation = "Use boot repair to run bcdboot with the detected Windows volume and system partition."
                });
            }

            if (isGpt)
                await CheckEspSpaceAsync(report, systemPartition, runner, log, ct);
        }

        if (isMbr && LegacyBiosBoot.StartsWindowsFrom(await LegacyBiosBoot.ReadAsync(runner, log, ct), detectedWindowsDrive))
        {
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Warning,
                Code = "LegacyBiosBoot",
                Message = CoreStrings.English("LegacyBiosBootReason", disk.Number),
                MessageDisplay = LegacyBiosBoot.Reason(disk.Number),
                Remediation = CoreStrings.English("LegacyBiosBootFix"),
                RemediationDisplay = CoreStrings.Get("LegacyBiosBootFix")
            });
        }

        var winReInfo = await CheckWinReAsync(report, detectedWindowsDrive, runner, log, ct);
        if (winReInfo is not null && IsRunningWindows(detectedWindowsDrive))
            await CheckWinReSpaceAsync(report, winReInfo, partitions, detectedWindowsDrive, runner, log, ct);
        if (isGpt)
            await CheckSecureBootAsync(report, runner, log, ct);
        if (hiveReader is not null)
            CheckOfflineSystemHive(report, disk, partitions, detectedWindowsDrive, hiveReader, log);
        report.SuggestedBootRepairPlan = BuildBootRepairPlan(report, isGpt, isMbr);
        FinalizeReport(report);
        return report;
    }

    /// <summary>The in-box driver Windows needs loaded at boot to start from each bus.</summary>
    internal static readonly IReadOnlyDictionary<string, string> BootStorageDrivers =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["NVMe"] = "stornvme",
            ["SATA"] = "storahci"
        };

    private const string OfflineHiveMount = @"HKLM\PP_OFFLINE";

    /// <summary>
    /// Two reasons a copy won't start that only its registry shows: the storage driver for the disk's bus not
    /// loading at boot (INACCESSIBLE_BOOT_DEVICE), and MountedDevices still giving C: to the partition it was
    /// copied from. The findings say what to change and how; the audit itself changes nothing.
    /// </summary>
    internal static void CheckOfflineSystemHive(BootabilityAuditReport report, DiskInfo disk,
        IReadOnlyList<PartitionInfo> partitions, char windowsDrive, IOfflineSystemHiveReader hiveReader, IActivityLog log)
    {
        windowsDrive = char.ToUpperInvariant(windowsDrive);
        // The running Windows holds its hive open and is plainly starting from where it is.
        if (IsRunningWindows(windowsDrive))
            return;

        // In a USB enclosure the disk's final bus is unknown, so both are checked and reported as notes.
        var onUsb = disk.BusType.Equals("USB", StringComparison.OrdinalIgnoreCase);
        List<string> drivers = onUsb
            ? BootStorageDrivers.Values.ToList()
            : BootStorageDrivers.TryGetValue(disk.BusType, out var driverForBus) ? [driverForBus] : [];

        OfflineSystemHiveFacts facts;
        try
        {
            facts = hiveReader.Read(windowsDrive, drivers, log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
                                       or System.Security.SecurityException or ArgumentException)
        {
            log.Log($"Offline SYSTEM hive on {windowsDrive}: not read ({ex.Message}).");
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Note,
                Code = "OfflineHiveUnreadable",
                Message = CoreStrings.English("BootAuditHiveUnreadable", windowsDrive, ex.Message),
                MessageDisplay = CoreStrings.Format("BootAuditHiveUnreadable", windowsDrive, ex.Message)
            });
            return;
        }

        var hivePath = $@"{windowsDrive}:\Windows\System32\config\SYSTEM";
        foreach (var driver in facts.Drivers.Where(d => !d.LoadsAtBoot))
        {
            var bus = BootStorageDrivers.First(pair => pair.Value.Equals(driver.Driver, StringComparison.OrdinalIgnoreCase)).Key;
            var value = $"Start = {(driver.Start?.ToString(CultureInfo.InvariantCulture) ?? "missing")}" +
                string.Concat(driver.StartOverrides.Where(o => o.Value != 0).Select(o => $", StartOverride {o.Key} = {o.Value}"));
            var service = $@"{OfflineHiveMount}\{facts.ControlSet}\Services\{driver.Driver}";
            var commands = new List<string>
            {
                $"reg load {OfflineHiveMount} {hivePath}",
                $"reg add {service} /v Start /t REG_DWORD /d 0 /f"
            };
            if (driver.StartOverrides.Values.Any(v => v != 0))
                commands.Add($@"reg delete {service}\StartOverride /f");
            commands.Add($"reg unload {OfflineHiveMount}");
            var fix = string.Join("\n", commands);
            var reasonKey = onUsb ? "BootAuditDriverReasonUsb" : "BootAuditDriverReason";

            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = onUsb ? BootabilityAuditStatus.Note : BootabilityAuditStatus.Warning,
                Code = "StorageDriverNotBootStart",
                Message = CoreStrings.English(reasonKey, driver.Driver, bus, value),
                MessageDisplay = CoreStrings.Format(reasonKey, driver.Driver, bus, value),
                Remediation = CoreStrings.English("BootAuditDriverFix", fix),
                RemediationDisplay = CoreStrings.Format("BootAuditDriverFix", fix)
            });
        }

        var windowsPartition = partitions.FirstOrDefault(p =>
            p.DriveLetter is { } letter && char.ToUpperInvariant(letter) == windowsDrive);
        if (facts.SystemDriveMapping is { } mapping && windowsPartition is not null &&
            MountedDeviceValue.IsPartitionMapping(mapping) &&
            MountedDeviceValue.For(disk, windowsPartition) is { } expected &&
            !mapping.AsSpan().SequenceEqual(expected))
        {
            var fix = string.Join("\n",
                $"reg load {OfflineHiveMount} {hivePath}",
                $@"reg add {OfflineHiveMount}\MountedDevices /v \DosDevices\C: /t REG_BINARY /d {Convert.ToHexString(expected)} /f",
                $"reg unload {OfflineHiveMount}");
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Warning,
                Code = "StaleSystemDriveMapping",
                Message = CoreStrings.English("BootAuditStaleMappingReason",
                    MountedDeviceValue.Describe(mapping, english: true), MountedDeviceValue.Describe(expected, english: true)),
                MessageDisplay = CoreStrings.Format("BootAuditStaleMappingReason",
                    MountedDeviceValue.Describe(mapping), MountedDeviceValue.Describe(expected)),
                Remediation = CoreStrings.English("BootAuditStaleMappingFix", fix),
                RemediationDisplay = CoreStrings.Format("BootAuditStaleMappingFix", fix)
            });
        }
    }

    private static async Task<char?> FindWindowsDriveAsync(
        IReadOnlyList<PartitionInfo> partitions,
        IProcessRunner runner,
        IActivityLog log,
        char? knownWindowsDrive,
        CancellationToken ct)
    {
        if (knownWindowsDrive.HasValue &&
            await LooksLikeWindowsInstallAsync(char.ToUpperInvariant(knownWindowsDrive.Value), runner, log, ct))
            return char.ToUpperInvariant(knownWindowsDrive.Value);

        foreach (var letter in partitions
                     .Where(p => p.DriveLetter.HasValue)
                     .Select(p => char.ToUpperInvariant(p.DriveLetter!.Value))
                     .Distinct()
                     .OrderBy(c => c))
        {
            if (await LooksLikeWindowsInstallAsync(letter, runner, log, ct))
                return letter;
        }

        return null;
    }

    /// <summary>
    /// True when one of the partitions' drive letters holds a Windows installation (the same SYSTEM hive test
    /// the audit uses). Clone and restore summaries use it to add the one-PC-or-Sysprep line.
    /// </summary>
    public static async Task<bool> HoldsWindowsAsync(
        IReadOnlyList<PartitionInfo> partitions,
        IProcessRunner runner,
        IActivityLog log,
        CancellationToken ct = default) =>
        await FindWindowsDriveAsync(partitions, runner, log, null, ct) is not null;

    private static Task<bool> LooksLikeWindowsInstallAsync(char driveLetter, IProcessRunner runner, IActivityLog log, CancellationToken ct) =>
        TestPathAsync($@"{driveLetter}:\Windows\System32\Config\SYSTEM", runner, log, ct);

    private static PartitionInfo? FindGptSystemPartition(IReadOnlyList<PartitionInfo> partitions) =>
        partitions.FirstOrDefault(p =>
            p.IsSystem ||
            p.Type.Contains("System", StringComparison.OrdinalIgnoreCase) ||
            p.Label.Contains("EFI", StringComparison.OrdinalIgnoreCase) ||
            (p.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase) &&
             p.Size > 0 &&
             p.Size <= 1024L * 1024 * 1024));

    private static PartitionInfo? FindMbrSystemPartition(IReadOnlyList<PartitionInfo> partitions) =>
        partitions.FirstOrDefault(p => p.IsActive || p.IsSystem || p.IsBoot);

    /// <summary>
    /// Checks for the BCD store on a system partition that has no drive letter, through its volume GUID path.
    /// Prints "true" or "false", or "unknown" when the volume's root can't be opened (not elevated).
    /// </summary>
    public static string BuildUnletteredBcdQuery(int diskNumber, int partitionNumber, bool isGpt) =>
        $"$v = Get-Partition -DiskNumber {diskNumber} -PartitionNumber {partitionNumber} -ErrorAction SilentlyContinue | Get-Volume -ErrorAction SilentlyContinue; " +
        "if (-not $v -or -not $v.Path -or -not (Test-Path -LiteralPath $v.Path)) { 'unknown' } " +
        $"elseif (Test-Path -LiteralPath ($v.Path + '{(isGpt ? @"EFI\Microsoft\Boot\BCD" : @"Boot\BCD")}')) {{ 'true' }} else {{ 'false' }}";

    /// <returns>True when the BCD store is there, false when it's missing, null when it couldn't be checked.</returns>
    private static async Task<bool?> CheckBcdStoreAsync(
        PartitionInfo systemPartition,
        char windowsDrive,
        bool isGpt,
        IProcessRunner runner,
        IActivityLog log,
        CancellationToken ct)
    {
        if (systemPartition.DriveLetter is not { } systemLetter)
        {
            try
            {
                var answer = (await runner.RunPowerShellAsync(
                    BuildUnletteredBcdQuery(systemPartition.DiskNumber, systemPartition.PartitionNumber, isGpt), log, ct)).Trim();
                return answer.Equals("true", StringComparison.OrdinalIgnoreCase) ? true
                    : answer.Equals("false", StringComparison.OrdinalIgnoreCase) ? false
                    : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.Log($"The system partition's BCD store couldn't be checked without a drive letter: {ex.Message}");
                return null;
            }
        }

        var path = isGpt
            ? $@"{char.ToUpperInvariant(systemLetter)}:\EFI\Microsoft\Boot\BCD"
            : $@"{char.ToUpperInvariant(systemLetter)}:\Boot\BCD";

        if (await TestPathAsync(path, runner, log, ct))
            return true;

        return !isGpt && systemLetter == windowsDrive &&
               await TestPathAsync($@"{windowsDrive}:\Boot\BCD", runner, log, ct);
    }

    /// <summary>Records Windows RE's status. Returns reagentc's output when Windows RE is enabled, else null.</summary>
    private static async Task<string?> CheckWinReAsync(
        BootabilityAuditReport report,
        char windowsDrive,
        IProcessRunner runner,
        IActivityLog log,
        CancellationToken ct)
    {
        try
        {
            var output = await runner.RunExeAsync(
                "reagentc",
                $@"/info /target {windowsDrive}:\Windows",
                log,
                ignoreStderrOnSuccess: true,
                ct: ct);
            if (output.Contains("Enabled", StringComparison.OrdinalIgnoreCase))
            {
                report.WinReStatus = "Enabled";
                return output;
            }

            if (output.Contains("Disabled", StringComparison.OrdinalIgnoreCase))
            {
                report.WinReStatus = "Disabled";
                report.Issues.Add(new BootabilityAuditIssue
                {
                    Severity = BootabilityAuditStatus.Warning,
                    Code = "WinReDisabled",
                    Message = "Windows Recovery Environment is disabled for the detected Windows installation.",
                    Remediation = $@"After confirming bootability, run reagentc /enable /osguid or repair WinRE for {windowsDrive}:\Windows."
                });
                return null;
            }

            report.WinReStatus = "Unknown";
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Warning,
                Code = "WinReUnknown",
                Message = "Windows Recovery Environment status could not be determined from reagentc output.",
                Remediation = $@"Run reagentc /info /target {windowsDrive}:\Windows manually from an elevated shell."
            });
        }
        catch (Exception ex)
        {
            report.WinReStatus = "Unavailable";
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Warning,
                Code = "WinReCheckFailed",
                Message = $"Windows Recovery Environment status could not be checked: {ex.Message}",
                Remediation = $@"Run reagentc /info /target {windowsDrive}:\Windows after the disk is online."
            });
        }
        return null;
    }

    /// <summary>The Windows this process runs on, whose drive letter is the one in its system folder.</summary>
    internal static bool IsRunningWindows(char drive) =>
        Path.GetPathRoot(Environment.SystemDirectory) is { Length: > 0 } systemRoot &&
        char.ToUpperInvariant(systemRoot[0]) == char.ToUpperInvariant(drive);

    /// <summary>KB5028997: the Recovery partition needs 250 MB free for the update that services Windows RE.</summary>
    internal const long WinReLowFreeBytes = WinReWorkflowService.MakeRoomBytes;

    /// <summary>Size and free space of a partition's volume, reached without a drive letter. Prints one line of JSON.</summary>
    public static string BuildRecoverySpaceQuery(int diskNumber, int partitionNumber) =>
        $"$ErrorActionPreference = 'Stop'; " +
        $"$v = Get-Partition -DiskNumber {diskNumber} -PartitionNumber {partitionNumber} | Get-Volume; " +
        "ConvertTo-Json -InputObject @{ Size = [long]$v.Size; Free = [long]$v.SizeRemaining } -Compress";

    /// <summary>
    /// Windows rebuilds Windows RE from the serviced system files on updates, so the space it needs can grow
    /// after the partition was made big enough. Reads how full the Recovery partition is and warns before an
    /// update fails for lack of room. Windows RE kept on the Windows partition itself has nothing to report.
    /// </summary>
    private static async Task CheckWinReSpaceAsync(BootabilityAuditReport report, string reagentcInfo,
        IReadOnlyList<PartitionInfo> partitions, char windowsDrive, IProcessRunner runner, IActivityLog log, CancellationToken ct)
    {
        if (WinReWorkflowService.ParseLocation(reagentcInfo) is not { } location)
            return;
        var windows = partitions.FirstOrDefault(p =>
            p.DriveLetter is { } letter && char.ToUpperInvariant(letter) == char.ToUpperInvariant(windowsDrive));
        if (windows is not null && windows.DiskNumber == location.Disk && windows.PartitionNumber == location.Partition)
            return;

        long size, free;
        try
        {
            var output = await runner.RunPowerShellAsync(BuildRecoverySpaceQuery(location.Disk, location.Partition), log, ct);
            using var doc = System.Text.Json.JsonDocument.Parse(output.Trim());
            size = doc.RootElement.GetProperty("Size").GetInt64();
            free = doc.RootElement.GetProperty("Free").GetInt64();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Log($"Windows RE partition space couldn't be read: {ex.Message}");
            return;
        }
        if (size <= 0)
            return;

        var recovery = partitions.FirstOrDefault(p => p.DiskNumber == location.Disk && p.PartitionNumber == location.Partition);
        report.WinReLocation = location;
        report.WinReSizeBytes = recovery is { Size: > 0 } ? recovery.Size : size;
        report.WinReFreeBytes = free;
        log.Log($"Windows RE partition: Disk {location.Disk} partition {location.Partition}, {SizeUtil.Format(free)} free of {SizeUtil.Format(size)}.");

        if (free >= WinReLowFreeBytes)
            return;
        var freeText = SizeUtil.Format(free);
        report.Issues.Add(new BootabilityAuditIssue
        {
            Severity = BootabilityAuditStatus.Warning,
            Code = "WinReLowFreeSpace",
            Message = CoreStrings.English("BootAuditWinReLowFree", freeText),
            MessageDisplay = CoreStrings.Format("BootAuditWinReLowFree", freeText),
            Remediation = CoreStrings.English("BootAuditWinReLowFreeFix", location.Disk, location.Partition),
            RemediationDisplay = CoreStrings.Format("BootAuditWinReLowFreeFix", location.Disk, location.Partition)
        });
    }

    /// <summary>
    /// Records the Secure Boot values, and warns once the firmware refuses boot files signed with the
    /// 2011 certificate. Nothing here changes the firmware or the disk.
    /// </summary>
    private static async Task CheckSecureBootAsync(
        BootabilityAuditReport report, IProcessRunner runner, IActivityLog log, CancellationToken ct)
    {
        var state = await SecureBootService.ReadAsync(runner, log, ct);
        report.SecureBoot = state;
        log.Log(SecureBootService.FormatLine(state, localized: false));

        if (!state.BlocksPca2011BootFiles)
            return;

        report.Issues.Add(new BootabilityAuditIssue
        {
            Severity = BootabilityAuditStatus.Warning,
            Code = "Pca2011Revoked",
            Message = CoreStrings.English("BootAuditPca2011Revoked"),
            MessageDisplay = CoreStrings.Get("BootAuditPca2011Revoked"),
            Remediation = CoreStrings.English("BootAuditPca2011RevokedFix"),
            RemediationDisplay = CoreStrings.Get("BootAuditPca2011RevokedFix")
        });
    }

    /// <summary>Windows' known issue: updates fail on an EFI System Partition with 10 MB or less free.</summary>
    internal const long EspLowFreeBytes = 10L * 1024 * 1024;

    /// <summary>Microsoft's minimum size for the system partition.</summary>
    internal const long EspRecommendedBytes = 200L * 1024 * 1024;

    /// <summary>
    /// Reads the size and free space of the partition's volume and the sizes of the top-level folders under
    /// \EFI. The volume is reached through its GUID path, so an EFI partition without a letter works too.
    /// Prints one line of JSON.
    /// </summary>
    public static string BuildEspSpaceQuery(int diskNumber, int partitionNumber) =>
        $"$ErrorActionPreference = 'Stop'; " +
        $"$v = Get-Partition -DiskNumber {diskNumber} -PartitionNumber {partitionNumber} | Get-Volume; " +
        "$folders = @(); " +
        "try { foreach ($d in Get-ChildItem -LiteralPath ($v.Path + 'EFI') -Directory -Force) { " +
        "$sum = (Get-ChildItem -LiteralPath $d.FullName -Recurse -File -Force | Measure-Object -Property Length -Sum).Sum; " +
        "$folders += @{ Name = $d.Name; Bytes = [long]$sum } } } catch { } " +
        "ConvertTo-Json -InputObject @{ Size = [long]$v.Size; Free = [long]$v.SizeRemaining; Folders = $folders } -Depth 4 -Compress";

    private static async Task CheckEspSpaceAsync(
        BootabilityAuditReport report, PartitionInfo esp, IProcessRunner runner, IActivityLog log, CancellationToken ct)
    {
        long size, free;
        var folders = new List<EspFolderUsage>();
        try
        {
            var output = await runner.RunPowerShellAsync(BuildEspSpaceQuery(esp.DiskNumber, esp.PartitionNumber), log, ct);
            using var doc = System.Text.Json.JsonDocument.Parse(output.Trim());
            var root = doc.RootElement;
            size = root.GetProperty("Size").GetInt64();
            free = root.GetProperty("Free").GetInt64();
            if (root.TryGetProperty("Folders", out var list))
            {
                var items = list.ValueKind == System.Text.Json.JsonValueKind.Array ? list.EnumerateArray().ToList() : [list];
                folders.AddRange(items
                    .Where(item => item.ValueKind == System.Text.Json.JsonValueKind.Object)
                    .Select(item => new EspFolderUsage(item.GetProperty("Name").GetString() ?? "", item.GetProperty("Bytes").GetInt64())));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Log($"EFI System Partition space couldn't be read: {ex.Message}");
            return;
        }

        if (size <= 0)
            return;

        // The partition's own size: that's what Microsoft's minimum is about, and it's a little more than
        // the file system inside it reports.
        var partitionSize = esp.Size > 0 ? esp.Size : size;
        report.EspSizeBytes = partitionSize;
        report.EspFreeBytes = free;
        report.EspFolders = folders.OrderByDescending(folder => folder.Bytes).ToList();

        var freeText = SizeUtil.Format(free);
        if (free <= EspLowFreeBytes)
        {
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Warning,
                Code = "EspLowFreeSpace",
                Message = CoreStrings.English("BootAuditEspLowFree", freeText),
                MessageDisplay = CoreStrings.Format("BootAuditEspLowFree", freeText),
                Remediation = CoreStrings.English("BootAuditEspLowFreeFix"),
                RemediationDisplay = CoreStrings.Get("BootAuditEspLowFreeFix")
            });
        }

        if (partitionSize < EspRecommendedBytes)
        {
            var sizeText = SizeUtil.Format(partitionSize);
            report.Issues.Add(new BootabilityAuditIssue
            {
                Severity = BootabilityAuditStatus.Note,
                Code = "EspBelowRecommendedSize",
                Message = CoreStrings.English("BootAuditEspSmall", sizeText),
                MessageDisplay = CoreStrings.Format("BootAuditEspSmall", sizeText),
                Remediation = CoreStrings.English("BootAuditEspSmallFix"),
                RemediationDisplay = CoreStrings.Get("BootAuditEspSmallFix")
            });
        }
    }

    private static async Task<bool> TestPathAsync(string path, IProcessRunner runner, IActivityLog log, CancellationToken ct)
    {
        var escaped = ProcessRunner.EscapePowerShellString(path);
        var output = await runner.RunPowerShellAsync(
            $"if (Test-Path -LiteralPath {escaped}) {{ 'true' }} else {{ 'false' }}",
            log,
            ct);
        return output.Contains("true", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildBootRepairPlan(BootabilityAuditReport report, bool isGpt, bool isMbr)
    {
        if (!report.WindowsDetected || report.WindowsDriveLetter is not { } windowsDrive)
            return "";

        if (isGpt)
        {
            var systemTarget = report.SystemPartitionDriveLetter.HasValue
                ? $"{char.ToUpperInvariant(report.SystemPartitionDriveLetter.Value)}:"
                : "<temporary EFI letter>:";
            // The 2023-signed boot files, when this PC's firmware trusts them. Boot repair makes the same choice.
            var bootEx = report.SecureBoot?.WindowsUefiCa2023InDb == true ? " /bootex" : "";
            return $@"1. Assign a temporary drive letter to the EFI System Partition if it does not already have one.
2. Run: bcdboot {windowsDrive}:\Windows /s {systemTarget} /f UEFI{bootEx}
3. Run: reagentc /info /target {windowsDrive}:\Windows and repair or enable WinRE if needed.
4. Remove any temporary EFI drive letter after verification.";
        }

        if (isMbr)
        {
            var systemTarget = report.SystemPartitionDriveLetter ?? windowsDrive;
            var plan = $@"1. Ensure partition {systemTarget}: is marked active if this disk boots in BIOS mode.
2. Run: bcdboot {windowsDrive}:\Windows /s {systemTarget}: /f BIOS
3. Run: reagentc /info /target {windowsDrive}:\Windows and repair or enable WinRE if needed.";
            return report.Issues.Any(i => i.Code == "LegacyBiosBoot")
                ? plan + Environment.NewLine + "4. Before the next Windows feature update: " + CoreStrings.English("LegacyBiosBootFix")
                : plan;
        }

        return $@"Run bcdboot {windowsDrive}:\Windows only after converting the target disk to GPT or MBR and creating an appropriate system partition.";
    }

    private static void FinalizeReport(BootabilityAuditReport report)
    {
        report.Status = report.Issues.Any(i => i.Severity == BootabilityAuditStatus.Fail)
            ? BootabilityAuditStatus.Fail
            : report.Issues.Any(i => i.Severity == BootabilityAuditStatus.Warning)
                ? BootabilityAuditStatus.Warning
                : BootabilityAuditStatus.Pass;
    }
}
