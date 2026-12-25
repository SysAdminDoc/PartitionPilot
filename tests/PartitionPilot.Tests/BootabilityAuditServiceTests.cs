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

    private sealed class FakeRunner(
        IEnumerable<string> existingPaths, string reagentcOutput, string? secureBoot = null, string? espSpace = null, string? volumeBcd = null,
        string? firmware = null) : IProcessRunner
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
