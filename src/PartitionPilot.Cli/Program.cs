using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PartitionPilot;
using PartitionPilot.Cli;

var log = new ConsoleLog();
var runner = new ProcessRunner();
var wmi = new WmiDiskService(runner, log);

if (args.Length == 0)
{
    PrintUsage();
    return 0;
}

var command = args[0].ToLowerInvariant();
var json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);

// Plain output follows the Windows display language, like the confirmations. JSON is for scripts, so every
// value in it (disk names, identity text, error messages, size text such as "465.66 GB") reads the same
// whatever language and number format Windows uses.
if (json)
{
    CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
    CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
    CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
}

try
{
    return command switch
    {
        "disks" => await ListDisksAsync(),
        "partitions" => await ListPartitionsAsync(),
        "volumes" => await ListVolumesAsync(),
        "smart" => await ShowSmartAsync(),
        "smart-history" => await ShowSmartHistoryAsync(),
        "smart-trends" => await ShowSmartTrendsAsync(),
        "health" => await ShowHealthAsync(),
        "alignment" => await ShowAlignmentAsync(),
        "snapshot" => await CaptureSnapshotAsync(),
        "diagnostics" or "diag" => await RunDiagnosticsAsync(),
        "boot-audit" => await BootAuditAsync(),
        "mbr2gpt" => await Mbr2GptValidateAsync(),
        "plan" => await PlanOperationAsync(),
        "recovery-scan" => await RecoveryScanAsync(),
        "benchmark" => await RunBenchmarkAsync(),
        "temperature" or "temp" => await ShowTemperatureAsync(),
        "apply-layout" => await ApplyLayoutAsync(),
        "restore-snapshot" => await RestoreSnapshotAsync(),
        "shrink-blockers" => await ShrinkBlockersAsync(),
        "clone" => await CloneAsync(),
        "wipe" => await WipeAsync(),
        "surface-scan" => await SurfaceScanAsync(),
        "capacity-check" => await CapacityCheckAsync(),
        "move-partition" => await MovePartitionAsync(),
        "image" => await ImageAsync(),
        "release-manifest" => await ReleaseManifestAsync(),
        "rescue-profile" => await RescueProfileAsync(),
        "rescue-media" => await RescueMediaAsync(),
        "export-strings" => ExportStrings(),
        "version" => ShowVersion(),
        "help" or "--help" or "-h" => PrintUsage(),
        _ => PrintUnknown(command)
    };
}
catch (Exception ex)
{
    return CliError.Failed(json, $"Error: {ex.Message}");
}

int PrintUsage()
{
    Console.WriteLine($"PartitionPilot CLI v{UpdateService.GetCurrentVersion()}");
    Console.WriteLine();
    Console.WriteLine("Usage: pp <command> [options]");
    Console.WriteLine();
    Console.WriteLine("Commands:");
    Console.WriteLine("  disks                     List physical disks");
    Console.WriteLine("  partitions [--disk N]     List partitions (all disks or specific disk)");
    Console.WriteLine("  volumes                   List volumes with drive letters");
    Console.WriteLine("  smart --disk N            Show SMART data for a physical disk");
    Console.WriteLine("  smart-history --disk N    Show SMART history readings");
    Console.WriteLine("  smart-trends --disk N     Show SMART trend analysis");
    Console.WriteLine("  health                    Show health status for all physical disks");
    Console.WriteLine("  alignment                 Check 4K alignment for all partitions");
    Console.WriteLine("  temperature               Show current disk temperatures");
    Console.WriteLine("  benchmark --drive C       Run DiskSpd benchmark on a drive");
    Console.WriteLine("  snapshot --disk N         Capture partition layout snapshot to JSON");
    Console.WriteLine("  diagnostics [--rescue]    Check environment prerequisites");
    Console.WriteLine("  boot-audit --disk N [--windows C]");
    Console.WriteLine("                            Audit Windows bootability and print a repair plan");
    Console.WriteLine("  mbr2gpt --disk N          Check whether MBR2GPT can convert a disk, and why not (read-only)");
    Console.WriteLine("  plan <op> [args]          Preview a partition operation (add --apply to execute)");
    Console.WriteLine("  recovery-scan --disk N [--mode fast|deep] [--state path] [--files]");
    Console.WriteLine("                            Scan for lost partition signatures (read-only)");
    Console.WriteLine("  apply-layout --file F --disk N  Apply a partition layout spec (add --apply, --replace to recreate)");
    Console.WriteLine("  restore-snapshot --file F --disk N");
    Console.WriteLine("                            Rebuild a disk's partition table from a snapshot (add --apply)");
    Console.WriteLine("  shrink-blockers --drive C Explain what is limiting how far a volume can shrink");
    Console.WriteLine("  clone --source N --dest N [--rescue [--map FILE]] [--no-verify]");
    Console.WriteLine("                            Sector-clone one disk onto another (add --apply)");
    Console.WriteLine("                            --map keeps a ddrescue map file; run again with it to carry on");
    Console.WriteLine("  clone --source N --dest N --to-smaller");
    Console.WriteLine("                            Clone a GPT disk onto a smaller one (add --apply); the source is only read");
    Console.WriteLine("                            NTFS volumes that don't fit are copied file by file onto smaller ones");
    Console.WriteLine("  wipe --disk N [--passes 1-7] [--report PATH]");
    Console.WriteLine("                            Overwrite every sector and read the disk back (add --apply)");
    Console.WriteLine("  wipe --disk N --verify-only");
    Console.WriteLine("                            Read a disk and count the bytes that aren't zero (read-only)");
    Console.WriteLine("  wipe --disk N --sanitize block|crypto [--report PATH]");
    Console.WriteLine("                            Have an NVMe drive erase itself and report its status (add --apply)");
    Console.WriteLine("                            --report saves a JSON erase report and an HTML copy beside it");
    Console.WriteLine("  surface-scan --disk N | --volume X [--slow-ms 500]");
    Console.WriteLine("                            Read every block and list unreadable sectors and slow reads (read-only)");
    Console.WriteLine("  capacity-check --disk N   Check whether a USB stick or memory card holds what it reports (add --apply)");
    Console.WriteLine("  capacity-check --disk N --restore FILE");
    Console.WriteLine("                            Put back the blocks an interrupted check saved (add --apply)");
    Console.WriteLine("  move-partition --disk N --partition P --start-mb M");
    Console.WriteLine("                            Move a partition to start M megabytes into the same disk (add --apply)");
    Console.WriteLine("  move-partition --disk N --resume");
    Console.WriteLine("                            Finish a move that a crash or Ctrl+C stopped (add --apply)");
    Console.WriteLine("  image create --drive X --output FILE.wim|FILE.vhdx [--encrypt] [--allow-live]");
    Console.WriteLine("                            Capture a volume to an image through a shadow copy");
    Console.WriteLine("  image restore --image FILE --disk N");
    Console.WriteLine("                            Replace everything on a disk with an image (add --apply)");
    Console.WriteLine("  release-manifest --artifacts DIR [--cert-thumbprint THUMB]");
    Console.WriteLine("                            Create SHA256SUMS and signing status manifest");
    Console.WriteLine("  rescue-profile --output DIR [--source DIR]");
    Console.WriteLine("                            Create a portable WinPE rescue folder");
    Console.WriteLine("  rescue-media --output FILE.iso [--source DIR] [--signing-2011]");
    Console.WriteLine("                            Build a bootable WinPE ISO that starts into pp (needs the Windows ADK)");
    Console.WriteLine("  export-strings [--output FILE]");
    Console.WriteLine("                            Write every English text as JSON, to start a file in the Languages folder");
    Console.WriteLine("  version                   Show version");
    Console.WriteLine();
    Console.WriteLine("Plan operations:");
    Console.WriteLine("  plan delete --disk N --partition P");
    Console.WriteLine("  plan format --disk N --partition P --fs NTFS [--label Name]");
    Console.WriteLine("  plan change-letter --disk N --partition P --letter X");
    Console.WriteLine("  plan create --disk N --size 50GB [--fs NTFS] [--label Name]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  --json                    Output as JSON");
    Console.WriteLine("  --disk N                  Target disk number");
    return 0;
}

int PrintUnknown(string cmd)
{
    return new CliError("usage", $"Unknown command: {cmd}", "Run 'pp help' for usage.").Report(json, CliExit.UsageError);
}

int? ParseDiskArg()
{
    var idx = Array.FindIndex(args, a => a.Equals("--disk", StringComparison.OrdinalIgnoreCase));
    if (idx < 0 || idx + 1 >= args.Length) return null;
    return int.TryParse(args[idx + 1], out var n) ? n : null;
}

static object DiskJson(DiskInfo d) => new
{
    d.Number,
    d.FriendlyName,
    d.Size,
    SizeText = SizeUtil.Format(d.Size),
    d.PartitionStyle,
    d.NumberOfPartitions,
    d.StoragePoolName,
    d.UniqueId,
    d.SerialNumber,
    d.Path,
    d.BusType,
    d.Location,
    DiskIdentity = d.ToIdentitySnapshot()
};

static void PrintTargetIdentity(DiskInfo disk)
{
    Console.WriteLine($"Target: {disk.DisplayText}");
    Console.WriteLine($"        {disk.IdentitySummary}");
}

static bool ValidateExpectedDiskIdentity(PartitionLayoutSpec spec, DiskInfo disk)
{
    if (spec.TargetDisk is null)
        return true;

    if (spec.TargetDisk.Matches(disk, out var mismatch))
        return true;

    Console.Error.WriteLine($"Target disk identity mismatch: {mismatch}");
    return false;
}

async Task<int> ListDisksAsync()
{
    var disks = await wmi.GetDisksAsync();
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(disks.Select(DiskJson), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.WriteLine($"{"Disk",-6} {"Name",-36} {"Size",-12} {"Style",-6} {"Parts",-6} Pool");
    Console.WriteLine(new string('-', 80));
    foreach (var d in disks)
    {
        Console.WriteLine($"{d.Number,-6} {Trunc(d.FriendlyName, 36),-36} {SizeUtil.Format(d.Size),-12} {d.PartitionStyle,-6} {d.NumberOfPartitions,-6} {d.StoragePoolName}");
        Console.WriteLine($"       {d.IdentitySummary}");
    }
    return 0;
}

async Task<int> ListPartitionsAsync()
{
    var diskNum = ParseDiskArg();
    var disks = await wmi.GetDisksAsync();
    var targets = diskNum.HasValue ? disks.Where(d => d.Number == diskNum.Value).ToList() : disks;

    // Partitions carry no label, file system, free space or BitLocker state of their own; the
    // volumes and the BitLocker provider fill them in, as on the Partitions tab.
    var volumes = await wmi.GetVolumesAsync();
    var pageFileLetters = await wmi.GetPagefileLocationsAsync();
    var bitLocker = await wmi.GetBitLockerStatusAsync();
    async Task<List<PartitionInfo>> PartitionsOf(int diskNumber)
    {
        var list = await wmi.GetPartitionsAsync(diskNumber);
        WmiDiskService.EnrichPartitionsWithVolumes(list, volumes);
        foreach (var partition in list)
        {
            if (partition.DriveLetter is not { } letter)
                continue;
            partition.HasPagefile = pageFileLetters.Contains(letter);
            if (bitLocker.TryGetValue(letter, out var status))
                partition.EncryptionStatus = status;
        }
        return list;
    }

    if (json)
    {
        var result = new List<object>();
        foreach (var disk in targets)
        {
            var parts = await PartitionsOf(disk.Number);
            result.Add(new { Disk = disk.Number, disk.FriendlyName, DiskIdentity = disk.ToIdentitySnapshot(), Partitions = parts.Select(p => new
            {
                p.PartitionNumber, DriveLetter = p.DriveLetter?.ToString(), p.Label,
                p.Size, SizeText = SizeUtil.Format(p.Size), p.FreeSpace, p.FileSystem, p.Type, p.Details
            })});
        }
        Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    foreach (var disk in targets)
    {
        Console.WriteLine($"Disk {disk.Number}: {disk.FriendlyName} ({SizeUtil.Format(disk.Size)}, {disk.PartitionStyle})");
        Console.WriteLine($"  {disk.IdentitySummary}");
        var parts = await PartitionsOf(disk.Number);
        if (parts.Count == 0)
        {
            Console.WriteLine("  (no partitions)");
        }
        else
        {
            Console.WriteLine($"  {"#",-4} {"Letter",-8} {"Label",-20} {"Size",-12} {"Free",-12} {"FS",-8} {"Type",-14} Details");
            Console.WriteLine($"  {new string('-', 92)}");
            foreach (var p in parts)
            {
                Console.WriteLine($"  {p.PartitionNumber,-4} {p.LetterDisplay,-8} {Trunc(p.Label, 20),-20} {p.SizeText,-12} {p.FreeText,-12} {p.FileSystemDisplay,-8} {Trunc(p.Type, 14),-14} {p.Details}");
            }
        }
        Console.WriteLine();
    }
    return 0;
}

async Task<int> ListVolumesAsync()
{
    var volumes = await wmi.GetVolumesAsync();
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(volumes.Select(v => new
        {
            v.DriveLetter, Label = v.FileSystemLabel, FileSystem = v.FileSystemType,
            v.Size, SizeText = SizeUtil.Format(v.Size),
            FreeSpace = v.SizeRemaining, FreeText = SizeUtil.Format(v.SizeRemaining), v.DriveType
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.WriteLine($"{"Drive",-8} {"Label",-24} {"FS",-8} {"Size",-12} {"Free",-12} Type");
    Console.WriteLine(new string('-', 72));
    foreach (var v in volumes)
    {
        var letter = v.DriveLetter.HasValue ? $"{v.DriveLetter}:" : "-";
        Console.WriteLine($"{letter,-8} {Trunc(v.FileSystemLabel, 24),-24} {v.FileSystemType,-8} {SizeUtil.Format(v.Size),-12} {SizeUtil.Format(v.SizeRemaining),-12} {v.DriveType}");
    }
    return 0;
}

async Task<int> ShowSmartAsync()
{
    var diskNum = ParseDiskArg();
    var physicals = await wmi.GetPhysicalDisksAsync();

    var targets = diskNum.HasValue
        ? physicals.Where(p => p.DeviceId == diskNum.Value.ToString()).ToList()
        : physicals;

    if (targets.Count == 0)
        return CliError.NotFound(json, diskNum.HasValue ? $"No physical disk found with ID {diskNum.Value}." : "No physical disks found.");

    var results = new List<object>();
    foreach (var phys in targets)
    {
        var smart = await wmi.GetSmartDataAsync(phys.DeviceId);
        if (json)
        {
            results.Add(new
            {
                phys.DeviceId, phys.FriendlyName, phys.MediaType, phys.BusType,
                Health = smart?.Health.ToString() ?? "Unknown", smart?.HealthReason,
                MetadataVersion = smart?.MetadataVersion,
                smart?.Temperature, smart?.Wear, smart?.PowerOnHours,
                smart?.ReallocatedSectors, smart?.PendingSectors, smart?.PowerCycleCount,
                TotalWritten = smart?.TotalBytesWritten, TotalRead = smart?.TotalBytesRead,
                smart?.NvmeAvailableSpare, smart?.NvmeMediaErrors,
                smart?.NvmeUnsafeShutdowns, smart?.NvmeControllerBusyMinutes,
                smart?.NvmeErrorLogEntries, smart?.NvmeCriticalWarning,
                CriticalWarningFlags = smart?.CriticalWarningFlags,
                Advisories = smart?.Advisories.Select(a => new
                {
                    a.Source, a.Name, a.Severity, a.Detail, a.Recommendation, a.RawValue, a.MetadataVersion
                }),
                Attributes = smart?.AllAttributes.Select(a => new
                {
                    a.Id, a.Name, a.DisplayName, a.Current, a.Worst, a.RawValue,
                    a.AdvisorySeverity, a.AdvisoryText, a.Recommendation, a.MetadataVersion,
                    a.HasCuratedMetadata
                })
            });
            continue;
        }

        Console.WriteLine($"Disk {phys.DeviceId}: {phys.FriendlyName} ({phys.MediaType}, {phys.BusType})");
        if (smart == null)
        {
            Console.WriteLine("  SMART data not available.");
        }
        else
        {
            Console.WriteLine($"  Health:             {smart.Health} ({smart.HealthReason})");
            Console.WriteLine($"  SMART metadata:     {smart.MetadataVersion}");
            if (smart.Temperature.HasValue) Console.WriteLine($"  Temperature:        {smart.Temperature} C");
            if (smart.Wear.HasValue) Console.WriteLine($"  Wear:               {smart.Wear}%");
            if (smart.PowerOnHours.HasValue) Console.WriteLine($"  Power-On Hours:     {smart.PowerOnHours:N0}");
            if (smart.PowerCycleCount.HasValue) Console.WriteLine($"  Power Cycles:       {smart.PowerCycleCount:N0}");
            if (smart.ReallocatedSectors.HasValue) Console.WriteLine($"  Reallocated Sectors:{smart.ReallocatedSectors:N0}");
            if (smart.PendingSectors.HasValue) Console.WriteLine($"  Pending Sectors:    {smart.PendingSectors:N0}");
            if (smart.TotalBytesWritten.HasValue) Console.WriteLine($"  Total Written:      {SizeUtil.Format(smart.TotalBytesWritten.Value)}");
            if (smart.TotalBytesRead.HasValue) Console.WriteLine($"  Total Read:         {SizeUtil.Format(smart.TotalBytesRead.Value)}");
            if (smart.NvmeAvailableSpare.HasValue) Console.WriteLine($"  NVMe Spare:         {smart.NvmeAvailableSpare}%");
            if (smart.NvmeMediaErrors.HasValue) Console.WriteLine($"  NVMe Media Errors:  {smart.NvmeMediaErrors:N0}");
            if (smart.NvmeUnsafeShutdowns.HasValue) Console.WriteLine($"  Unsafe Shutdowns:   {smart.NvmeUnsafeShutdowns:N0}");
            if (smart.NvmeControllerBusyMinutes.HasValue) Console.WriteLine($"  Controller Busy:    {smart.NvmeControllerBusyMinutes:N0} min");
            if (smart.NvmeErrorLogEntries.HasValue) Console.WriteLine($"  Error Log Entries:  {smart.NvmeErrorLogEntries:N0}");
            if (smart.CriticalWarningFlags.Count > 0) Console.WriteLine($"  Critical Warning:   {string.Join(", ", smart.CriticalWarningFlags)}");

            if (smart.Advisories.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("  Advisories:");
                foreach (var advisory in smart.Advisories)
                {
                    var raw = advisory.RawValue.HasValue ? $" raw={advisory.RawValue:N0}" : "";
                    Console.WriteLine($"    [{advisory.Severity}] {advisory.Name}{raw}: {advisory.Detail}");
                    Console.WriteLine($"        {advisory.Recommendation}");
                }
            }

            if (smart.AllAttributes.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine($"  {"ID",-6} {"Attribute",-30} {"Severity",-10} {"Current",-10} {"Worst",-10} Raw");
                Console.WriteLine($"  {new string('-', 88)}");
                foreach (var a in smart.AllAttributes)
                {
                    Console.WriteLine($"  {a.Id,-6} {Trunc(a.DisplayName, 30),-30} {a.AdvisorySeverity,-10} {a.Current,-10} {a.Worst,-10} {a.RawDisplay}");
                }
            }
        }
        Console.WriteLine();
    }

    if (json) Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

async Task<int> ShowHealthAsync()
{
    var physicals = await wmi.GetPhysicalDisksAsync();
    if (json)
    {
        var results = new List<object>();
        foreach (var p in physicals)
        {
            var smart = await wmi.GetSmartDataAsync(p.DeviceId);
            results.Add(new
            {
                p.DeviceId, p.FriendlyName, p.MediaType, p.BusType, Size = SizeUtil.Format(p.Size),
                Health = smart?.Health.ToString() ?? "Unknown", Reason = smart?.HealthReason ?? "SMART unavailable"
            });
        }
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.WriteLine($"{"Disk",-6} {"Name",-30} {"Type",-6} {"Bus",-6} {"Size",-12} {"Health",-10} Reason");
    Console.WriteLine(new string('-', 90));
    foreach (var p in physicals)
    {
        var smart = await wmi.GetSmartDataAsync(p.DeviceId);
        var health = smart?.Health.ToString() ?? "Unknown";
        var reason = smart?.HealthReason ?? "SMART unavailable";
        Console.WriteLine($"{p.DeviceId,-6} {Trunc(p.FriendlyName, 30),-30} {p.MediaType,-6} {p.BusType,-6} {SizeUtil.Format(p.Size),-12} {health,-10} {reason}");
    }
    return 0;
}

async Task<int> ShowAlignmentAsync()
{
    var alignments = await wmi.GetAlignmentAuditAsync();
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(alignments, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.WriteLine($"{"Disk",-6} {"Part",-6} {"Letter",-8} {"Offset",-16} {"Aligned",-10} Status");
    Console.WriteLine(new string('-', 64));
    foreach (var a in alignments)
    {
        Console.WriteLine($"{a.DiskNumber,-6} {a.PartitionNumber,-6} {a.LetterDisplay,-8} {a.Offset,-16} {a.AlignedDisplay,-10} {a.Status}");
    }
    return 0;
}

async Task<int> CaptureSnapshotAsync()
{
    var diskNum = ParseDiskArg();
    if (!diskNum.HasValue)
        return CliError.Usage(json, "--disk N is required for snapshot command.");

    var backup = new PartitionTableBackup(wmi, log);
    await backup.SaveSnapshotAsync(diskNum.Value);

    var disks = await wmi.GetDisksAsync();
    var disk = disks.FirstOrDefault(d => d.Number == diskNum.Value);
    var parts = await wmi.GetPartitionsAsync(diskNum.Value);
    var snapshot = new
    {
        Timestamp = DateTime.UtcNow.ToString("o"),
        DiskNumber = diskNum.Value,
        DiskName = disk?.FriendlyName ?? "Unknown",
        DiskSize = disk?.Size ?? 0,
        PartitionStyle = disk?.PartitionStyle ?? "Unknown",
        DiskIdentity = disk?.ToIdentitySnapshot(),
        Partitions = parts.Select(p => new
        {
            p.PartitionNumber, DriveLetter = p.DriveLetter?.ToString(), p.Label,
            p.Size, p.Offset, p.Type, p.FileSystem
        })
    };
    Console.WriteLine(JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
    Console.Error.WriteLine($"Snapshot saved to: {PartitionTableBackup.BackupDirectory}");
    return 0;
}

async Task<int> PlanOperationAsync()
{
    if (args.Length < 2)
        return CliError.Usage(json, "Usage: pp plan <operation> [args] [--apply]");

    var op = args[1].ToLowerInvariant();
    var diskNum = ParseDiskArg();
    var partNum = ParseIntArg("--partition");
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);

    // The bus type decides whether ReFS may be created or formatted on the disk.
    string? busType = null;
    if (diskNum.HasValue && op is "create" or "format")
        busType = (await wmi.GetDisksAsync()).FirstOrDefault(d => d.Number == diskNum.Value)?.BusType;

    PartitionPlanResult planResult;
    try
    {
        planResult = PartitionPlanService.Build(new PartitionPlanRequest(
            op,
            diskNum,
            partNum,
            ParseStringArg("--fs"),
            ParseStringArg("--label"),
            ParseStringArg("--letter"),
            ParseStringArg("--size"),
            apply,
            busType));
    }
    catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
    {
        return CliError.Usage(json, ex.Message);
    }

    DiskInfo? targetDisk = null;
    DiskIdentitySnapshot? targetIdentity = null;
    if (planResult.DiskNumber.HasValue)
    {
        var disks = await wmi.GetDisksAsync();
        targetDisk = disks.FirstOrDefault(d => d.Number == planResult.DiskNumber.Value);
        if (targetDisk is null)
            return CliError.NotFound(json, $"Disk {planResult.DiskNumber.Value} not found.");
        targetIdentity = targetDisk.ToIdentitySnapshot();
    }

    var jsonPlan = new
    {
        Operation = planResult.Operation,
        planResult.Description,
        planResult.RiskLevel,
        DiskPartScript = planResult.DiskpartScript,
        TargetDisk = targetIdentity,
        WillApply = planResult.WillApply
    };

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(jsonPlan, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine($"Plan: {planResult.Description}");
        Console.WriteLine($"Risk: {planResult.RiskLevel}");
        if (targetDisk is not null)
            PrintTargetIdentity(targetDisk);
        Console.WriteLine($"DiskPart script:");
        foreach (var line in planResult.DiskpartScript.Split('\n'))
            Console.WriteLine($"  {line}");
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    if (planResult.RiskLevel == "High")
    {
        if (targetIdentity is not null)
            Console.Error.WriteLine($"\nTarget identity:\n{targetIdentity.ConfirmationSummary}");
        Console.Error.Write($"\nWARNING: This is a destructive operation. Type YES to confirm: ");
        var confirm = Console.ReadLine()?.Trim();
        if (!string.Equals(confirm, "YES", StringComparison.Ordinal))
            return CliError.Cancelled(json);
    }

    // A disk swapped or renumbered since the plan was shown is refused before anything is written.
    if (targetIdentity is not null)
    {
        try
        {
            await targetIdentity.VerifyCurrentAsync(wmi);
        }
        catch (InvalidOperationException ex)
        {
            return CliError.Blocked(json, ex.Message);
        }
    }

    try
    {
        Console.Error.WriteLine($"Executing: {planResult.Description}...");
        await runner.RunDiskpartAsync(planResult.DiskpartScript, log);
        Console.Error.WriteLine("Operation completed successfully.");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Operation failed: {ex.Message}");
        return 1;
    }
}

string? ParseStringArg(string name)
{
    var idx = Array.FindIndex(args, a => a.Equals(name, StringComparison.OrdinalIgnoreCase));
    return (idx >= 0 && idx + 1 < args.Length) ? args[idx + 1] : null;
}

int? ParseIntArg(string name)
{
    var val = ParseStringArg(name);
    return val is not null && int.TryParse(val, out var n) ? n : null;
}

char? ParseDriveLetterArg(string name)
{
    var val = ParseStringArg(name)?.Trim();
    return val is { Length: 1 } && char.IsLetter(val[0])
        ? char.ToUpperInvariant(val[0])
        : null;
}

async Task<int> RecoveryScanAsync()
{
    var diskNum = ParseDiskArg();
    if (!diskNum.HasValue)
        return CliError.Usage(json, "--disk N is required for recovery-scan.");

    var modeText = ParseStringArg("--mode") ?? "fast";
    if (!Enum.TryParse<RecoveryScanMode>(modeText, ignoreCase: true, out var mode))
        return CliError.Usage(json, "--mode must be fast or deep.");
    var listFiles = args.Contains("--files");

    var statePath = ParseStringArg("--state");
    if (mode == RecoveryScanMode.Deep && string.IsNullOrWhiteSpace(statePath))
        statePath = PartitionRecoveryScanner.GetDefaultResumeStatePath(diskNum.Value);

    var disks = await wmi.GetDisksAsync();
    var disk = disks.FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null)
        return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");

    var progress = new Progress<double>(p =>
        Console.Error.Write($"\rScanning... {p:F1}%"));

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
        Console.Error.WriteLine("\nCancelling recovery scan and saving resume state...");
    };

    Console.CancelKeyPress += cancelHandler;
    RecoveryScanResult result;
    try
    {
        result = await PartitionRecoveryScanner.ScanAsync(
            disk.Number,
            disk.Size,
            log,
            new RecoveryScanOptions { Mode = mode, ResumeStatePath = statePath },
            progress,
            cts.Token);
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine();
        if (mode == RecoveryScanMode.Deep)
            Console.Error.WriteLine($"Scan cancelled. Resume with: pp recovery-scan --disk {disk.Number} --mode deep --state \"{statePath}\"");
        else
            Console.Error.WriteLine("Scan cancelled.");
        return 130;
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }

    Console.Error.WriteLine();

    // The names in each find's root folder, read from the disk without mounting, so a find can be recognized.
    var rootFolders = new List<object>();
    var listing = new StringBuilder();
    if (listFiles)
    {
        var partitions = await wmi.GetPartitionsAsync(disk.Number);
        foreach (var candidate in result.Candidates.OrderBy(c => c.Offset))
        {
            var restore = LostPartitionRestore.Check(candidate, disk, partitions);
            listing.AppendLine();
            listing.AppendLine($"{candidate.FileSystem} at {candidate.OffsetText} (byte {candidate.Offset}), {candidate.SizeText}: " +
                               (restore is null ? "can be restored" : restore));
            if (!RootFolderReader.CanList(candidate.FileSystem))
                continue;
            try
            {
                var files = RootFolderReader.List(disk.Number, candidate);
                foreach (var entry in files.Entries)
                    listing.AppendLine(entry.IsFolder ? $"  {entry.Name}\\" : $"  {entry.Name}  {entry.SizeText}");
                if (files.Truncated)
                    listing.AppendLine($"  (first {files.Entries.Count} names only)");
                rootFolders.Add(new { candidate.Offset, candidate.FileSystem, CanRestore = restore is null, RestoreBlockedBy = restore, files.Entries, files.Truncated });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                                           or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                listing.AppendLine($"  Root folder couldn't be read: {ex.Message}");
                rootFolders.Add(new { candidate.Offset, candidate.FileSystem, CanRestore = restore is null, RestoreBlockedBy = restore, Error = ex.Message });
            }
        }
    }

    if (json)
    {
        Console.WriteLine(listFiles
            ? JsonSerializer.Serialize(new { Scan = result, RootFolders = rootFolders }, new JsonSerializerOptions { WriteIndented = true })
            : PartitionRecoveryScanner.FormatJson(result));
    }
    else
    {
        Console.Write(PartitionRecoveryScanner.FormatReport(result));
        Console.Write(listing.ToString());
    }

    return 0;
}

async Task<int> RunDiagnosticsAsync()
{
    var includeRescue = args.Contains("--rescue", StringComparer.OrdinalIgnoreCase);
    var checks = includeRescue
        ? await EnvironmentDiagnostics.RunRescueAsync(runner, log)
        : await EnvironmentDiagnostics.RunAllAsync(runner, log);
    if (json)
    {
        Console.WriteLine(EnvironmentDiagnostics.FormatJson(checks));
    }
    else
    {
        Console.Write(EnvironmentDiagnostics.FormatReport(checks));
    }
    var errorCount = checks.Count(c => c.Status == "Error");
    return errorCount > 0 ? 1 : 0;
}

async Task<int> BootAuditAsync()
{
    var diskNum = ParseDiskArg();
    if (!diskNum.HasValue)
        return CliError.Usage(json, "--disk N is required for boot-audit.");

    var knownWindowsDrive = ParseDriveLetterArg("--windows");
    var report = await BootabilityAuditService.AuditAsync(
        diskNum.Value,
        wmi,
        runner,
        log,
        knownWindowsDrive,
        hiveReader: OfflineSystemHiveReader.Default);

    if (json)
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        Console.WriteLine(JsonSerializer.Serialize(report, options));
    }
    else
        Console.WriteLine(report.FormatReport());

    return BootabilityAuditExitCode.FromStatus(report.Status);
}

async Task<int> Mbr2GptValidateAsync()
{
    var diskNum = ParseDiskArg();
    if (!diskNum.HasValue)
    {
        Console.Error.WriteLine("--disk N is required for mbr2gpt.");
        return CliExit.UsageError;
    }

    var disk = (await wmi.GetDisksAsync()).FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is not null && disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase))
    {
        var already = CoreStrings.Format("Mbr2GptAlreadyGpt", diskNum.Value);
        Console.WriteLine(json
            ? JsonSerializer.Serialize(new { disk = diskNum.Value, passed = false, alreadyGpt = true, message = already })
            : already);
        return CliExit.Success;
    }

    var partitions = await wmi.GetPartitionsAsync(diskNum.Value);
    var validation = await Mbr2GptService.ValidateAsync(runner, diskNum.Value, partitions, log);

    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            disk = diskNum.Value,
            passed = validation.Passed,
            findings = validation.Findings.Select(f => new
            {
                code = f.Code,
                cause = f.Cause,
                nextStep = f.NextStep,
                clearActivePartitions = f.ClearActivePartitions
            }),
            output = validation.Output
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
    else if (validation.Passed)
    {
        Console.WriteLine(validation.Output);
        Console.WriteLine();
        Console.WriteLine(CoreStrings.Format("Mbr2GptCanConvert", diskNum.Value));
    }
    else
    {
        Console.WriteLine(Mbr2GptPrecheck.Describe(diskNum.Value, validation));
    }

    return validation.Passed ? CliExit.Success : CliExit.PreconditionFailed;
}

async Task<int> ReleaseManifestAsync()
{
    var artifactsDir = ParseStringArg("--artifacts") ?? "artifacts";
    var certThumbprint = ParseStringArg("--cert-thumbprint");
    var timestampUrl = ParseStringArg("--timestamp-url");
    var signKeyPath = ParseStringArg("--manifest-key");
    var validDaysText = ParseStringArg("--manifest-valid-days");

    int? validDays = null;
    if (!string.IsNullOrWhiteSpace(validDaysText))
    {
        if (!int.TryParse(validDaysText, out var parsedDays) || parsedDays <= 0)
            return CliError.Usage(json, "--manifest-valid-days must be a positive whole number of days.");
        validDays = parsedDays;
    }

    string? signingKeyPem = null;
    if (!string.IsNullOrWhiteSpace(signKeyPath))
    {
        if (!File.Exists(signKeyPath))
            return CliError.NotFound(json, $"Manifest signing key not found: {signKeyPath}");
        signingKeyPem = File.ReadAllText(signKeyPath);
    }

    try
    {
        var manifest = await ReleaseArtifactService.CreateManifestAsync(
            artifactsDir,
            UpdateService.GetCurrentVersion(),
            certThumbprint,
            timestampUrl,
            runner,
            log,
            signingKeyPem,
            validDays);

        var verification = await ReleaseArtifactService.VerifyManifestAsync(artifactsDir);
        if (!verification.IsValid)
        {
            Console.Error.WriteLine("Release manifest verification failed:");
            foreach (var error in verification.Errors)
                Console.Error.WriteLine($"  {error}");
            return 1;
        }

        Console.WriteLine($"Release manifest written: {Path.GetFullPath(artifactsDir)}");
        Console.WriteLine($"Version: {manifest.AppVersion}");
        Console.WriteLine($"Signing: {manifest.SigningStatus}");
        if (manifest.IsLocalTestBuild)
            Console.WriteLine("Status: unsigned local-test build; do not publish as a trusted release.");
        foreach (var artifact in manifest.Artifacts)
            Console.WriteLine($"  {artifact.Sha256}  {artifact.FileName}  ({artifact.AuthenticodeStatus})");

        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Release manifest failed: {ex.Message}");
        return 1;
    }
}

int ExportStrings()
{
    var output = Path.GetFullPath(ParseStringArg("--output") ?? ParseStringArg("--out") ?? "en.json");
    using var app = typeof(CliExit).Assembly.GetManifestResourceStream("PartitionPilot.Cli.AppStrings.resources")
        ?? throw new InvalidOperationException("The app's English strings aren't embedded in this build of pp.exe.");
    using var core = TranslationFiles.OpenCoreEnglish();
    var count = TranslationFiles.WriteStarterFile(output, [app, core]);

    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { Path = output, Keys = count },
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    Console.WriteLine($"Wrote {count} English texts to {output}");
    Console.WriteLine("Translate the values, keep each {0}-style placeholder, and save the file as <culture>.json");
    Console.WriteLine("(for example pt-BR.json) in the Languages folder next to PartitionPilot.exe.");
    return 0;
}

async Task<int> RescueProfileAsync()
{
    var sourceDir = ParseStringArg("--source") ?? AppContext.BaseDirectory;
    var outputDir = ParseStringArg("--output") ?? ParseStringArg("--out") ??
                    Path.Combine("artifacts", "rescue-profile");

    try
    {
        var result = await RescueProfileService.CreateAsync(
            sourceDir,
            outputDir,
            UpdateService.GetCurrentVersion());

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                result.OutputDirectory,
                result.ManifestPath,
                result.NotesPath,
                result.Manifest
            }, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        Console.WriteLine($"Rescue profile written: {result.OutputDirectory}");
        Console.WriteLine($"Version: {result.Manifest.AppVersion}");
        Console.WriteLine($"Diagnostics: {result.Manifest.DiagnosticsCommand}");
        Console.WriteLine($"Manifest: {result.ManifestPath}");
        Console.WriteLine($"Notes: {result.NotesPath}");
        Console.WriteLine($"Files: {result.Manifest.CopiedFiles.Count}");
        Console.WriteLine("Launchers:");
        foreach (var launcher in result.Manifest.Launchers)
            Console.WriteLine($"  {launcher}");

        Console.WriteLine();
        Console.WriteLine("Source checks:");
        foreach (var check in result.Manifest.SourceChecks)
        {
            Console.WriteLine($"  [{check.Status}] {check.Name}: {check.Detail}");
            if (!string.IsNullOrWhiteSpace(check.Remediation))
                Console.WriteLine($"       Fix: {check.Remediation}");
        }

        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Rescue profile failed: {ex.Message}");
        return 1;
    }
}

async Task<int> RescueMediaAsync()
{
    var output = ParseStringArg("--output") ?? ParseStringArg("--out");
    var sourceDir = Path.GetFullPath(ParseStringArg("--source") ?? AppContext.BaseDirectory);
    var signing2011 = args.Contains("--signing-2011", StringComparer.OrdinalIgnoreCase);
    if (string.IsNullOrWhiteSpace(output) || !output.EndsWith(".iso", StringComparison.OrdinalIgnoreCase))
        return CliError.Usage(json, CoreStrings.Get("RescueMediaIsoPath"));

    var adk = RescueMediaService.FindAdk();
    if (adk is null)
        return CliError.Precondition(json, CoreStrings.Get("RescueMediaNoAdk"));
    try
    {
        RescueMediaService.SelectFiles(sourceDir);
    }
    catch (InvalidOperationException ex)
    {
        return CliError.Precondition(json, ex.Message);
    }

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
        Console.Error.WriteLine("\nStopping...");
    };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        var result = await RescueMediaService.CreateIsoAsync(
            new RescueMediaRequest(sourceDir, output, UpdateService.GetCurrentVersion(), signing2011),
            adk, runner, log,
            text => { if (!json) Console.Error.WriteLine(text); },
            ct: cts.Token);

        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                result.IsoPath,
                result.IsoBytes,
                BootSigning = signing2011 ? "Microsoft Windows Production PCA 2011" : "Windows UEFI CA 2023",
                result.AddedComponents,
                result.CopiedFiles
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
        {
            Console.WriteLine($"Rescue medium written: {result.IsoPath} ({SizeUtil.Format(result.IsoBytes)})");
            Console.WriteLine(signing2011
                ? "Boot files signed with the 2011 certificate, for PCs that never received the 2023 one."
                : "Boot files signed with the Windows UEFI CA 2023. A PC that refuses it needs --signing-2011.");
            Console.WriteLine("It starts into a command prompt that runs pp diagnostics --rescue. Burn it, or write it to a USB stick with Rufus or Ventoy.");
        }
        return CliExit.Success;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Stopped. No ISO was written.");
        return 130;
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Rescue medium failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

int ShowVersion()
{
    // The app is self-contained, so the runtime it carries only changes with a new build. Showing it here
    // lets anyone check which .NET security servicing their copy has.
    Console.WriteLine($"PartitionPilot CLI v{UpdateService.GetCurrentVersion()} on .NET {Environment.Version}");
    return 0;
}

async Task<int> RunBenchmarkAsync()
{
    var driveStr = ParseStringArg("--drive");
    if (string.IsNullOrEmpty(driveStr) || driveStr.Length != 1 || !char.IsLetter(driveStr[0]))
        return CliError.Usage(json, "--drive C required (single drive letter).");

    var letter = char.ToUpperInvariant(driveStr[0]);
    Console.Error.WriteLine($"Ensuring DiskSpd is available...");
    await DiskSpdService.EnsureAvailableAsync(log, CancellationToken.None);

    Console.Error.WriteLine($"Running benchmark on {letter}:...");
    var progress = new Progress<string>(s => Console.Error.WriteLine($"  {s}"));
    var result = await DiskSpdService.RunProfilesAsync(letter, log, progress, CancellationToken.None);

    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            result.DriveLetter, result.DriveModel, DriveCapacity = result.DriveCapacityBytes,
            result.Timestamp,
            result.SeqReadMBps, result.SeqWriteMBps,
            result.Rnd4kReadMBps, result.Rnd4kWriteMBps,
            result.Rnd4kReadIOPS, result.Rnd4kWriteIOPS
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
    else
    {
        Console.WriteLine($"Benchmark results for {letter}: ({result.DriveModel})");
        Console.WriteLine(new string('-', 50));
        Console.WriteLine($"  SEQ1M     Read:  {result.SeqReadMBps,8:F1} MB/s   Write: {result.SeqWriteMBps,8:F1} MB/s");
        Console.WriteLine($"  RND4K     Read:  {result.Rnd4kReadMBps,8:F1} MB/s   Write: {result.Rnd4kWriteMBps,8:F1} MB/s");
        Console.WriteLine($"  RND4K     IOPS:  {result.Rnd4kReadIOPS,8:F0}         IOPS:  {result.Rnd4kWriteIOPS,8:F0}");
    }
    return 0;
}

async Task<int> ShowSmartHistoryAsync()
{
    var diskNum = ParseDiskArg();
    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");

    var history = new SmartHistoryService(log);
    var readings = await history.GetHistoryAsync(diskNum.Value.ToString());

    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(readings.Select(r => new
        {
            r.Timestamp, r.Temperature, r.Wear, r.ReallocatedSectors, r.PendingSectors,
            r.PowerOnHours, r.TotalBytesWritten,
            r.NvmeAvailableSpare, r.NvmeMediaErrors
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    if (readings.Count == 0)
    {
        Console.WriteLine($"No SMART history for disk {diskNum.Value}.");
        return 0;
    }

    Console.WriteLine($"SMART history for Disk {diskNum.Value} ({readings.Count} readings)");
    Console.WriteLine($"{"Timestamp",-22} {"Temp",-6} {"Wear",-6} {"Realloc",-8} {"Pending",-8} {"POH",-8} Written");
    Console.WriteLine(new string('-', 76));
    foreach (var r in readings)
    {
        Console.WriteLine($"{r.Timestamp:yyyy-MM-dd HH:mm}  {(r.Temperature.HasValue ? $"{r.Temperature}C" : "-"),-6} " +
            $"{(r.Wear.HasValue ? $"{r.Wear}%" : "-"),-6} " +
            $"{r.ReallocatedSectors?.ToString("N0") ?? "-",-8} " +
            $"{r.PendingSectors?.ToString("N0") ?? "-",-8} " +
            $"{r.PowerOnHours?.ToString("N0") ?? "-",-8} " +
            $"{(r.TotalBytesWritten.HasValue ? SizeUtil.Format(r.TotalBytesWritten.Value) : "-")}");
    }
    return 0;
}

async Task<int> ShowSmartTrendsAsync()
{
    var diskNum = ParseDiskArg();
    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");

    var history = new SmartHistoryService(log);
    var readings = await history.GetHistoryAsync(diskNum.Value.ToString());
    var trends = SmartHistoryService.AnalyzeTrends(readings);

    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(trends.Select(t => new
        {
            t.Attribute, Direction = t.Direction.ToString(), Severity = t.Severity.ToString(), t.Message
        }), new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    if (trends.Count == 0)
    {
        Console.WriteLine($"No trends detected for disk {diskNum.Value} (need multiple readings).");
        return 0;
    }

    Console.WriteLine($"SMART trends for Disk {diskNum.Value}");
    Console.WriteLine($"{"Severity",-10} {"Attribute",-24} {"Direction",-12} Message");
    Console.WriteLine(new string('-', 76));
    foreach (var t in trends)
    {
        Console.WriteLine($"{t.Severity,-10} {t.Attribute,-24} {t.Direction,-12} {t.Message}");
    }
    return 0;
}

async Task<int> ShowTemperatureAsync()
{
    var physicals = await wmi.GetPhysicalDisksAsync();
    var results = new List<object>();

    foreach (var p in physicals)
    {
        var smart = await wmi.GetSmartDataAsync(p.DeviceId);
        var temp = smart?.Temperature;
        if (json)
        {
            results.Add(new { p.DeviceId, p.FriendlyName, p.MediaType, Temperature = temp });
            continue;
        }

        var tempText = temp.HasValue ? $"{temp}°C" : "N/A";
        var warn = temp switch
        {
            >= 65 => " [CRITICAL]",
            >= 55 => " [WARNING]",
            _ => ""
        };
        Console.WriteLine($"Disk {p.DeviceId}: {p.FriendlyName,-30} {tempText}{warn}");
    }

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}

async Task<int> ApplyLayoutAsync()
{
    var filePath = ParseStringArg("--file");
    var diskNum = ParseDiskArg();
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
    var replace = args.Contains("--replace", StringComparer.OrdinalIgnoreCase);

    if (string.IsNullOrEmpty(filePath)) return CliError.Usage(json, "--file <path> required.");
    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");
    if (!File.Exists(filePath)) return CliError.NotFound(json, $"Layout file not found: {filePath}");

    var specJson = File.ReadAllText(filePath);
    var spec = JsonSerializer.Deserialize<PartitionLayoutSpec>(specJson,
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

    if (spec is null || spec.Partitions.Count == 0)
        return CliError.Precondition(json, "Layout spec is empty or invalid.");

    try
    {
        LayoutDiffService.Validate(spec);
    }
    catch (ArgumentException ex)
    {
        return CliError.Precondition(json, $"Invalid layout spec: {ex.Message}");
    }

    var disks = await wmi.GetDisksAsync();
    var disk = disks.FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null) return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");
    if (!ValidateExpectedDiskIdentity(spec, disk)) return CliExit.BlockedByGuard;
    var targetIdentity = disk.ToIdentitySnapshot();

    var currentPartitions = await wmi.GetPartitionsAsync(diskNum.Value);
    var diff = LayoutDiffService.ComputeDiff(spec, disk, currentPartitions, allowDestructiveReplace: replace);

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(diff.Select(d => new
        {
            d.Action, d.Description, d.RiskLevel, d.DiskpartScript, TargetDisk = targetIdentity, WillApply = apply, WillReplace = replace
        }), new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        PrintTargetIdentity(disk);
        Console.WriteLine();
        Console.Write(LayoutDiffService.FormatPlan(diff));
    }

    var blocked = diff.Where(d => d.RiskLevel == "Blocked").ToList();
    if (blocked.Count > 0)
    {
        Console.Error.WriteLine("\nPlan cannot be applied without --replace because the current disk layout differs from the spec.");
        return apply ? CliExit.BlockedByGuard : CliExit.Success;
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    var hasDestructive = diff.Any(d => d.RiskLevel is "Destructive" or "High");
    if (hasDestructive)
    {
        Console.Error.WriteLine($"\nTarget identity:\n{targetIdentity.ConfirmationSummary}");
        Console.Error.Write("\nWARNING: This plan includes destructive operations. Type YES to confirm: ");
        var confirm = Console.ReadLine()?.Trim();
        if (!string.Equals(confirm, "YES", StringComparison.Ordinal))
            return CliError.Cancelled(json);
    }

    foreach (var step in diff)
    {
        await targetIdentity.VerifyCurrentAsync(wmi);
        if (string.IsNullOrEmpty(step.DiskpartScript))
        {
            Console.Error.WriteLine($"Skipping: {step.Description} (no automated script)");
            continue;
        }
        Console.Error.WriteLine($"Executing: {step.Description}...");
        try
        {
            await runner.RunDiskpartAsync(step.DiskpartScript, log);
            Console.Error.WriteLine($"  Done.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  Failed: {ex.Message}");
            return 1;
        }
    }

    Console.Error.WriteLine("Layout applied successfully.");
    return 0;
}

async Task<int> RestoreSnapshotAsync()
{
    var filePath = ParseStringArg("--file");
    var diskNum = ParseDiskArg();
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);

    if (string.IsNullOrEmpty(filePath)) return CliError.Usage(json, "--file <path> required.");
    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");
    if (!File.Exists(filePath)) return CliError.NotFound(json, $"Snapshot file not found: {filePath}");

    PartitionSnapshot? snapshot;
    try
    {
        snapshot = JsonSerializer.Deserialize<PartitionSnapshot>(File.ReadAllText(filePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
    }
    catch (JsonException ex)
    {
        return CliError.Precondition(json, $"Snapshot file is not valid JSON: {ex.Message}");
    }

    if (snapshot is null || snapshot.Partitions.Count == 0)
        return CliError.Precondition(json, "Snapshot records no partitions, so there is no layout to restore.");

    var disks = await wmi.GetDisksAsync();
    var disk = disks.FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null) return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");

    var currentPartitions = await wmi.GetPartitionsAsync(diskNum.Value);

    SnapshotRestorePlan plan;
    try
    {
        plan = SnapshotRestoreService.BuildPlan(snapshot, disk, currentPartitions);
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        // Nothing has been written at this point, which is exactly what the caller needs to know.
        return CliError.Blocked(json, $"Restore blocked: {ex.Message}");
    }

    var targetIdentity = disk.ToIdentitySnapshot();

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            SnapshotFile = filePath,
            snapshot.Timestamp,
            TargetDisk = targetIdentity,
            WillApply = apply,
            Steps = plan.Steps.Select(s => new { s.Action, s.Description, s.RiskLevel, s.DiskpartScript }),
            NotRecreated = plan.SkippedPartitions
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        PrintTargetIdentity(disk);
        Console.WriteLine();
        Console.WriteLine($"Snapshot captured {snapshot.CapturedAtText} from {snapshot.DiskSummary}");
        Console.WriteLine();
        Console.Write(plan.FormatPlan());
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    Console.Error.WriteLine($"\nTarget identity:\n{targetIdentity.ConfirmationSummary}");
    Console.Error.Write(
        "\nWARNING: Restoring this snapshot clears the disk and recreates its partitions. " +
        "All current data is destroyed. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    foreach (var step in plan.Steps)
    {
        await targetIdentity.VerifyCurrentAsync(wmi);
        if (string.IsNullOrEmpty(step.DiskpartScript))
        {
            Console.Error.WriteLine($"Skipping: {step.Description} (no automated script)");
            continue;
        }

        Console.Error.WriteLine($"Executing: {step.Description}...");
        try
        {
            await runner.RunDiskpartAsync(step.DiskpartScript, log);
            Console.Error.WriteLine("  Done.");
        }
        catch (Exception ex)
        {
            return CliError.Failed(json,
                $"  Failed: {ex.Message}. Disk {diskNum.Value} has already been cleared and its partition " +
                "table is incomplete. Re-run the restore once the cause is resolved.");
        }
    }

    Console.Error.WriteLine("Snapshot layout restored.");
    foreach (var warning in plan.SkippedPartitions)
        Console.Error.WriteLine($"Note: {warning}");
    return 0;
}

async Task<int> CloneAsync()
{
    var source = ParseIntArg("--source");
    var dest = ParseIntArg("--dest");
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
    var rescue = args.Contains("--rescue", StringComparer.OrdinalIgnoreCase);
    var skipVerify = args.Contains("--no-verify", StringComparer.OrdinalIgnoreCase);
    var mapPath = ParseStringArg("--map");

    if (!source.HasValue || !dest.HasValue)
        return CliError.Usage(json, "--source N and --dest N required (physical disk numbers).");
    if (mapPath is not null && !rescue)
        return CliError.Usage(json, CoreStrings.Get("RescueMapNeedsRescue"));

    var disks = await wmi.GetDisksAsync();
    var sourceDisk = disks.FirstOrDefault(d => d.Number == source.Value);
    var destDisk = disks.FirstOrDefault(d => d.Number == dest.Value);
    if (sourceDisk is null) return CliError.NotFound(json, $"Source disk {source.Value} not found.");
    if (destDisk is null) return CliError.NotFound(json, $"Destination disk {dest.Value} not found.");

    if (args.Contains("--to-smaller", StringComparer.OrdinalIgnoreCase))
    {
        if (rescue || mapPath is not null)
            return CliError.Usage(json, "--to-smaller copies volume by volume, so it can't be combined with --rescue or --map.");
        return await CloneToSmallerAsync(sourceDisk, destDisk, apply);
    }

    RescueMapOptions? mapOptions = null;
    string? mapSummary = null;
    try
    {
        await SectorCloneService.ValidateCloneAsync(sourceDisk, destDisk, wmi, mapPath);
        if (mapPath is not null)
        {
            mapOptions = RescueMapOptions.For(Path.GetFullPath(mapPath), sourceDisk, destDisk);
            var map = SectorCloneService.OpenRescueMap(mapOptions, sourceDisk.Size, sourceDisk.LogicalSectorSize);
            mapSummary = SectorCloneService.DescribeRescueMap(map, mapOptions.Path);
        }
    }
    catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException or UnauthorizedAccessException)
    {
        return CliError.Blocked(json, $"Clone blocked: {ex.Message}");
    }

    var identity = destDisk.ToIdentitySnapshot();
    // Checked on the source: a clone whose disk ID collides comes up offline with no drive letters.
    var sourceHoldsWindows = await BootabilityAuditService.HoldsWindowsAsync(
        await wmi.GetPartitionsAsync(sourceDisk.Number), runner, log);

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Source = sourceDisk.ToIdentitySnapshot(),
            Destination = identity,
            SourceHoldsWindows = sourceHoldsWindows,
            BytesToCopy = sourceDisk.Size,
            RescueMode = rescue,
            RescueMap = mapOptions?.Path,
            RescueMapState = mapSummary,
            Verify = !skipVerify,
            WillApply = apply
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine($"Sector clone Disk {sourceDisk.Number} -> Disk {destDisk.Number}");
        Console.WriteLine($"Source:      {sourceDisk.ConfirmationSummary}");
        Console.WriteLine($"Destination: {destDisk.ConfirmationSummary}");
        Console.WriteLine($"Copies {SizeUtil.Format(sourceDisk.Size)}, rescue mode {(rescue ? "on" : "off")}, verification {(skipVerify ? "off" : "on")}.");
        if (mapSummary is not null)
            Console.WriteLine(mapSummary);
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    Console.Error.Write(
        $"\nWARNING: every byte on Disk {destDisk.Number} will be overwritten. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    var backup = new PartitionTableBackup(wmi, log);
    // Without a handler Ctrl+C ended the process on the spot: the source volumes were never handed back in order
    // and a rescue map lost everything copied since its last save.
    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
        Console.Error.WriteLine("\nStopping the clone...");
    };
    IProgress<SectorCloneProgress>? progress = json ? null
        : new Progress<SectorCloneProgress>(p => Console.Error.Write($"\r{p.ProgressText}   "));
    Console.CancelKeyPress += cancelHandler;
    try
    {
        SectorCloneResult? result = null;
        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(
                destDisk.Number, identity, $"sector clone from Disk {sourceDisk.Number}",
                SourceDiskNumber: sourceDisk.Number),
            wmi, backup, log,
            async token => result = await SectorCloneService.CloneAsync(
                sourceDisk.Number, destDisk.Number, sourceDisk.Size,
                destDisk.Size, destDisk.LogicalSectorSize,
                log, progress: progress, ct: token, rescue: rescue, verify: !skipVerify, map: mapOptions),
            cts.Token);

        if (progress is not null)
            Console.Error.WriteLine();
        Console.WriteLine(CloneWorkflowService.WithSysprepNote(result!.FormatReport(), sourceHoldsWindows));
        return result.HasBadSectors || (!skipVerify && !result.VerificationPassed)
            ? CliExit.CompletedWithWarnings
            : CliExit.Success;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine(mapOptions is not null && File.Exists(mapOptions.Path)
            ? CoreStrings.Format("RescueMapCarryOn", mapOptions.Path)
            : $"Clone stopped. Disk {destDisk.Number} is incomplete; run the clone again to start over.");
        return 130;
    }
    catch (Exception ex)
    {
        if (mapOptions is not null && File.Exists(mapOptions.Path))
            Console.Error.WriteLine(CoreStrings.Format("RescueMapCarryOn", mapOptions.Path));
        return CliError.Failed(json, $"Clone failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

async Task<int> CloneToSmallerAsync(DiskInfo sourceDisk, DiskInfo destDisk, bool apply)
{
    SmallerDiskClonePlan plan;
    try
    {
        plan = await SmallerDiskCloneService.PlanAsync(sourceDisk, destDisk, wmi);
    }
    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception)
    {
        return CliError.Blocked(json, $"Clone blocked: {ex.Message}");
    }

    var sourceHoldsWindows = await BootabilityAuditService.HoldsWindowsAsync(
        await wmi.GetPartitionsAsync(sourceDisk.Number), runner, log);
    static string ModeText(CloneCopyMode mode) => mode switch
    {
        CloneCopyMode.Files => "file copy onto a smaller volume",
        CloneCopyMode.UsedClusters => "used clusters only",
        _ => "every sector"
    };

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Source = sourceDisk.ToIdentitySnapshot(),
            Destination = destDisk.ToIdentitySnapshot(),
            SourceHoldsWindows = sourceHoldsWindows,
            Partitions = plan.Parts.Select(part => new
            {
                part.PartitionNumber,
                DriveLetter = part.DriveLetter?.ToString(),
                part.FileSystem,
                part.UsedBytes,
                part.Placement.SourceOffset,
                part.Placement.SourceSize,
                DestinationOffset = part.Placement.Offset,
                DestinationSize = part.Placement.Size,
                CopyMode = part.CopyMode.ToString(),
                part.HoldsWindows
            }),
            WillApply = apply
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine($"Clone Disk {sourceDisk.Number} -> Disk {destDisk.Number}, onto a smaller disk");
        Console.WriteLine($"Source:      {sourceDisk.ConfirmationSummary}");
        Console.WriteLine($"Destination: {destDisk.ConfirmationSummary}");
        foreach (var part in plan.Parts)
        {
            var p = part.Placement;
            var used = part.IsLetteredNtfs ? $" ({SizeUtil.Format(part.UsedBytes)} used)" : "";
            Console.WriteLine($"  {part.Describe()}: {SizeUtil.Format(p.SourceSize)}{used} -> {SizeUtil.Format(p.Size)} " +
                              $"at {SizeUtil.Format(p.Offset)}, {ModeText(part.CopyMode)}");
        }
        Console.WriteLine($"Disk {sourceDisk.Number} is only read. The copy gets new disk and partition IDs, so both disks can stay connected" +
                          (plan.Parts.Any(part => part.HoldsWindows) ? ", and its boot files are rebuilt for it." : "."));
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    Console.Error.Write($"\nWARNING: everything on Disk {destDisk.Number} will be overwritten. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
        Console.Error.WriteLine("\nStopping the clone...");
    };
    var lastStatus = DateTime.MinValue;
    void Status(string text)
    {
        if (json || DateTime.UtcNow - lastStatus < TimeSpan.FromSeconds(2))
            return;
        lastStatus = DateTime.UtcNow;
        Console.Error.WriteLine(text);
    }

    Console.CancelKeyPress += cancelHandler;
    try
    {
        var result = await SmallerDiskCloneService.RunAsync(
            plan, wmi, new PartitionTableBackup(wmi, log), runner, new WmiShadowCopyProvider(), log, Status, cts.Token);

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                result.BytesCopied,
                result.BootFiles,
                result.SnapshotPath
            }, new JsonSerializerOptions { WriteIndented = true }));
            return CliExit.Success;
        }

        var lines = new List<string> { $"Clone: {SizeUtil.Format(result.BytesCopied)} copied onto Disk {destDisk.Number}." };
        if (result.BootFiles is not null)
            lines.Add($"Boot files rebuilt on the copy: bcdboot {result.BootFiles}");
        Console.WriteLine(CloneWorkflowService.WithSysprepNote(string.Join("\n", lines), sourceHoldsWindows));
        return CliExit.Success;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine($"Clone stopped. Disk {destDisk.Number} is incomplete; run the clone again to start over.");
        return 130;
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Clone failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

async Task<int> ImageAsync()
{
    var verb = args.Length > 1 ? args[1].ToLowerInvariant() : "";
    return verb switch
    {
        "create" => await ImageCreateAsync(),
        "restore" => await ImageRestoreAsync(),
        _ => CliError.Usage(json, "Use pp image create --drive X --output FILE, or pp image restore --image FILE --disk N.")
    };
}

static bool IsImageExtension(string extension) =>
    extension.Equals(".wim", StringComparison.OrdinalIgnoreCase) ||
    extension.Equals(".vhdx", StringComparison.OrdinalIgnoreCase);

string ImageStageText(ImageStage stage, char? drive = null, int? disk = null) => stage switch
{
    ImageStage.CheckingShadowCopy => "Checking the shadow copy service...",
    ImageStage.CreatingShadowCopy => $"Taking a shadow copy of {drive}:...",
    ImageStage.CapturingWim => "Capturing the files into the WIM image (DISM)...",
    ImageStage.CapturingVhdx => "Copying the files into the VHDX image (robocopy)...",
    ImageStage.WritingManifest => "Writing the image manifest...",
    ImageStage.Encrypting => "Encrypting the image...",
    ImageStage.SavingSnapshot => $"Saving Disk {disk}'s partition table...",
    ImageStage.ClearingTarget => $"Clearing Disk {disk}...",
    ImageStage.ApplyingWim => "Applying the WIM image (DISM)...",
    ImageStage.MountingVhdx => "Mounting the VHDX image read-only...",
    _ => stage.ToString()
};

// Typed passwords aren't echoed. A script can pipe one in instead.
static string? ReadSecret(string prompt)
{
    Console.Error.Write(prompt);
    if (Console.IsInputRedirected)
        return Console.ReadLine();

    var text = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter)
            break;
        if (key.Key == ConsoleKey.Backspace)
        {
            if (text.Length > 0) text.Length--;
            continue;
        }
        if (!char.IsControl(key.KeyChar))
            text.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return text.ToString();
}

async Task<int> ImageCreateAsync()
{
    var driveText = ParseStringArg("--drive")?.Trim().TrimEnd(':');
    var output = ParseStringArg("--output");
    var encrypt = args.Contains("--encrypt", StringComparer.OrdinalIgnoreCase);
    var allowLive = args.Contains("--allow-live", StringComparer.OrdinalIgnoreCase);
    if (driveText is not { Length: 1 } || !char.IsAsciiLetter(driveText[0]))
        return CliError.Usage(json, "--drive X required (a single drive letter).");
    if (string.IsNullOrWhiteSpace(output) || !IsImageExtension(Path.GetExtension(output)))
        return CliError.Usage(json, "--output FILE required, ending in .wim or .vhdx.");

    var drive = char.ToUpperInvariant(driveText[0]);
    var volume = (await wmi.GetVolumesAsync())
        .FirstOrDefault(v => v.DriveLetter is { } letter && char.ToUpperInvariant(letter) == drive);
    if (volume is null)
        return CliError.NotFound(json, $"Drive {drive}: not found.");

    ImageDestinationPreflight preflight;
    try
    {
        var bitLocker = (await wmi.GetBitLockerStatusAsync())
            .ToDictionary(pair => char.ToUpperInvariant(pair.Key), pair => pair.Value);
        DiskImageWorkflowService.GuardSourceVolumeForCapture(drive, bitLocker);
        preflight = DiskImageWorkflowService.PreflightDestination(
            output, drive, DiskImageWorkflowService.EstimateImageBytes(volume.Size, volume.SizeRemaining),
            Directory.Exists, File.Exists, root => new DriveInfo(root).AvailableFreeSpace);
    }
    catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
    {
        return CliError.Blocked(json, $"Image blocked: {ex.Message}");
    }

    string? password = null;
    if (encrypt)
    {
        password = ReadSecret("Password for the image: ");
        if (string.IsNullOrEmpty(password))
            return CliError.Usage(json, "--encrypt needs a password.");
        if (ReadSecret("Type it again: ") != password)
            return CliError.Usage(json, "The two passwords didn't match.");
    }

    if (!json)
        Console.Error.WriteLine($"Capturing {drive}: to {preflight.FullPath} (about {SizeUtil.Format(preflight.EstimatedRequiredBytes)}; " +
                                $"{SizeUtil.Format(preflight.DestinationFreeBytes)} free on {preflight.DestinationRoot}).");

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
        Console.Error.WriteLine("\nStopping the capture...");
    };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        var result = await DiskImageService.CaptureAsync(
            new ImageCaptureRequest(drive, preflight.FullPath, volume, UpdateService.GetCurrentVersion()),
            runner, new WmiShadowCopyProvider(), log,
            new ImageCaptureCallbacks
            {
                Stage = stage => { if (!json) Console.Error.WriteLine(ImageStageText(stage, drive)); },
                CaptureWithoutShadowCopy = reason =>
                {
                    if (allowLive)
                        Console.Error.WriteLine($"No shadow copy ({reason}). Capturing the volume while it's in use, as --allow-live asks.");
                    return allowLive;
                },
                EncryptionPassword = password is null ? null : () => password
            },
            cts.Token);

        if (result is null)
            return CliError.Blocked(json, $"Image blocked: no shadow copy of {drive}: could be made.",
                "Run it elevated, or add --allow-live to capture the volume while programs are still writing to it.");

        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Drive = $"{drive}:",
                result.ImagePath,
                result.FromShadowCopy,
                Encrypted = password is not null,
                ManifestPath = DiskImageManifestService.GetManifestPath(result.ImagePath)
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.WriteLine($"Image created: {result.ImagePath}" +
                              (result.FromShadowCopy ? "" : " (captured live, without a shadow copy)"));
        return CliExit.Success;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Capture stopped. The image file is incomplete; delete it and run the capture again.");
        return 130;
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Image capture failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

async Task<int> ImageRestoreAsync()
{
    var imageArg = ParseStringArg("--image");
    var diskNum = ParseDiskArg();
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
    if (string.IsNullOrWhiteSpace(imageArg))
        return CliError.Usage(json, "--image FILE required.");
    if (!diskNum.HasValue)
        return CliError.Usage(json, "--disk N required.");

    var imagePath = Path.GetFullPath(imageArg);
    if (!File.Exists(imagePath))
        return CliError.NotFound(json, $"Image {imagePath} not found.");
    var encrypted = ImageEncryptionService.IsEncryptedImage(imagePath);
    if (!IsImageExtension(Path.GetExtension(encrypted ? Path.GetFileNameWithoutExtension(imagePath) : imagePath)))
        return CliError.Usage(json, "The image has to be a .wim or .vhdx file, or one of those encrypted.");

    var disk = (await wmi.GetDisksAsync()).FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null)
        return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");
    if ((await wmi.GetPartitionsAsync(disk.Number)).Any(p => p.IsBoot || p.IsSystem))
        return CliError.Blocked(json, CoreStrings.Format("CloneSmallerDestinationWindows", disk.Number));

    var identity = disk.ToIdentitySnapshot();
    var manifest = await DiskImageManifestService.ValidateManifestAsync(imagePath);
    var protectedTargets = await wmi.GetBitLockerProtectedTargetsAsync(disk.Number);

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Image = imagePath,
            Encrypted = encrypted,
            ManifestValid = manifest.IsValid,
            ManifestDetail = manifest.Detail,
            Target = identity,
            BitLockerVolumes = protectedTargets,
            WillApply = apply
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine($"Restore {imagePath}{(encrypted ? " (encrypted)" : "")} onto Disk {disk.Number}");
        Console.WriteLine(disk.ConfirmationSummary);
        Console.WriteLine(manifest.IsValid
            ? "Manifest: checked, the image matches it."
            : $"Manifest: {manifest.Detail}");
        foreach (var target in protectedTargets)
            Console.WriteLine($"BitLocker: {target} is protected, and it goes with the rest of the disk.");
        Console.WriteLine($"Everything on Disk {disk.Number} is replaced by one NTFS volume holding the image.");
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    Console.Error.Write($"\nWARNING: everything on Disk {disk.Number} will be destroyed. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    using var decryptedCopy = new DecryptedImageCopy(log);
    var restorePath = imagePath;
    if (encrypted)
    {
        var password = ReadSecret("Password for the image: ");
        if (string.IsNullOrEmpty(password))
            return CliError.Cancelled(json, "No password given, so nothing was restored.");

        var decrypted = DiskImageService.DecryptedCopyPath(imagePath);
        decryptedCopy.FilePath = decrypted;
        Directory.CreateDirectory(Path.GetDirectoryName(decrypted)!);
        try
        {
            if (!json) Console.Error.WriteLine("Decrypting the image...");
            await ImageEncryptionService.DecryptFileAsync(imagePath, decrypted, password, log);
        }
        catch (Exception ex)
        {
            return CliError.Failed(json, $"Decryption failed: {ex.Message}");
        }

        if (await DiskImageService.DecryptedHashMismatchAsync(decrypted, manifest.Manifest, log) is { } actual)
            return CliError.Failed(json,
                $"The decrypted image doesn't match the hash saved when it was made (expected {manifest.Manifest!.PlainImageSha256}, got {actual}). Nothing was restored.");
        restorePath = decrypted;
    }

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
        Console.Error.WriteLine("\nStopping the restore...");
    };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        var restored = await DiskImageService.RestoreAsync(
            disk, restorePath, runner, wmi, new PartitionTableBackup(wmi, log), log,
            stage => { if (!json) Console.Error.WriteLine(ImageStageText(stage, disk: disk.Number)); },
            cts.Token);

        BootabilityAuditReport? audit = null;
        try
        {
            audit = await BootabilityAuditService.AuditAsync(
                disk.Number, wmi, runner, log, restored.WindowsDrive, cts.Token, OfflineSystemHiveReader.Default);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Log($"Bootability audit failed: {ex.Message}. Run pp boot-audit --disk {disk.Number} to check the restored disk.");
        }

        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Target = identity,
                restored.SnapshotPath,
                WindowsDrive = restored.WindowsDrive?.ToString(),
                BootAudit = audit?.Status.ToString()
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
        {
            var report = $"Image restored to Disk {disk.Number}." + (audit is null ? "" : "\n" + audit.FormatReport());
            Console.WriteLine(CloneWorkflowService.WithSysprepNote(report, audit?.WindowsDriveLetter is not null));
        }
        return audit?.Status == BootabilityAuditStatus.Pass ? CliExit.Success : CliExit.CompletedWithWarnings;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine($"Restore stopped. Disk {disk.Number} is incomplete; run the restore again to start over.");
        return 130;
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Image restore failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

async Task<int> WipeAsync()
{
    var diskNum = ParseDiskArg();
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
    var verifyOnly = args.Contains("--verify-only", StringComparer.OrdinalIgnoreCase);
    var passesText = ParseStringArg("--passes");
    var sanitizeText = ParseStringArg("--sanitize");
    var reportPath = ParseStringArg("--report");

    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");
    if (verifyOnly && (apply || passesText is not null || sanitizeText is not null || reportPath is not null))
        return CliError.Usage(json, "--verify-only only reads the disk, so it can't be combined with --apply, --passes, --sanitize or --report.");
    if (sanitizeText is not null && passesText is not null)
        return CliError.Usage(json, "--sanitize has the drive erase itself, so it can't be combined with --passes.");

    SecureEraseService.SanitizeMethod? sanitizeMethod = null;
    if (sanitizeText is not null)
    {
        sanitizeMethod = sanitizeText.ToLowerInvariant() switch
        {
            "block" => SecureEraseService.SanitizeMethod.BlockErase,
            "crypto" => SecureEraseService.SanitizeMethod.CryptoErase,
            _ => null
        };
        if (sanitizeMethod is null)
            return CliError.Usage(json, "--sanitize must be block or crypto.");
    }

    var passes = 1;
    if (!string.IsNullOrWhiteSpace(passesText) &&
        (!int.TryParse(passesText, out passes) || passes < 1 || passes > DiskWipeService.MaxPasses))
        return CliError.Usage(json, $"--passes must be between 1 and {DiskWipeService.MaxPasses}.");

    var disks = await wmi.GetDisksAsync();
    var disk = disks.FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null) return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");

    var identity = disk.ToIdentitySnapshot();

    if (sanitizeMethod is { } method)
        return await SanitizeDiskAsync(disk, identity, method, apply, reportPath);

    if (verifyOnly)
    {
        try
        {
            var readBack = await DiskWipeService.ReadBackDiskAsync(disk.Number, log, json ? null : CliWipeProgress());
            if (!json) Console.Error.WriteLine();

            if (json)
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    Target = identity,
                    readBack.TotalBytes,
                    readBack.BytesRead,
                    readBack.NonZeroBytes,
                    readBack.FirstNonZeroOffset,
                    readBack.ReadFailedOffset,
                    readBack.ReadError,
                    readBack.AllZero
                }, new JsonSerializerOptions { WriteIndented = true }));
            else
                Console.WriteLine(readBack.Summary(disk.Number));

            if (readBack.ReadFailedOffset is not null) return CliExit.OperationFailed;
            return readBack.AllZero ? CliExit.Success : CliExit.CompletedWithWarnings;
        }
        catch (Exception ex)
        {
            return CliError.Failed(json, $"Read failed: {ex.Message}");
        }
    }

    try
    {
        await DiskWipeService.ValidateTargetAsync(disk, wmi);
    }
    catch (InvalidOperationException ex)
    {
        return CliError.Blocked(json, ex.Message);
    }

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Target = identity, Passes = passes, WillApply = apply
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine($"Wipe Disk {disk.Number} with {passes} pass(es), then read the whole disk back");
        Console.WriteLine(disk.ConfirmationSummary);
        Console.WriteLine($"Overwrites every sector of {SizeUtil.Format(disk.Size)}. This cannot be undone.");
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    Console.Error.Write(
        $"\nWARNING: every byte on Disk {disk.Number} will be destroyed. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    var backup = new PartitionTableBackup(wmi, log);
    var physical = await FindPhysicalDiskAsync(disk.Number);
    var startedAt = DateTimeOffset.Now;
    DiskWipeResult? result = null;
    try
    {
        // The wipe takes the volumes down itself (lock, dismount, then delete the partitions), so the
        // gate doesn't hold locks that would stand in the way of that.
        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(disk.Number, identity, $"{passes}-pass wipe", LockVolumes: false),
            wmi, backup, log,
            async token =>
            {
                startedAt = DateTimeOffset.Now;
                result = await DiskWipeService.WipeDiskAsync(
                    disk, passes, wmi, runner, log, json ? null : CliWipeProgress(), token);
            });

        if (!json) Console.Error.WriteLine();
        WriteEraseReport(reportPath,
            EraseReport.FromWipe(disk, physical, passes, result, null, startedAt, DateTimeOffset.Now));
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Target = identity,
                result!.Passes,
                result.PassesCompleted,
                result.BytesWritten,
                result.ReadBack?.BytesRead,
                result.ReadBack?.NonZeroBytes,
                result.ReadBack?.FirstNonZeroOffset,
                result.ReadBack?.ReadFailedOffset,
                result.Wiped
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.WriteLine(result!.Summary(disk.Number));

        return result.Wiped ? CliExit.Success : CliExit.OperationFailed;
    }
    catch (Exception ex)
    {
        WriteEraseReport(reportPath,
            EraseReport.FromWipe(disk, physical, passes, result, ex, startedAt, DateTimeOffset.Now));
        return CliError.Failed(json, $"Wipe failed: {ex.Message}");
    }
}

async Task<PhysicalDiskInfo?> FindPhysicalDiskAsync(int diskNumber)
{
    var deviceId = diskNumber.ToString(CultureInfo.InvariantCulture);
    return (await wmi.GetPhysicalDisksAsync()).FirstOrDefault(p => p.DeviceId == deviceId);
}

// --report writes the erase record (JSON plus a printable page). It goes to stderr like the progress, so
// --json output stays one document.
void WriteEraseReport(string? path, EraseReport report)
{
    if (path is null)
        return;
    try
    {
        var (jsonPath, htmlPath) = EraseReportWriter.Write(report, path);
        Console.Error.WriteLine($"Erase report saved: {jsonPath} and {htmlPath}");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
        Console.Error.WriteLine($"Erase report not saved: {ex.Message}");
    }
}

async Task<int> SanitizeDiskAsync(
    DiskInfo disk, DiskIdentitySnapshot identity, SecureEraseService.SanitizeMethod method, bool apply, string? reportPath)
{
    if (!SecureEraseService.CanSanitizeDisk(disk, await wmi.GetPhysicalDisksAsync(), out var reason))
        return CliError.Blocked(json, reason);

    try
    {
        await SecureEraseService.ValidateTargetAsync(disk, wmi, SecureEraseService.IsRunningInWinPE());
    }
    catch (InvalidOperationException ex)
    {
        return CliError.Blocked(json, ex.Message);
    }

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Target = identity, Sanitize = method.ToString(), WillApply = apply
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine($"NVMe sanitize ({method}) of Disk {disk.Number}, carried out by the drive's firmware");
        Console.WriteLine(disk.ConfirmationSummary);
        Console.WriteLine("Every partition and file on the disk is erased. This cannot be undone.");
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to execute.");
        return 0;
    }

    Console.Error.Write(
        $"\nWARNING: every byte on Disk {disk.Number} will be destroyed. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    var backup = new PartitionTableBackup(wmi, log);
    var physical = await FindPhysicalDiskAsync(disk.Number);
    var startedAt = DateTimeOffset.Now;
    SanitizeResult? result = null;
    try
    {
        IProgress<double>? progress = json
            ? null
            : new Progress<double>(percent => Console.Error.Write($"\rSanitizing: {Math.Floor(percent)}% done, as reported by the drive   "));
        // The sanitize locks and dismounts the volumes itself and holds them until the drive answers.
        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(disk.Number, identity, "NVMe sanitize", LockVolumes: false),
            wmi, backup, log,
            async token =>
            {
                startedAt = DateTimeOffset.Now;
                result = await SecureEraseService.SanitizeAsync(disk, method, wmi, log, progress, token);
            });

        if (!json) Console.Error.WriteLine();
        WriteEraseReport(reportPath,
            EraseReport.FromSanitize(disk, physical, method, result, null, startedAt, DateTimeOffset.Now));
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Target = identity,
                Sanitize = method.ToString(),
                State = result!.Status?.State.ToString(),
                result.Status?.PercentComplete,
                result.Status?.GlobalDataErased,
                result.Completed
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
            Console.WriteLine(result!.Summary(disk.Number));

        if (result.Completed) return CliExit.Success;
        return result.Status?.State == SanitizeState.InProgress ? CliExit.CompletedWithWarnings : CliExit.OperationFailed;
    }
    catch (Exception ex)
    {
        WriteEraseReport(reportPath,
            EraseReport.FromSanitize(disk, physical, method, result, ex, startedAt, DateTimeOffset.Now));
        return CliError.Failed(json, $"Sanitize failed: {ex.Message}");
    }
}

async Task<int> SurfaceScanAsync()
{
    var diskNum = ParseDiskArg();
    var volumeText = ParseStringArg("--volume")?.TrimEnd(':');
    var slowText = ParseStringArg("--slow-ms");

    if (diskNum.HasValue == (volumeText is not null))
        return CliError.Usage(json, "Give either --disk N or --volume X.");
    if (volumeText is not null && (volumeText.Length != 1 || !char.IsAsciiLetter(volumeText[0])))
        return CliError.Usage(json, "--volume must be a single drive letter.");

    var slowMs = (int)SurfaceScanService.DefaultSlowLimit.TotalMilliseconds;
    if (slowText is not null && (!int.TryParse(slowText, out slowMs) || slowMs < 1))
        return CliError.Usage(json, "--slow-ms must be a whole number of milliseconds, 1 or more.");

    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    var progress = json
        ? null
        : new Progress<SurfaceScanProgress>(p => Console.Error.Write(
            $"\rRead {SizeUtil.Format(p.BytesDone)} of {SizeUtil.Format(p.TotalBytes)} ({p.PercentComplete:F1}%)   "));

    Console.CancelKeyPress += cancelHandler;
    SurfaceScanReport report;
    try
    {
        var slowLimit = TimeSpan.FromMilliseconds(slowMs);
        report = diskNum.HasValue
            ? await SurfaceScanService.ScanDiskAsync(diskNum.Value, log, progress, cts.Token, slowLimit)
            : await SurfaceScanService.ScanVolumeAsync(volumeText![0], log, progress, cts.Token, slowLimit);
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Surface scan failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }

    if (!json) Console.Error.WriteLine();
    var reportPath = SurfaceScanService.SaveReport(report);
    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            report.Target,
            report.TotalBytes,
            report.BytesScanned,
            report.Stopped,
            SlowLimitMs = slowMs,
            ElapsedSeconds = Math.Round(report.Elapsed.TotalSeconds, 1),
            Unreadable = report.Unreadable.Select(r => new { r.Offset, r.Length }),
            SlowReads = report.SlowReads.Select(s => new { s.Offset, s.Length, Milliseconds = (long)s.Duration.TotalMilliseconds }),
            report.Clean,
            ReportPath = reportPath
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine(report.FormatReport());
        Console.WriteLine($"Report saved to {reportPath}");
    }

    if (report.Stopped) return 130;
    return report.Clean ? CliExit.Success : CliExit.CompletedWithWarnings;
}

async Task<int> CapacityCheckAsync()
{
    var diskNum = ParseDiskArg();
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
    var restorePath = ParseStringArg("--restore");
    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");

    var disk = (await wmi.GetDisksAsync()).FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null) return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");
    if (restorePath is not null && !File.Exists(restorePath))
        return CliError.NotFound(json, $"Recovery file not found: {restorePath}");
    if (restorePath is null &&
        CapacityCheckService.GetRefusal(disk, await wmi.GetPartitionsAsync(disk.Number)) is { } refusal)
        return CliError.Blocked(json, refusal);

    if (!json)
    {
        PrintTargetIdentity(disk);
        Console.WriteLine(restorePath is null
            ? $"Writes test data to about {CapacityCheckService.BlocksPerPass} spots across the disk, reads it back and puts the original data back."
            : $"Writes the blocks saved in {restorePath} back to the disk.");
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to run it.");
        return CliExit.Success;
    }

    Console.Error.Write($"\nDon't unplug Disk {disk.Number} until this finishes. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    // Ctrl+C asks the check to stop rather than ending the process, so the blocks written so far are
    // put back before it exits.
    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    var progress = json
        ? null
        : new Progress<CapacityCheckProgress>(p => Console.Error.Write(
            $"\rPass {p.Pass}: {p.Step.ToString().ToLowerInvariant()} ({p.PercentComplete:F0}%)      "));

    var backup = new PartitionTableBackup(wmi, log);
    Console.CancelKeyPress += cancelHandler;
    try
    {
        if (restorePath is not null)
        {
            var count = await CapacityCheckService.RestoreFromFileAsync(restorePath, disk, wmi, backup, log, cts.Token);
            if (json)
                Console.WriteLine(JsonSerializer.Serialize(new { Disk = disk.Number, RestoredBlocks = count, File = restorePath }));
            else
                Console.WriteLine($"Put {count} saved block(s) back on Disk {disk.Number}.");
            return CliExit.Success;
        }

        var result = await CapacityCheckService.CheckDiskAsync(disk, wmi, backup, log, progress, cts.Token);
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Disk = disk.Number,
                result.ReportedBytes,
                result.RealBytes,
                result.FirstBadOffset,
                result.BlocksTested,
                result.Passes,
                result.Genuine
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
        {
            Console.Error.WriteLine();
            Console.WriteLine(result.Summary(disk.Number));
        }
        return result.Genuine ? CliExit.Success : CliExit.CompletedWithWarnings;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("\nStopped. The blocks written so far were put back.");
        return 130;
    }
    catch (InvalidOperationException ex)
    {
        return CliError.Blocked(json, ex.Message);
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Capacity check failed: {ex.Message}");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

async Task<int> MovePartitionAsync()
{
    var diskNum = ParseDiskArg();
    var partNum = ParseIntArg("--partition");
    var startMbText = ParseStringArg("--start-mb");
    var resume = args.Contains("--resume", StringComparer.OrdinalIgnoreCase);
    var apply = args.Contains("--apply", StringComparer.OrdinalIgnoreCase);
    if (!diskNum.HasValue) return CliError.Usage(json, "--disk N required.");

    long startMb = 0;
    if (!resume)
    {
        if (!partNum.HasValue || startMbText is null)
            return CliError.Usage(json, "--partition P and --start-mb M required, or --resume.");
        if (!long.TryParse(startMbText, NumberStyles.None, CultureInfo.InvariantCulture, out startMb) || startMb < 1)
            return CliError.Usage(json, "--start-mb must be a whole number of megabytes, 1 or more.");
    }

    var disk = (await wmi.GetDisksAsync()).FirstOrDefault(d => d.Number == diskNum.Value);
    if (disk is null) return CliError.NotFound(json, $"Disk {diskNum.Value} not found.");

    PartitionMoveJournal journal;
    PartitionInfo? partition = null;
    try
    {
        if (resume)
        {
            var saved = PartitionMoveRunner.JournalFor(disk.Number).Load();
            if (saved is null)
                return CliError.NotFound(json, CoreStrings.Format("MoveNothingToResume", disk.Number));
            journal = saved;
        }
        else
        {
            partition = (await wmi.GetPartitionsAsync(disk.Number)).FirstOrDefault(p => p.PartitionNumber == partNum!.Value);
            if (partition is null)
                return CliError.NotFound(json, $"Partition {partNum} not found on Disk {disk.Number}.");
            journal = await PartitionMoveRunner.PlanAsync(disk, partition, startMb * 1024 * 1024, wmi);
        }
    }
    catch (InvalidOperationException ex)
    {
        return CliError.Blocked(json, ex.Message);
    }

    var sectorSize = journal.SectorSize;
    string At(long lba) => SizeUtil.Format(lba * sectorSize);
    var resumeHint = $"pp move-partition --disk {disk.Number} --resume --apply";
    if (!json)
    {
        PrintTargetIdentity(disk);
        Console.WriteLine(partition is null
            ? $"Finishes moving a partition from {At(journal.OldStartLba)} to {At(journal.NewStartLba)} into the disk " +
              $"({journal.ChunksDone} of {journal.ChunkCount} chunks already copied)."
            : $"Moves partition {partition.PartitionNumber} ({partition.LetterDisplay}, {partition.FileSystemDisplay}, {partition.SizeText}) " +
              $"from {At(journal.OldStartLba)} to {At(journal.NewStartLba)} into the disk.");
        if (journal.Overlaps)
            Console.WriteLine($"The new place overlaps the old one, so the volume can't be opened until the move finishes. If it stops, run {resumeHint}.");
    }

    if (!apply)
    {
        Console.Error.WriteLine("\nDry run. Add --apply to run it.");
        return CliExit.Success;
    }

    Console.Error.Write($"\nKeep Disk {disk.Number} connected and the PC powered until this finishes. Type YES to confirm: ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "YES", StringComparison.Ordinal))
        return CliError.Cancelled(json);

    // Ctrl+C stops the copy between chunks; the journal then finishes it with --resume.
    using var cts = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    Action<long, long>? progress = json
        ? null
        : (done, total) => Console.Error.Write(
            $"\rCopied {SizeUtil.Format(done * sectorSize)} of {SizeUtil.Format(total * sectorSize)} ({100.0 * done / total:F1}%)   ");

    Console.CancelKeyPress += cancelHandler;
    try
    {
        await PartitionMoveRunner.RunAsync(disk, journal, wmi, new PartitionTableBackup(wmi, log), runner, log, progress, cts.Token);
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Disk = disk.Number,
                journal.Table,
                OldOffset = journal.OldStartLba * sectorSize,
                NewOffset = journal.NewStartLba * sectorSize,
                Size = journal.SectorCount * sectorSize,
                journal.FileSystem
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
        {
            Console.Error.WriteLine();
            Console.WriteLine($"Moved. The partition starts {At(journal.NewStartLba)} into Disk {disk.Number} now.");
        }
        return CliExit.Success;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine(journal.Overlaps
            ? $"\nStopped between chunks. The volume can't be opened until the move finishes: run {resumeHint}."
            : $"\nStopped between chunks. The partition is still at its old place; run {resumeHint} to finish the move.");
        return 130;
    }
    catch (InvalidOperationException ex)
    {
        return CliError.Blocked(json, ex.Message);
    }
    catch (Exception ex)
    {
        return CliError.Failed(json, $"Partition move failed: {ex.Message}. Once the disk is back, run {resumeHint} to finish it.");
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

static IProgress<DiskWipeProgress> CliWipeProgress() =>
    new Progress<DiskWipeProgress>(p => Console.Error.Write(
        p.Phase == DiskWipePhase.Writing
            ? $"\rPass {p.Pass}/{p.Passes}: {SizeUtil.Format(p.BytesDone)} of {SizeUtil.Format(p.TotalBytes)} written ({p.PercentComplete:F1}%)   "
            : $"\rReading back: {SizeUtil.Format(p.BytesDone)} of {SizeUtil.Format(p.TotalBytes)} ({p.PercentComplete:F1}%)   "));

async Task<int> ShrinkBlockersAsync()
{
    var drive = ParseStringArg("--drive");
    if (string.IsNullOrWhiteSpace(drive) || drive.TrimEnd(':').Length != 1)
        return CliError.Usage(json, "--drive X required (a single drive letter).");

    var letter = char.ToUpperInvariant(drive.TrimEnd(':')[0]);
    if (letter is < 'A' or > 'Z')
        return CliError.Usage(json, "--drive must be a single letter A-Z.");

    // Supplementary context only. Get-PartitionSupportedSize needs elevation, and the blocker report is
    // still worth printing without it rather than failing the whole command.
    long min = 0, max = 0;
    try
    {
        (min, max) = await wmi.GetPartitionSupportedSizeAsync(letter);
    }
    catch (Exception ex)
    {
        log.Log($"Shrink range unavailable for {letter}: {ex.Message}");
    }

    var bytesPerCluster = await ReadBytesPerClusterAsync(letter);
    var blocker = await ShrinkBlockerService.FindLatestBlockerAsync(letter, runner, log);

    if (blocker is null)
    {
        if (json)
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Drive = $"{letter}:",
                MinimumSize = min,
                MaximumSize = max,
                BytesPerCluster = bytesPerCluster,
                Blocker = (object?)null,
                Detail = "Windows has not recorded a shrink analysis for this volume yet. " +
                         "Attempt a shrink from Disk Management or PartitionPilot, then run this again."
            }, new JsonSerializerOptions { WriteIndented = true }));
        else
        {
            Console.WriteLine(max > 0
                ? $"Drive {letter}: shrink floor {SizeUtil.Format(min)} of {SizeUtil.Format(max)}."
                : $"Drive {letter}: shrink range unavailable (run elevated to read it).");
            Console.WriteLine("No shrink analysis has been recorded for this volume yet.");
            Console.WriteLine("Attempt a shrink first; Windows logs what blocked it, and this command reads that record.");
        }
        return 0;
    }

    if (json)
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Drive = $"{letter}:",
            MinimumSize = min,
            MaximumSize = max,
            BytesPerCluster = bytesPerCluster,
            Blocker = new
            {
                blocker.FilePath,
                Kind = blocker.Kind.ToString(),
                blocker.LastClusterOfFile,
                blocker.ShrinkTargetLcn,
                blocker.BlockedClusters,
                BlockedBytes = blocker.BlockedBytes(bytesPerCluster),
                blocker.NtfsFileFlags,
                blocker.Remedy,
                blocker.QueryClusterCommand
            }
        }, new JsonSerializerOptions { WriteIndented = true }));
    else
    {
        Console.WriteLine(max > 0
            ? $"Drive {letter}: shrink floor {SizeUtil.Format(min)} of {SizeUtil.Format(max)}."
            : $"Drive {letter}: shrink range unavailable (run elevated to read it).");
        Console.WriteLine();
        Console.WriteLine(ShrinkBlockerService.FormatReport(blocker, bytesPerCluster, min));
    }

    return 0;
}

async Task<int> ReadBytesPerClusterAsync(char letter)
{
    try
    {
        var text = await runner.RunPowerShellAsync(
            $"(Get-Volume -DriveLetter '{letter}').AllocationUnitSize");
        return int.TryParse(text.Trim(), out var size) && size > 0 ? size : 4096;
    }
    catch
    {
        return 4096;
    }
}

static string Trunc(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
