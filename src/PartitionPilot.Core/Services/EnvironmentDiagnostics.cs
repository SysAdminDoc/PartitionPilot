using System.IO;
using System.Management;
using System.Security.Principal;
using System.Text.Json;

namespace PartitionPilot;

public class DiagnosticCheck
{
    public string Category { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "Unknown";
    public string Detail { get; set; } = "";
    public string Remediation { get; set; } = "";

    public bool IsOk => Status == "OK";
}

public static class EnvironmentDiagnostics
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static async Task<List<DiagnosticCheck>> RunAllAsync(
        IProcessRunner runner,
        IActivityLog log,
        bool includeRescueChecks = false,
        IShadowCopyProvider? shadowCopyProvider = null)
    {
        var checks = new List<DiagnosticCheck>();

        checks.Add(CheckElevation());
        checks.Add(CheckDotNetVersion());
        checks.Add(CheckWindowsVersion());
        checks.AddRange(CheckWmiNamespaces());
        checks.AddRange(await CheckNativeToolsAsync(runner, log, shadowCopyProvider ?? new WmiShadowCopyProvider()));
        checks.Add(CheckDiskSpdCache());
        checks.Add(CheckDataDirectory());
        if (includeRescueChecks)
            checks.AddRange(await RunRescueAsync(runner, log));

        return checks;
    }

    public static async Task<List<DiagnosticCheck>> RunRescueAsync(IProcessRunner runner, IActivityLog log)
    {
        var checks = new List<DiagnosticCheck>
        {
            CheckWinPeRuntime(),
            CheckWmiClass(@"\\.\root\Microsoft\Windows\Storage", "MSFT_Disk", "WinPE Storage API", "MSFT_Disk enumeration"),
            CheckWmiScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption", "WinPE BitLocker WMI", "BitLocker provider")
        };

        checks.Add(await CheckNativeToolPathAsync(runner, log, "diskpart.exe", "WinPE DiskPart", "Partition scripting"));
        checks.Add(await CheckNativeToolPathAsync(runner, log, "dism.exe", "WinPE DISM", "WIM capture/apply"));
        checks.Add(await CheckNativeToolPathAsync(runner, log, "manage-bde.exe", "WinPE BitLocker Tool", "BitLocker unlock/status"));
        checks.Add(await CheckNativeToolPathAsync(runner, log, "bcdboot.exe", "WinPE BCDBoot", "Boot repair"));

        return checks;
    }

    public static bool IsWinPeRuntime(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<bool>? miniNtRegistryExists = null)
    {
        getEnvironmentVariable ??= Environment.GetEnvironmentVariable;
        miniNtRegistryExists ??= MiniNtRegistryExists;

        var systemDrive = getEnvironmentVariable("SystemDrive") ?? "";
        return systemDrive.Equals("X:", StringComparison.OrdinalIgnoreCase) || miniNtRegistryExists();
    }

    public static DiagnosticCheck CheckWinPeRuntime(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<bool>? miniNtRegistryExists = null)
    {
        var isWinPe = IsWinPeRuntime(getEnvironmentVariable, miniNtRegistryExists);
        return new DiagnosticCheck
        {
            Category = "WinPE Rescue",
            Name = "WinPE Runtime",
            Status = isWinPe ? "OK" : "Info",
            Detail = isWinPe
                ? "Running in Windows Preinstallation Environment"
                : "Not running in WinPE; rescue prerequisites are being checked against the current Windows environment",
            Remediation = isWinPe ? "" : "Boot the rescue media and run `pp diagnostics --rescue` again for final validation"
        };
    }

    public static string FormatReport(List<DiagnosticCheck> checks)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("PartitionPilot Environment Diagnostics");
        sb.AppendLine(new string('=', 50));
        sb.AppendLine();

        string? lastCategory = null;
        foreach (var check in checks)
        {
            if (check.Category != lastCategory)
            {
                if (lastCategory is not null) sb.AppendLine();
                sb.AppendLine($"[{check.Category}]");
                lastCategory = check.Category;
            }

            var icon = check.IsOk ? "OK" : "!!";
            sb.AppendLine($"  [{icon}] {check.Name}: {check.Detail}");
            if (!check.IsOk && !string.IsNullOrEmpty(check.Remediation))
                sb.AppendLine($"       Fix: {check.Remediation}");
        }

        return sb.ToString();
    }

    public static string FormatJson(List<DiagnosticCheck> checks) =>
        JsonSerializer.Serialize(checks, JsonOpts);

    private static DiagnosticCheck CheckElevation()
    {
        bool isAdmin;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { isAdmin = false; }

        return new DiagnosticCheck
        {
            Category = "System",
            Name = "Administrator Privileges",
            Status = isAdmin ? "OK" : "Warning",
            Detail = isAdmin ? "Running elevated — disk operations available" : "Not elevated — disk operations will fail",
            Remediation = isAdmin ? "" : "Re-launch PartitionPilot as Administrator or use Elevate button"
        };
    }

    private static DiagnosticCheck CheckDotNetVersion()
    {
        return new DiagnosticCheck
        {
            Category = "System",
            Name = ".NET Runtime",
            Status = "OK",
            Detail = $".NET {Environment.Version} on {Environment.OSVersion.VersionString}"
        };
    }

    /// <summary>The Windows facts the version check needs, from the registry's CurrentVersion key.</summary>
    public sealed record WindowsVersionInfo(int Build, int Revision, string EditionId, string ProductName, string DisplayVersion);

    // .NET 10's supported OS list (dotnet/core release-notes/10.0/supported-os.md) names Windows 10 only as
    // "10 21H2 (E), 10 21H2 (IoT), 10 1809 (E), 10 1607 (E)": the LTSC 2021, IoT LTSC 2021, LTSC 2019 and
    // LTSB 2016 builds. Windows 11 is 24H2 and later, plus 23H2 in Enterprise, Education and IoT.
    private static readonly int[] Windows10LtscBuilds = [19044, 17763, 14393];
    private const int Windows11FirstBuild = 22000;
    private const int Windows11_23H2Build = 22631;
    private const int Windows11_24H2Build = 26100;
    private const int Windows10_2004Build = 19041;
    private const int Windows10_22H2Build = 19045;

    public static WindowsVersionInfo ReadWindowsVersion()
    {
        var build = Environment.OSVersion.Version.Build;
        int revision = 0;
        string edition = "", product = "", display = "";
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is not null)
            {
                if (int.TryParse(key.GetValue("CurrentBuildNumber") as string, out var registryBuild))
                    build = registryBuild;
                revision = key.GetValue("UBR") is int ubr ? ubr : 0;
                edition = key.GetValue("EditionID") as string ?? "";
                product = key.GetValue("ProductName") as string ?? "";
                display = key.GetValue("DisplayVersion") as string ?? key.GetValue("ReleaseId") as string ?? "";
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            // The build from the OS version is still enough to tell Windows 10 from 11.
        }
        return new WindowsVersionInfo(build, revision, edition, product, display);
    }

    public static DiagnosticCheck CheckWindowsVersion(WindowsVersionInfo? os = null)
    {
        os ??= ReadWindowsVersion();
        var isWindows11 = os.Build >= Windows11FirstBuild;

        // ProductName still says "Windows 10" on Windows 11.
        var product = string.IsNullOrWhiteSpace(os.ProductName) ? "Windows" : os.ProductName.Trim();
        if (isWindows11)
            product = product.Replace("Windows 10", "Windows 11", StringComparison.OrdinalIgnoreCase);
        var version = string.IsNullOrWhiteSpace(os.DisplayVersion) ? "" : $" {os.DisplayVersion.Trim()}";
        var edition = string.IsNullOrWhiteSpace(os.EditionId) ? "" : $", edition {os.EditionId}";
        var detail = $"{product}{version} (build {os.Build}.{os.Revision}{edition})";

        var isLtsc = os.EditionId.StartsWith("EnterpriseS", StringComparison.OrdinalIgnoreCase) ||
                     os.EditionId.StartsWith("IoTEnterpriseS", StringComparison.OrdinalIgnoreCase);
        var isBusinessEdition = os.EditionId.StartsWith("Enterprise", StringComparison.OrdinalIgnoreCase) ||
                                os.EditionId.StartsWith("Education", StringComparison.OrdinalIgnoreCase) ||
                                os.EditionId.StartsWith("IoTEnterprise", StringComparison.OrdinalIgnoreCase);

        string note;
        if (isWindows11)
        {
            note = os.Build >= Windows11_24H2Build || (os.Build >= Windows11_23H2Build && isBusinessEdition)
                ? ""
                : "This Windows 11 version is past its end of servicing and outside .NET 10's supported list. " +
                  "Install the latest Windows 11 feature update.";
        }
        else if (isLtsc && Windows10LtscBuilds.Contains(os.Build))
        {
            note = "";
            detail += " - an LTSC edition on .NET 10's supported list";
        }
        else if (os.Build == Windows10_22H2Build)
        {
            note = "PartitionPilot runs here, but .NET 10 supports Windows 10 only in its LTSC and IoT LTSC editions. " +
                   "Windows 10 22H2 gets security updates through Extended Security Updates until October 12, 2027. " +
                   "Plan a move to Windows 11 before then.";
        }
        else
        {
            note = "This Windows 10 version no longer gets security updates, and .NET 10 supports Windows 10 only in " +
                   "its LTSC and IoT LTSC editions. Move to Windows 11, or to Windows 10 22H2 for Extended Security Updates.";
        }

        var oldBuild = os.Build < Windows10_2004Build;
        if (oldBuild)
            note = (note + " Some features need Windows 10 version 2004 or later.").Trim();

        return new DiagnosticCheck
        {
            Category = "System",
            Name = "Windows Build",
            Status = oldBuild ? "Warning" : note.Length == 0 ? "OK" : "Info",
            Detail = detail,
            Remediation = note
        };
    }

    private static List<DiagnosticCheck> CheckWmiNamespaces()
    {
        var checks = new List<DiagnosticCheck>();

        checks.Add(CheckWmiScope(@"\\.\root\Microsoft\Windows\Storage", "WMI Storage", "Storage Management API (disks, partitions, volumes)"));
        checks.Add(CheckWmiScope(@"\\.\root\CIMV2", "WMI CIM", "CIM provider (reliability counters, system info)"));
        checks.Add(CheckWmiScope(@"\\.\root\CIMV2\Security\MicrosoftVolumeEncryption", "WMI BitLocker", "BitLocker encryption status"));

        return checks;
    }

    private static DiagnosticCheck CheckWmiScope(string scopePath, string name, string description)
    {
        try
        {
            var scope = new ManagementScope(scopePath);
            scope.Connect();
            return new DiagnosticCheck
            {
                Category = "WMI Providers",
                Name = name,
                Status = "OK",
                Detail = $"{description} — connected"
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticCheck
            {
                Category = "WMI Providers",
                Name = name,
                Status = "Error",
                Detail = $"{description} — {ex.Message}",
                Remediation = "Ensure the WMI service is running and the provider is registered"
            };
        }
    }

    private static DiagnosticCheck CheckWmiClass(string scopePath, string className, string name, string description)
    {
        try
        {
            var scope = new ManagementScope(scopePath);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM {className}"));
            searcher.Options.Timeout = TimeSpan.FromSeconds(5);
            using var results = searcher.Get();
            var count = results.Cast<ManagementBaseObject>().Count();

            return new DiagnosticCheck
            {
                Category = "WinPE Rescue",
                Name = name,
                Status = "OK",
                Detail = $"{description} - returned {count} object(s)"
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticCheck
            {
                Category = "WinPE Rescue",
                Name = name,
                Status = "Error",
                Detail = $"{description} - {ex.Message}",
                Remediation = "Add WinPE-WMI and WinPE-StorageWMI optional components, then rebuild the rescue media"
            };
        }
    }

    private static async Task<List<DiagnosticCheck>> CheckNativeToolsAsync(
        IProcessRunner runner, IActivityLog log, IShadowCopyProvider shadowCopyProvider)
    {
        var checks = new List<DiagnosticCheck>();

        checks.Add(await CheckToolAsync(runner, log, "diskpart", "/?", "DiskPart", "Partition management"));
        checks.Add(await CheckToolAsync(runner, log, "powershell.exe", "-NoProfile -Command \"$PSVersionTable.PSVersion.ToString()\"", "PowerShell", "Script execution"));
        checks.Add(await CheckToolAsync(runner, log, "dism.exe", "/?", "DISM", "Image capture/apply"));
        checks.Add(await CheckToolAsync(runner, log, "vssadmin", "list providers", "VSS", "Volume Shadow Copy"));
        checks.Add(await CheckVssWriterHealthAsync(runner, log));
        checks.Add(await CheckVssShadowCopyCreationAsync(shadowCopyProvider, log));
        checks.Add(await CheckToolAsync(runner, log, "chkdsk.exe", "/?", "chkdsk", "Filesystem repair"));
        checks.Add(await CheckSmartctlAsync(runner, log));

        return checks;
    }

    public static async Task<DiagnosticCheck> CheckSmartctlAsync(
        IProcessRunner runner, IActivityLog log, SmartctlLocation? smartctl = null)
    {
        var info = await SmartTestService.GetSmartctlInfoAsync(runner, log, smartctl);
        return new DiagnosticCheck
        {
            Category = "Native Tools",
            Name = "smartctl",
            Status = info.IsAvailable ? "OK" : "Error",
            Detail = info.IsAvailable
                ? $"SMART self-tests available - version {info.Version}, path: {info.Path}"
                : info.Detail,
            Remediation = info.IsAvailable ? "" : info.Remediation
        };
    }

    /// <summary>
    /// Proves a shadow copy can be created, not merely that a provider is registered. Listing providers or
    /// writers passes on client Windows even when creation is impossible, which is how a dead VSS capture
    /// path went unnoticed through several releases.
    /// </summary>
    private static async Task<DiagnosticCheck> CheckVssShadowCopyCreationAsync(
        IShadowCopyProvider provider, IActivityLog log)
    {
        var volumeLetter = GetSystemVolumeLetter();
        var probe = await VssSnapshotService.ProbeCreationAsync(volumeLetter, provider, log);

        return new DiagnosticCheck
        {
            Category = "Native Tools",
            Name = "VSS Shadow Copy Creation",
            Status = probe.CanCreate ? "OK" : "Error",
            Detail = probe.CanCreate
                ? $"{probe.Detail} This check creates and removes a real shadow copy on {volumeLetter}: to prove capture would work."
                : $"Cannot create a shadow copy on {volumeLetter}: — image capture would fall back to an inconsistent live copy. {probe.Detail}",
            Remediation = probe.Remediation
        };
    }

    private static char GetSystemVolumeLetter()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        return !string.IsNullOrEmpty(root) && char.IsLetter(root[0])
            ? char.ToUpperInvariant(root[0])
            : 'C';
    }

    private static async Task<DiagnosticCheck> CheckVssWriterHealthAsync(IProcessRunner runner, IActivityLog log)
    {
        try
        {
            var report = await VssSnapshotService.CheckWriterHealthAsync(runner, log);
            return new DiagnosticCheck
            {
                Category = "Native Tools",
                Name = "VSS Writers",
                Status = report.IsHealthy ? "OK" : "Error",
                Detail = report.Summary,
                Remediation = report.IsHealthy
                    ? ""
                    : "Run `vssadmin list writers` in an elevated terminal, resolve failed writers, then retry image capture"
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticCheck
            {
                Category = "Native Tools",
                Name = "VSS Writers",
                Status = "Error",
                Detail = $"Could not list VSS writers: {ex.Message}",
                Remediation = "Ensure the Volume Shadow Copy service is available and run diagnostics from an elevated session"
            };
        }
    }

    private static async Task<DiagnosticCheck> CheckToolAsync(IProcessRunner runner, IActivityLog log,
        string tool, string args, string name, string description)
    {
        try
        {
            await runner.RunExeAsync(tool, args, log, ignoreStderrOnSuccess: true);
            return new DiagnosticCheck
            {
                Category = "Native Tools",
                Name = name,
                Status = "OK",
                Detail = $"{description} — available"
            };
        }
        catch
        {
            return new DiagnosticCheck
            {
                Category = "Native Tools",
                Name = name,
                Status = "Error",
                Detail = $"{description} — not found or failed",
                Remediation = $"Ensure {tool} is on the system PATH"
            };
        }
    }

    private static async Task<DiagnosticCheck> CheckNativeToolPathAsync(
        IProcessRunner runner,
        IActivityLog log,
        string tool,
        string name,
        string description)
    {
        var system32Path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32",
            tool);
        if (File.Exists(system32Path))
        {
            return new DiagnosticCheck
            {
                Category = "WinPE Rescue",
                Name = name,
                Status = "OK",
                Detail = $"{description} - available at {system32Path}"
            };
        }

        try
        {
            var output = await runner.RunExeAsync("where.exe", tool, log, ignoreStderrOnSuccess: true);
            var path = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? tool;
            return new DiagnosticCheck
            {
                Category = "WinPE Rescue",
                Name = name,
                Status = "OK",
                Detail = $"{description} - available at {path}"
            };
        }
        catch
        {
            return new DiagnosticCheck
            {
                Category = "WinPE Rescue",
                Name = name,
                Status = "Error",
                Detail = $"{description} - {tool} not found",
                Remediation = $"Add the WinPE optional component that provides {tool}, or copy it into the rescue image PATH"
            };
        }
    }

    private static DiagnosticCheck CheckDiskSpdCache()
    {
        var cacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "PartitionPilot", "tools");
        var diskSpdPath = Path.Combine(cacheDir, "diskspd.exe");

        if (File.Exists(diskSpdPath))
        {
            return new DiagnosticCheck
            {
                Category = "Tools Cache",
                Name = "DiskSpd",
                Status = "OK",
                Detail = $"Cached at {diskSpdPath}"
            };
        }

        return new DiagnosticCheck
        {
            Category = "Tools Cache",
            Name = "DiskSpd",
            Status = "Info",
            Detail = "Not cached — will download from GitHub on first benchmark",
            Remediation = "Run a benchmark to trigger DiskSpd download, or pre-place diskspd.exe in ProgramData/PartitionPilot/tools"
        };
    }

    private static DiagnosticCheck CheckDataDirectory()
    {
        var programData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PartitionPilot");
        try
        {
            Directory.CreateDirectory(programData);
            var testFile = Path.Combine(programData, ".diag_test");
            File.WriteAllText(testFile, "test");
            File.Delete(testFile);
            return new DiagnosticCheck
            {
                Category = "Storage",
                Name = "Data Directory",
                Status = "OK",
                Detail = $"{programData} — writable"
            };
        }
        catch (Exception ex)
        {
            return new DiagnosticCheck
            {
                Category = "Storage",
                Name = "Data Directory",
                Status = "Error",
                Detail = $"{programData} — {ex.Message}",
                Remediation = "Ensure the application has write access to the ProgramData directory"
            };
        }
    }

    internal static bool MiniNtRegistryExists()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\MiniNT");
            return key is not null;
        }
        catch
        {
            return false;
        }
    }
}
