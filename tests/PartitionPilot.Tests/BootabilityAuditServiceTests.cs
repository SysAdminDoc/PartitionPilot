namespace PartitionPilot.Tests;

public class BootabilityAuditServiceTests
{
    [Theory]
    [InlineData(BootabilityAuditStatus.Pass, 0)]
    [InlineData(BootabilityAuditStatus.Warning, 0)]
    [InlineData(BootabilityAuditStatus.Note, 0)]
    [InlineData(BootabilityAuditStatus.Fail, 2)]
    public void ExitCode_OnlyFailsForFailedAudit(BootabilityAuditStatus status, int expected)
    {
        Assert.Equal(expected, BootabilityAuditExitCode.FromStatus(status));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CloneSummary_AddsTheSysprepLineOnlyForACopyOfWindows(bool holdsWindows)
    {
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 1, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", IsSystem = true },
            new() { DiskNumber = 1, PartitionNumber = 2, DriveLetter = 'D', Type = "Basic", FileSystem = "NTFS" }
        };
        var runner = new FakeRunner(
            existingPaths: holdsWindows ? [@"D:\Windows\System32\Config\SYSTEM"] : [@"D:\Windows\notepad.exe"],
            reagentcOutput: "");

        var windowsCopy = await BootabilityAuditService.HoldsWindowsAsync(partitions, runner, new TestLog());
        var summary = CloneWorkflowService.BuildCompletionSummary(1, 2, "clone ok", "boot ok", windowsCopy);

        Assert.Equal(holdsWindows, windowsCopy);
        Assert.Equal(holdsWindows, summary.Contains("Sysprep", StringComparison.Ordinal));
        Assert.Equal(holdsWindows, summary.Contains("KB5070568", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AuditAsync_PassesForGptWindowsInstallWithEspBcdAndWinRe()
    {
        var disk = new DiskInfo { Number = 2, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 2, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = 260L * 1024 * 1024 },
            new() { DiskNumber = 2, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths:
            [
                @"W:\Windows\System32\Config\SYSTEM",
                @"S:\EFI\Microsoft\Boot\BCD"
            ],
            reagentcOutput: "Windows RE status: Enabled");

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W');

        Assert.Equal(BootabilityAuditStatus.Pass, report.Status);
        Assert.True(report.WindowsDetected);
        Assert.True(report.SystemPartitionFound);
        Assert.True(report.BcdStoreFound);
        Assert.Equal("Enabled", report.WinReStatus);
        Assert.Contains(@"bcdboot W:\Windows /s S: /f UEFI", report.SuggestedBootRepairPlan);
    }

    [Fact]
    public async Task AuditAsync_FailsGptWindowsInstallWithoutEsp()
    {
        var disk = new DiskInfo { Number = 3, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 3, PartitionNumber = 1, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM"],
            reagentcOutput: "Windows RE status: Enabled");

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W');

        Assert.Equal(BootabilityAuditStatus.Fail, report.Status);
        Assert.Contains(report.Issues, i => i.Code == "MissingEfiSystemPartition");
        Assert.Contains("<temporary EFI letter>:", report.SuggestedBootRepairPlan);
    }

    [Fact]
    public async Task AuditAsync_WarnsForDataOnlyDiskWithoutWindowsInstall()
    {
        var disk = new DiskInfo { Number = 4, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 4, PartitionNumber = 1, DriveLetter = 'D', Type = "Basic", FileSystem = "NTFS", Label = "Data" }
        };
        var runner = new FakeRunner(existingPaths: [], reagentcOutput: "");

        var report = await BootabilityAuditService.AuditAsync(disk, partitions, runner, new TestLog());

        Assert.Equal(BootabilityAuditStatus.Warning, report.Status);
        Assert.False(report.WindowsDetected);
        Assert.Contains(report.Issues, i => i.Code == "NoWindowsInstall");
        Assert.Equal("", report.SuggestedBootRepairPlan);
    }

    [Fact]
    public async Task AuditAsync_FailsMbrWindowsInstallWithoutActiveSystemPartition()
    {
        var disk = new DiskInfo { Number = 5, PartitionStyle = "MBR" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 5, PartitionNumber = 1, DriveLetter = 'C', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: [@"C:\Windows\System32\Config\SYSTEM"],
            reagentcOutput: "Windows RE status: Enabled");

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'C');

        Assert.Equal(BootabilityAuditStatus.Fail, report.Status);
        Assert.Contains(report.Issues, i => i.Code == "MissingActiveSystemPartition");
        Assert.Contains(@"bcdboot C:\Windows", report.SuggestedBootRepairPlan);
    }

    [Fact]
    public async Task AuditAsync_ShowsTheSecureBootValues_AndWarnsOnceThe2011CertificateIsRevoked()
    {
        var disk = new DiskInfo { Number = 2, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 2, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = 260L * 1024 * 1024 },
            new() { DiskNumber = 2, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM", @"S:\EFI\Microsoft\Boot\BCD"],
            reagentcOutput: "Windows RE status: Enabled",
            secureBoot: "True|True|True|Updated\r\n");

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W');

        Assert.Equal(new SecureBootState(true, true, true, "Updated"), report.SecureBoot);
        Assert.Equal(BootabilityAuditStatus.Warning, report.Status);
        var issue = Assert.Single(report.Issues);
        Assert.Equal("Pca2011Revoked", issue.Code);
        Assert.Equal(CoreStrings.English("BootAuditPca2011Revoked"), issue.Message);
        Assert.Contains(SecureBootService.FormatLine(report.SecureBoot!, localized: true), report.FormatReport());
        Assert.Contains(@"bcdboot W:\Windows /s S: /f UEFI /bootex", report.SuggestedBootRepairPlan);
    }

    [Fact]
    public async Task AuditAsync_BeforeTheRevocation_ShowsTheValuesWithoutAWarning()
    {
        var disk = new DiskInfo { Number = 2, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 2, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = 260L * 1024 * 1024 },
            new() { DiskNumber = 2, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM", @"S:\EFI\Microsoft\Boot\BCD"],
            reagentcOutput: "Windows RE status: Enabled",
            secureBoot: "True|False|False|NotStarted\r\n");

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W');

        Assert.Equal(BootabilityAuditStatus.Pass, report.Status);
        Assert.Equal(new SecureBootState(true, false, false, "NotStarted"), report.SecureBoot);
        Assert.DoesNotContain("/bootex", report.SuggestedBootRepairPlan);
    }

    private sealed class TestLog : IActivityLog
    {
        public void Log(string message) { }
    }

    [Theory]
    [InlineData(100, 8, true, true)]
    [InlineData(100, 60, false, true)]
    [InlineData(260, 200, false, false)]
    public async Task AuditAsync_ChecksTheEfiSystemPartitionsSizeAndFreeSpace(int sizeMb, int freeMb, bool lowFreeWarning, bool smallNote)
    {
        const long mb = 1024 * 1024;
        var disk = new DiskInfo { Number = 2, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 2, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = sizeMb * mb },
            new() { DiskNumber = 2, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM", @"S:\EFI\Microsoft\Boot\BCD"],
            reagentcOutput: "Windows RE status: Enabled",
            espSpace: $$"""{"Size":{{sizeMb * mb}},"Free":{{freeMb * mb}},"Folders":[{"Name":"Microsoft","Bytes":{{30 * mb}}},{"Name":"ubuntu","Bytes":{{50 * mb}}}]}""");

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W');

        Assert.Equal(sizeMb * mb, report.EspSizeBytes);
        Assert.Equal(freeMb * mb, report.EspFreeBytes);
        Assert.Equal(["ubuntu", "Microsoft"], report.EspFolders.Select(f => f.Name));
        Assert.Equal(lowFreeWarning, report.Issues.Any(i => i.Code == "EspLowFreeSpace" && i.Severity == BootabilityAuditStatus.Warning));
        Assert.Equal(smallNote, report.Issues.Any(i => i.Code == "EspBelowRecommendedSize" && i.Severity == BootabilityAuditStatus.Note));
        Assert.Equal(lowFreeWarning ? BootabilityAuditStatus.Warning : BootabilityAuditStatus.Pass, report.Status);
        Assert.Contains(@"\EFI\ubuntu: " + SizeUtil.Format(50 * mb), report.FormatReport());
    }

    [Theory]
    [InlineData("Enabled", 3, 120, true, true)]
    [InlineData("Enabled", 3, 400, true, false)]
    [InlineData("Enabled", 2, 120, false, false)]
    [InlineData("Disabled", 3, 120, false, false)]
    public async Task AuditAsync_ReportsTheRunningWindowsRecoveryPartitionsFreeSpace(
        string status, int winRePartition, int freeMb, bool line, bool lowFreeWarning)
    {
        const long mb = 1024 * 1024;
        // The tests run on Windows, so the system folder's letter is the running Windows.
        var running = char.ToUpperInvariant(Environment.SystemDirectory[0]);
        var disk = new DiskInfo { Number = 0, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 0, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", IsSystem = true, Size = 260 * mb },
            new() { DiskNumber = 0, PartitionNumber = 2, DriveLetter = running, Type = "Basic", FileSystem = "NTFS", Label = "Windows" },
            new() { DiskNumber = 0, PartitionNumber = 3, Type = "Recovery", FileSystem = "NTFS", Size = 900 * mb }
        };
        var runner = new FakeRunner(
            existingPaths: [$@"{running}:\Windows\System32\Config\SYSTEM", @"S:\EFI\Microsoft\Boot\BCD"],
            reagentcOutput: $"""
                Windows RE status:         {status}
                Windows RE location:       {(status == "Enabled" ? $@"\\?\GLOBALROOT\device\harddisk0\partition{winRePartition}\Recovery\WindowsRE" : "")}
                """,
            winReSpace: $$"""{"Size":{{896 * mb}},"Free":{{freeMb * mb}}}""");

        var report = await BootabilityAuditService.AuditAsync(disk, partitions, runner, new TestLog(), knownWindowsDrive: running);

        Assert.Equal(line ? 900 * mb : (long?)null, report.WinReSizeBytes);
        Assert.Equal(line ? freeMb * mb : (long?)null, report.WinReFreeBytes);
        Assert.Equal(line, report.FormatReport().Contains(CoreStrings.Format("BootAuditWinReLine", 0, 3, SizeUtil.Format(900 * mb), SizeUtil.Format(freeMb * mb))));
        Assert.Equal(lowFreeWarning, report.Issues.Any(i => i.Code == "WinReLowFreeSpace" && i.Severity == BootabilityAuditStatus.Warning));
        Assert.Equal(line, runner.Commands.Contains(BootabilityAuditService.BuildRecoverySpaceQuery(0, 3)));
    }

    [Theory]
    [InlineData("true", BootabilityAuditStatus.Pass)]
    [InlineData("false", BootabilityAuditStatus.Fail)]
    [InlineData("unknown", BootabilityAuditStatus.Warning)]
    public async Task AuditAsync_ChecksTheBcdOnAnEspWithoutADriveLetter(string volumeBcd, BootabilityAuditStatus expected)
    {
        var disk = new DiskInfo { Number = 2, PartitionStyle = "GPT" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 2, PartitionNumber = 1, Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = 260L * 1024 * 1024 },
            new() { DiskNumber = 2, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM"],
            reagentcOutput: "Windows RE status: Enabled",
            volumeBcd: volumeBcd);

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W');

        Assert.Equal(expected, report.Status);
        Assert.Equal(volumeBcd == "true", report.BcdStoreFound);
        Assert.Contains(BootabilityAuditService.BuildUnletteredBcdQuery(2, 1, isGpt: true), runner.Commands);
    }

    [Theory]
    [InlineData("MBR", true, "Legacy|C:", true)]
    [InlineData("MBR", true, "UEFI|C:", false)]
    [InlineData("MBR", true, "Legacy|X:", false)]
    [InlineData("GPT", true, "UEFI|C:", false)]
    [InlineData("MBR", false, "Legacy|C:", false)]
    public async Task AuditAsync_FlagsAnMbrDiskThisPcStartsWindowsFromInLegacyBiosMode(
        string style, bool holdsWindows, string firmware, bool expected)
    {
        var disk = new DiskInfo { Number = 0, PartitionStyle = style };
        var partitions = new List<PartitionInfo>
        {
            style == "GPT"
                ? new() { DiskNumber = 0, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = 260L * 1024 * 1024 }
                : new() { DiskNumber = 0, PartitionNumber = 1, DriveLetter = 'S', Type = "IFS", FileSystem = "NTFS", Label = "System Reserved", IsActive = true, IsSystem = true },
            new() { DiskNumber = 0, PartitionNumber = 2, DriveLetter = 'C', Type = "Basic", FileSystem = "NTFS", Label = "Windows" }
        };
        var runner = new FakeRunner(
            existingPaths: holdsWindows ? [@"C:\Windows\System32\Config\SYSTEM", @"S:\EFI\Microsoft\Boot\BCD", @"S:\Boot\BCD"] : [],
            reagentcOutput: "Windows RE status: Enabled",
            firmware: firmware);

        var report = await BootabilityAuditService.AuditAsync(disk, partitions, runner, new TestLog());

        Assert.Equal(expected, report.Issues.Any(i => i.Code == "LegacyBiosBoot"));
        Assert.Equal(expected, report.SuggestedBootRepairPlan.Contains("Convert MBR to GPT"));
        if (expected)
        {
            Assert.Equal(BootabilityAuditStatus.Warning, report.Status);
            Assert.Contains(LegacyBiosBoot.Reason(0), report.FormatReport());
        }
    }

    [Fact]
    public async Task OfflineHive_NvmeDriverOffAtBootAndStaleCMapping_AreReportedWithTheExactFix()
    {
        var windowsGuid = Guid.Parse("8c2f4a1e-5b6d-4e7f-9a0b-1c2d3e4f5a6b");
        var oldGuid = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var disk = new DiskInfo { Number = 2, PartitionStyle = "GPT", BusType = "NVMe" };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 2, PartitionNumber = 1, DriveLetter = 'S', Type = "System", FileSystem = "FAT32", Label = "EFI", IsSystem = true, Size = 260L * 1024 * 1024 },
            new() { DiskNumber = 2, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Label = "Windows", Guid = windowsGuid.ToString("B") }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM", @"S:\EFI\Microsoft\Boot\BCD"],
            reagentcOutput: "Windows RE status: Enabled");
        // MountedDevices on GPT: "DMIO:ID:" and the partition GUID's 16 bytes.
        byte[] staleMapping = [.. "DMIO:ID:"u8, .. oldGuid.ToByteArray()];
        var hive = new FakeHiveReader(new OfflineSystemHiveFacts(
            "ControlSet002",
            [new StorageDriverStart("stornvme", 3, new Dictionary<string, int> { ["0"] = 3 })],
            staleMapping));

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W', hiveReader: hive);

        Assert.Equal('W', hive.Drive);
        Assert.Equal(["stornvme"], hive.Drivers);
        Assert.Equal(BootabilityAuditStatus.Warning, report.Status);

        var driver = Assert.Single(report.Issues, i => i.Code == "StorageDriverNotBootStart");
        Assert.Equal(BootabilityAuditStatus.Warning, driver.Severity);
        Assert.Contains("Start = 3, StartOverride 0 = 3", driver.Message);
        Assert.Contains(@"reg load HKLM\PP_OFFLINE W:\Windows\System32\config\SYSTEM", driver.Remediation);
        Assert.Contains(@"reg add HKLM\PP_OFFLINE\ControlSet002\Services\stornvme /v Start /t REG_DWORD /d 0 /f", driver.Remediation);
        Assert.Contains(@"reg delete HKLM\PP_OFFLINE\ControlSet002\Services\stornvme\StartOverride /f", driver.Remediation);

        var mapping = Assert.Single(report.Issues, i => i.Code == "StaleSystemDriveMapping");
        Assert.Contains(oldGuid.ToString("B"), mapping.Message);
        Assert.Contains(windowsGuid.ToString("B"), mapping.Message);
        byte[] expected = [.. "DMIO:ID:"u8, .. windowsGuid.ToByteArray()];
        Assert.Contains($@"reg add HKLM\PP_OFFLINE\MountedDevices /v \DosDevices\C: /t REG_BINARY /d {Convert.ToHexString(expected)} /f", mapping.Remediation);
        Assert.Contains("reg unload HKLM\\PP_OFFLINE", mapping.Remediation);
    }

    [Fact]
    public async Task OfflineHive_SataDriverAtBootAndMatchingMbrMapping_AddNothing()
    {
        var disk = new DiskInfo { Number = 1, PartitionStyle = "MBR", BusType = "SATA", Signature = 0x12345678 };
        var partitions = new List<PartitionInfo>
        {
            new() { DiskNumber = 1, PartitionNumber = 1, DriveLetter = 'S', Type = "Basic", FileSystem = "NTFS", IsActive = true, Offset = 1048576 },
            new() { DiskNumber = 1, PartitionNumber = 2, DriveLetter = 'W', Type = "Basic", FileSystem = "NTFS", Offset = 105906176 }
        };
        var runner = new FakeRunner(
            existingPaths: [@"W:\Windows\System32\Config\SYSTEM", @"S:\Boot\BCD"],
            reagentcOutput: "Windows RE status: Enabled");
        // MountedDevices on MBR: the disk signature, then the partition's byte offset, both little-endian.
        byte[] mapping = [0x78, 0x56, 0x34, 0x12, .. BitConverter.GetBytes(105906176L)];
        var hive = new FakeHiveReader(new OfflineSystemHiveFacts(
            "ControlSet001",
            [new StorageDriverStart("storahci", 0, new Dictionary<string, int>())],
            mapping));

        var report = await BootabilityAuditService.AuditAsync(
            disk, partitions, runner, new TestLog(), knownWindowsDrive: 'W', hiveReader: hive);

        Assert.Equal(["storahci"], hive.Drivers);
        Assert.DoesNotContain(report.Issues, i => i.Code is "StorageDriverNotBootStart" or "StaleSystemDriveMapping" or "OfflineHiveUnreadable");
        Assert.Equal(BootabilityAuditStatus.Pass, report.Status);
    }

    private sealed class FakeHiveReader(OfflineSystemHiveFacts facts) : IOfflineSystemHiveReader
    {
        public char? Drive { get; private set; }
        public List<string> Drivers { get; } = [];

        public OfflineSystemHiveFacts Read(char windowsDrive, IReadOnlyList<string> drivers, IActivityLog log)
        {
            Drive = windowsDrive;
            Drivers.AddRange(drivers);
            return facts;
        }
    }

    private sealed class FakeRunner(
        IEnumerable<string> existingPaths, string reagentcOutput, string? secureBoot = null, string? espSpace = null, string? volumeBcd = null,
        string? firmware = null, string? winReSpace = null) : IProcessRunner
    {
        private readonly HashSet<string> _existingPaths = new(existingPaths, StringComparer.OrdinalIgnoreCase);

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            Task.FromResult("");

        public List<string> Commands { get; } = [];

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default)
        {
            Commands.Add(command);

            // Without an answer the PC started with UEFI, so no legacy BIOS finding.
            if (command == LegacyBiosBoot.Query)
                return Task.FromResult(firmware ?? "UEFI|C:");

            // Without an answer the BCD on an ESP without a letter reads as "couldn't be checked".
            if (command.Contains(@"Boot\BCD") && command.Contains("Get-Volume"))
                return Task.FromResult(volumeBcd ?? "unknown");

            // Without an answer the Secure Boot query reads as "couldn't be read", as on a BIOS PC.
            if (command == SecureBootService.Query)
                return Task.FromResult(secureBoot ?? "|||");

            // Without an answer the Recovery partition's space reads as "couldn't be read", like the ESP's.
            if (command.Contains("SizeRemaining") && !command.Contains("EFI"))
                return Task.FromResult(winReSpace ?? "");

            // Without an answer the ESP space reads as "couldn't be read" and adds nothing to the report.
            if (command.Contains("SizeRemaining"))
                return Task.FromResult(espSpace ?? "");

            var literal = ExtractSingleQuotedLiteral(command);
            return Task.FromResult(_existingPaths.Contains(literal) ? "true" : "false");
        }

        public Task<string> RunExeAsync(
            string fileName,
            string arguments,
            IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false,
            CancellationToken ct = default)
        {
            Assert.Equal("reagentc", fileName);
            Assert.Contains("/info /target", arguments);
            return Task.FromResult(reagentcOutput);
        }

        private static string ExtractSingleQuotedLiteral(string command)
        {
            var start = command.IndexOf('\'');
            var end = command.IndexOf('\'', start + 1);
            Assert.True(start >= 0 && end > start, $"Unexpected Test-Path command: {command}");
            return command[(start + 1)..end].Replace("''", "'");
        }
    }
}
