namespace PartitionPilot.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SimulationGuardCollection
{
    // The guard is process-wide, so these tests run alone: a parallel test would see it switched on.
    public const string Name = "Simulation guard";
}

// Disk 250 and drive Z: don't exist, so with the guard off every call below fails some other way.
// Only the guard throws SimulationModeException, before anything is opened or started.
[Collection(SimulationGuardCollection.Name)]
public sealed class SimulationGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pp_simguard_{Guid.NewGuid():N}");
    private readonly ActivityLog _log = new();

    public SimulationGuardTests()
    {
        Directory.CreateDirectory(_dir);
        SimulationGuard.IsActive = true;
    }

    public void Dispose()
    {
        SimulationGuard.IsActive = false;
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task ProcessRunner_StartsNothing()
    {
        var marker = Path.Combine(_dir, "ran.txt");
        var runner = new ProcessRunner();

        var refused = await Assert.ThrowsAsync<SimulationModeException>(() =>
            runner.RunExeAsync("cmd.exe", $"/c echo ran> \"{marker}\""));
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            runner.RunPowerShellAsync($"Set-Content -LiteralPath '{marker}' -Value ran"));
        await Assert.ThrowsAsync<SimulationModeException>(() => runner.RunDiskpartAsync("list disk"));

        Assert.False(File.Exists(marker));
        Assert.Equal(CoreStrings.Get("SimulationRefused"), refused.Message);
        Assert.DoesNotContain("[SimulationRefused]", refused.Message);
    }

    [Fact]
    public async Task RawDiskAndVolumePaths_Refuse()
    {
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            SectorCloneService.CloneAsync(250, 251, 1_048_576, 1_048_576, 512, _log));
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            SectorCloneService.VerifyAsync(250, 251, 1_048_576, _log));
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            SecureEraseService.ExecuteMultiPassWipeAsync(250, 3, new ProcessRunner(), _log, CancellationToken.None));
        Assert.Throws<SimulationModeException>(() =>
            SecureEraseService.ExecuteNvmeSanitize(250, SecureEraseService.SanitizeMethod.BlockErase, _log));
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            PartitionRecoveryScanner.ScanAsync(250, 1_048_576, _log));
        Assert.Throws<SimulationModeException>(() => MftScanner.ScanVolume('Z'));
        Assert.Throws<SimulationModeException>(() => VolumeLockService.TryLock('Z', _log));
        Assert.Throws<SimulationModeException>(() => VolumeLockService.RequireLock('Z', _log));
        await Assert.ThrowsAsync<SimulationModeException>(() => new WmiShadowCopyProvider().CreateAsync('Z'));
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            DiskSpdService.EnsureAvailableAsync(_log, CancellationToken.None));
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            DiskSpdService.RunProfilesAsync('Z', _log, new Progress<string>(), CancellationToken.None));
    }

    [Fact]
    public async Task ProcessRunner_RefusesBeforeWritingAScriptOrLoggingACommand()
    {
        var runner = new ProcessRunner();

        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<SimulationModeException>(() => runner.RunDiskpartAsync("list disk", _log, ct));
        await Assert.ThrowsAsync<SimulationModeException>(() => runner.RunPowerShellAsync("Get-Disk", _log, ct));

        Assert.Equal("", _log.FullText);
    }

    [Fact]
    public async Task MultiPassWipe_RefusesBeforeAnnouncingTheWipe()
    {
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            SecureEraseService.ExecuteMultiPassWipeAsync(250, 3, new ProcessRunner(), _log, CancellationToken.None));

        Assert.Equal("", _log.FullText);
    }

    [Fact]
    public void HealthReaders_ReportNoDataWithoutOpeningADisk()
    {
        // Disk 0 exists everywhere. Only a reader that answers for it with the guard off can show the guard working.
        SimulationGuard.IsActive = false;
        var nvmeAnswers = NvmeHealthService.EnrichSmartData(new SmartData(), 0);
        var ataAnswers = AtaHealthService.EnrichSmartData(new SmartData(), 0);
        SimulationGuard.IsActive = true;
        Assert.SkipWhen(!nvmeAnswers && !ataAnswers, "Neither health reader answers for disk 0 on this PC.");

        if (nvmeAnswers)
            Assert.False(NvmeHealthService.EnrichSmartData(new SmartData(), 0));
        if (ataAnswers)
            Assert.False(AtaHealthService.EnrichSmartData(new SmartData(), 0));
    }

    [Fact]
    public async Task SelfTest_IsRefusedInsteadOfReportedAsMissingSmartctl()
    {
        await Assert.ThrowsAsync<SimulationModeException>(() => SmartTestService.StartTestAsync(
            new PhysicalDiskInfo { DeviceId = "250" }, SmartTestType.Short, new ProcessRunner(), _log));
    }

    [Fact]
    public async Task Benchmark_RefusesWithoutFallingBackToTheBuiltInWriteTest()
    {
        var viewModel = new ToolsViewModel(new SimulatedDiskService(), new ProcessRunner(), _log, new NullDialogService());

        Assert.Throws<SimulationModeException>(() =>
            viewModel.RunBenchmarkCore('Z', new Progress<string>(), CancellationToken.None));
        await viewModel.RunBenchmarkAsync('Z');

        Assert.Equal(
            LocExtension.Format("BenchmarkFailed", CoreStrings.Get("SimulationRefused")),
            viewModel.BenchmarkResults);
        Assert.DoesNotContain("falling back", _log.FullText);
    }

    [Fact]
    public async Task PartitionTableSnapshots_OfSimulatedDisksStayOutOfTheBackupFolder()
    {
        var backupDir = Path.Combine(_dir, "backups");
        Directory.CreateDirectory(backupDir);
        var realSnapshot = Path.Combine(backupDir, "disk0_20260101_000000.json");
        File.WriteAllText(realSnapshot, "{}");
        var backup = new PartitionTableBackup(new SimulatedDiskService(), _log, backupDir);

        await backup.SaveSnapshotAsync(0);
        await Assert.ThrowsAsync<SimulationModeException>(() =>
            backup.SaveSnapshotForDestructiveOperationAsync(0, "Format", TestContext.Current.CancellationToken));

        Assert.Equal(new[] { realSnapshot }, Directory.GetFiles(backupDir));
        Assert.Equal("{}", File.ReadAllText(realSnapshot));
    }

    [Fact]
    public async Task SmartReadings_OfSimulatedDisksStayOutOfTheHistory()
    {
        // The history folder is the real one, so the device ID is one no real disk has.
        var deviceId = $"pp-simguard-{Guid.NewGuid():N}";
        var history = new SmartHistoryService(_log);
        try
        {
            await history.RecordAsync(deviceId, new SmartData { Temperature = 40 });

            SimulationGuard.IsActive = false;
            Assert.Empty(await history.GetHistoryAsync(deviceId));
        }
        finally
        {
            SimulationGuard.IsActive = false;
            var leftover = SmartHistoryService.GetFilePath(deviceId);
            if (File.Exists(leftover))
                File.Delete(leftover);
        }
    }

    [Fact]
    public async Task DiskUsageScan_RefusesInsteadOfWalkingTheRealDrive()
    {
        var viewModel = new DiskUsageViewModel(new SimulatedDiskService(), _log) { SelectedDrive = 'C' };

        await viewModel.ScanAsync();

        Assert.Empty(viewModel.TopFolders);
        Assert.Equal(
            LocExtension.Format("UsageScanFailedSummary", CoreStrings.Get("SimulationRefused")),
            viewModel.SummaryText);
    }

    [Fact]
    public void SimulationMode_SwitchesTheGuard()
    {
        SimulationGuard.IsActive = false;

        typeof(App).GetProperty(nameof(App.IsSimulationMode))!.SetValue(null, true);

        Assert.True(SimulationGuard.IsActive);
    }

    [Fact]
    public void ElevatedRelaunch_KeepsASimulatedSessionSimulated()
    {
        Assert.Equal("--simulate", MainViewModel.ElevatedRelaunchArguments(isSimulation: true));
        Assert.Equal("", MainViewModel.ElevatedRelaunchArguments(isSimulation: false));
    }

    private sealed class NullDialogService : IDialogService
    {
        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) { }
        public bool Confirm(string message, string title) => true;
        public bool ConfirmWarning(string message, string title) => true;
        public bool ConfirmDanger(string message, string title) => true;
    }
}
