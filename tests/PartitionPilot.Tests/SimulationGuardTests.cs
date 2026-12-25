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
        Assert.Throws<SimulationModeException>(() => PhysicalDisk.Open(250, writable: true));
        Assert.Throws<SimulationModeException>(() => PhysicalDisk.Open(250, writable: false));
        await Assert.ThrowsAsync<SimulationModeException>(() => DiskWipeService.ReadBackDiskAsync(250, _log));
        Assert.Throws<SimulationModeException>(() => NvmeSanitizeDevice.Open(250, _log));
        await Assert.ThrowsAsync<SimulationModeException>(() => SecureEraseService.SanitizeAsync(
            new DiskInfo { Number = 250 }, SecureEraseService.SanitizeMethod.BlockErase, new SimulatedDiskService(), _log));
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
        await Assert.ThrowsAsync<SimulationModeException>(() => DiskWipeService.WipeDiskAsync(
            new DiskInfo { Number = 250, PartitionStyle = "GPT" }, 3, new SimulatedDiskService(), new ProcessRunner(), _log));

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
    public async Task Journals_StayInMemoryAndLeaveTheRealOnesAlone()
    {
        // A real interrupted journal, written with the guard off and removed again at the end. A simulated
        // session must not list it (that leads straight to discarding it), discard it or purge it.
        SimulationGuard.IsActive = false;
        var real = OperationJournalService.CreateJournal([]);
        var simulated = OperationJournalService.CreateJournal([]);
        var realPath = Path.Combine(OperationJournalService.JournalDirectory, $"{real.Id}.json");
        var simulatedPath = Path.Combine(OperationJournalService.JournalDirectory, $"{simulated.Id}.json");
        try
        {
            await OperationJournalService.SaveAsync(real);
            File.SetCreationTimeUtc(realPath, DateTime.UtcNow.AddDays(-90));
            SimulationGuard.IsActive = true;

            await OperationJournalService.SaveAsync(simulated);
            var listed = await OperationJournalService.LoadInterruptedJournalsAsync();
            await OperationJournalService.DiscardJournalAsync(real.Id);
            OperationJournalService.PurgeOldJournals();

            Assert.False(File.Exists(simulatedPath));
            Assert.DoesNotContain(listed, j => j.Id == real.Id);
            Assert.True(File.Exists(realPath));
            Assert.Contains("\"active\"", await File.ReadAllTextAsync(realPath, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(realPath);
            File.Delete(simulatedPath);
        }
    }

    [Fact]
    public void RatedEndurance_IsKeptForTheSessionWithoutTouchingTheRealSetting()
    {
        // Simulated disks share numbers with real ones. Disk "250" has no real rating, so a file means a write.
        var path = DiskHealthViewModel.GetRatedTbwPath("250");
        Assert.SkipWhen(File.Exists(path), "This PC has a real rating saved for disk 250.");
        var viewModel = new DiskHealthViewModel(new SimulatedDiskService(), new ProcessRunner(), _log);
        try
        {
            var disk = new PhysicalDiskInfo { DeviceId = "250", FriendlyName = "Simulated NVMe", Size = 1000 };
            viewModel.SelectedDisk = disk;
            viewModel.RatedTbwTB = 600;
            viewModel.SelectedDisk = new PhysicalDiskInfo { DeviceId = "251", FriendlyName = "Simulated HDD", Size = 1000 };
            viewModel.SelectedDisk = disk;

            Assert.False(File.Exists(path));
            Assert.Equal(600, viewModel.RatedTbwTB);
        }
        finally
        {
            viewModel.Dispose();
            // File.Delete throws when the folder is missing, which is the outcome this test wants.
            if (File.Exists(path))
                File.Delete(path);
        }
    }

    [Fact]
    public async Task ReportExport_IsRefusedOnScreen()
    {
        // Left out of the guard-removal check on purpose: without the guard this writes a real report and
        // opens it in the browser.
        var dialog = new RecordingDialogService();
        var viewModel = new DiskHealthViewModel(new SimulatedDiskService(), new ProcessRunner(), _log, dialog);
        try
        {
            viewModel.SelectedDisk = new PhysicalDiskInfo { DeviceId = "250", FriendlyName = "Simulated NVMe", Size = 1000 };
            viewModel.Smart = new SmartData { Wear = 10 };

            await viewModel.ExportReportAsync();

            Assert.Equal(CoreStrings.Get("SimulationRefused"), Assert.Single(dialog.Errors));
        }
        finally
        {
            viewModel.Dispose();
        }
    }

    // The view-model tests that await real I/O run on one dispatcher thread with their own log (see DispatcherThread).

    [Fact]
    public void HexViewer_RefusesARawDiskRead()
    {
        DispatcherThread.Run(async log =>
        {
            // A service that isn't the simulated one sends the read down the raw-disk path, which only the guard stops.
            var viewModel = new HexViewerViewModel(NotSimulated.Create(), log)
            {
                SelectedDisk = new DiskInfo { Number = 250, Size = 1_048_576, LogicalSectorSize = 512 }
            };

            await viewModel.ReadSectorAsync();

            Assert.Equal(LocExtension.Format("HexReadFailed", CoreStrings.Get("SimulationRefused")), viewModel.StatusText);
        });
    }

    [Fact]
    public void ImageRestore_IsRefusedBeforeAnEncryptedImageIsDecrypted()
    {
        var image = Path.Combine(_dir, "backup.vhdx.ppenc");
        File.WriteAllBytes(image, [.. "PPENC2"u8, .. new byte[64]]);

        DispatcherThread.Run(async log =>
        {
            var service = new SimulatedDiskService();
            var dialog = new RecordingDialogService();
            var viewModel = new DiskCloningViewModel(new ProcessRunner(), service, log, dialog)
            {
                SelectedTargetDisk = (await service.GetDisksAsync()).Single(d => d.Number == 3),
                RestoreImagePath = image
            };

            await viewModel.RestoreImageAsync();

            Assert.Equal(LocExtension.Format("ImageRestoreFailed", CoreStrings.Get("SimulationRefused")), Assert.Single(dialog.Errors));
        });
    }

    [Fact]
    public async Task ImageCreation_IsRefusedInsteadOfOfferingALiveCapture()
    {
        var dialog = new RecordingDialogService();
        var viewModel = new DiskCloningViewModel(new ProcessRunner(), new SimulatedDiskService(), _log, dialog)
        {
            SelectedSourceDrive = 'D',
            ImagePath = Path.Combine(_dir, "capture.wim")
        };

        await viewModel.CreateImageAsync();

        Assert.Equal(LocExtension.Format("ImageCreationCannotStart", CoreStrings.Get("SimulationRefused")), Assert.Single(dialog.Errors));
        Assert.Equal(0, dialog.Confirmations);
    }

    [Fact]
    public void NvmeSanitize_SaysTheSessionIsSimulated()
    {
        Assert.SkipUnless(SecureEraseService.IsNvmeSanitizeSupported(), "This Windows build has no NVMe sanitize.");
        DispatcherThread.Run(async log =>
        {
            var service = new SimulatedDiskService();
            var dialog = new RecordingDialogService();
            var viewModel = new ToolsViewModel(service, new ProcessRunner(), log, dialog);
            // The tab fills this from its drive refresh, which needs a running app.
            typeof(ToolsViewModel).GetField("_physicalDisks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(viewModel, await service.GetPhysicalDisksAsync());
            // Disk 1, a data disk: disk 0 holds the simulated Windows, which the sanitize refuses up front.
            viewModel.SelectedWipeDrive = (await service.GetDisksAsync()).Single(d => d.Number == 1);

            await viewModel.RunNvmeSanitizeAsync();

            // Under the failure heading it would read as if the drive had refused.
            Assert.Equal(CoreStrings.Get("SimulationRefused"), Assert.Single(dialog.Errors));
        });
    }

    [Fact]
    public async Task SnapshotBrowsing_LeavesADamagedSnapshotWhereItIs()
    {
        var corrupt = Path.Combine(_dir, "disk1_20261207.json");
        await File.WriteAllTextAsync(corrupt, "{ not json", TestContext.Current.CancellationToken);

        // The listing logs after awaiting file reads, which resume on a pool thread. The window's ActivityLog
        // only takes lines from its own thread, so this log has no thread of its own.
        var log = new Lines();
        var listed = await new PartitionTableBackup(new SimulatedDiskService(), log, _dir).ListSnapshotsAsync();

        Assert.Empty(listed);
        Assert.True(File.Exists(corrupt));
        Assert.False(File.Exists(corrupt + ".corrupt"));
        Assert.Contains(log.Logged, line => line.StartsWith("Simulated session: corrupt file disk1_20261207.json left in place"));
    }

    private sealed class Lines : IActivityLog
    {
        private readonly List<string> _logged = new();
        public IReadOnlyList<string> Logged { get { lock (_logged) return _logged.ToArray(); } }
        public void Log(string message) { lock (_logged) _logged.Add(message); }
    }

    [Fact]
    public void SnapshotRestore_IsRefusedBeforeTheWarnings() => DispatcherThread.Run(async log =>
    {
        var service = new SimulatedDiskService();
        var disk = (await service.GetDisksAsync()).Single(d => d.Number == 3);
        var dialog = new RecordingDialogService();
        var viewModel = new SnapshotBrowserViewModel(new PartitionTableBackup(service, log, _dir), log, dialog, service, new ProcessRunner())
        {
            SelectedSnapshot = new PartitionSnapshot
            {
                DiskNumber = 3,
                DiskName = disk.FriendlyName,
                DiskSize = disk.Size,
                PartitionStyle = disk.PartitionStyle,
                DiskIdentity = disk.ToIdentitySnapshot(),
                Partitions =
                [
                    new PartitionSnapshotPartition
                    {
                        PartitionNumber = 1, DriveLetter = "G", Label = "USB", FileSystem = "FAT32",
                        Size = 1024L * 1024 * 1024, Offset = 1_048_576, Type = "Basic"
                    }
                ]
            }
        };

        await viewModel.RestoreAsync();

        // Running it would fail at the first DiskPart step with text saying the disk may already be cleared.
        Assert.Equal(CoreStrings.Get("SimulationRefused"), Assert.Single(dialog.Errors));
        Assert.Equal(0, dialog.Confirmations);
    });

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
        var simulationMode = typeof(App).GetProperty(nameof(App.IsSimulationMode))!;

        try
        {
            simulationMode.SetValue(null, true);
            Assert.True(SimulationGuard.IsActive);
        }
        finally
        {
            simulationMode.SetValue(null, false);
        }
    }

    [Fact]
    public void ElevatedRelaunch_KeepsASimulatedSessionSimulated()
    {
        Assert.Equal("--simulate", MainViewModel.ElevatedRelaunchArguments(isSimulation: true));
        Assert.Equal("", MainViewModel.ElevatedRelaunchArguments(isSimulation: false));
    }

    private sealed class RecordingDialogService : IDialogService
    {
        public List<string> Errors { get; } = new();
        public int Confirmations { get; private set; }
        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) => Errors.Add(message);
        public bool Confirm(string message, string title) { Confirmations++; return true; }
        public bool ConfirmWarning(string message, string title) { Confirmations++; return true; }
        public bool ConfirmDanger(string message, string title) { Confirmations++; return true; }
    }

    /// <summary>Answers like the simulated service without being one, so code that checks for it takes its real path.</summary>
    public class NotSimulated : System.Reflection.DispatchProxy
    {
        private readonly SimulatedDiskService _inner = new();

        public static IWmiDiskService Create() => Create<IWmiDiskService, NotSimulated>();

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Invoke(_inner, args);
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
