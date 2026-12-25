using System.IO;

namespace PartitionPilot.Tests;

/// <summary>
/// Every data path follows the portable marker. Each feature used to build its own ProgramData path, and the
/// ones that skipped the marker check wrote into ProgramData from portable copies and from test runs.
/// </summary>
[Collection(ShellSettingsFileCollection.Name)] // reads ShellSettingsService.DirectoryOverride, which those tests set
public sealed class AppDataPathsTests : IDisposable
{
    private readonly string _exeDir = Path.Combine(Path.GetTempPath(), "pp-portable-" + Guid.NewGuid().ToString("N"));

    public AppDataPathsTests() => Directory.CreateDirectory(_exeDir);

    [Fact]
    public void WithTheMarker_EveryDataPathSitsNextToTheExe()
    {
        File.WriteAllText(Path.Combine(_exeDir, AppDataPaths.PortableMarker), "");

        var paths = new Dictionary<string, string>
        {
            ["journals"] = OperationJournalService.ResolveJournalDir(_exeDir),
            ["layout backups"] = PartitionTableBackup.ResolveBackupDir(_exeDir),
            ["SMART history"] = SmartHistoryService.ResolveHistoryDir(_exeDir),
            ["surface scan reports"] = SurfaceScanService.DefaultReportDirectory(_exeDir),
            ["recovery scan resume state"] = PartitionRecoveryScanner.GetDefaultResumeStatePath(1, _exeDir),
            ["DiskSpd cache"] = DiskSpdService.CacheDirectory(_exeDir),
            ["activity logs"] = ActivityLog.ResolveLogDir(_exeDir),
            ["shell settings"] = ShellSettingsService.ResolveDirectory(_exeDir),
            ["theme settings"] = ThemeService.ResolveSettingsDir(_exeDir),
            ["rated endurance"] = DiskHealthViewModel.GetRatedTbwPath("disk-1", _exeDir),
            ["health reports"] = DiskHealthViewModel.ReportDirectory(_exeDir),
        };

        var outside = paths.Where(p => !p.Value.StartsWith(_exeDir, StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{p.Key}: {p.Value}").ToList();
        Assert.Empty(outside);
    }

    [Fact]
    public void WithoutTheMarker_DataGoesToProgramData_AndTheTestHostItselfIsPortable()
    {
        Assert.Equal(AppDataPaths.MachineRoot, AppDataPaths.Root(_exeDir));
        Assert.Equal(Path.Combine(AppDataPaths.MachineRoot, "journals"), AppDataPaths.PathFor("journals", _exeDir));

        // The test host carries a portable.txt, so the suite never writes the real machine's ProgramData.
        Assert.True(AppDataPaths.IsPortable());
        Assert.StartsWith(AppContext.BaseDirectory, OperationJournalService.JournalDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith(AppContext.BaseDirectory, SmartHistoryService.ResolveHistoryDir(), StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => Directory.Delete(_exeDir, recursive: true);
}
