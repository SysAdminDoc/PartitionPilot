using System.IO.Compression;

namespace PartitionPilot.Tests;

public class WorkflowServiceTests
{
    [Fact]
    public void PartitionPlanService_BuildsFormatPlanAndSanitizesLabel()
    {
        var plan = PartitionPlanService.Build(new PartitionPlanRequest(
            "format",
            2,
            4,
            "NTFS",
            "Data; & Bad",
            null,
            null,
            Apply: false));

        Assert.Equal("format", plan.Operation);
        Assert.Equal("High", plan.RiskLevel);
        Assert.Contains("select disk 2", plan.DiskpartScript);
        Assert.Contains("select partition 4", plan.DiskpartScript);
        Assert.Contains("format fs=NTFS label=\"Data  Bad\" quick", plan.DiskpartScript);
    }

    [Fact]
    public void PartitionPlanService_RejectsUnsupportedCreateFilesystem()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            PartitionPlanService.Build(new PartitionPlanRequest(
                "create",
                2,
                null,
                "APFS",
                null,
                null,
                "10GB",
                Apply: false)));

        Assert.Contains("APFS", ex.Message);
    }

    [Fact]
    public void WipeWorkflowService_BuildsDestructivePromptSequence()
    {
        var disk = new DiskIdentitySnapshot
        {
            DiskNumber = 3,
            FriendlyName = "Target Disk",
            Size = 1000,
            PartitionStyle = "GPT"
        };

        var prompts = WipeWorkflowService.BuildFullDiskPrompts(disk, "SinglePass", disk.Size);

        Assert.Equal(3, prompts.Count);
        Assert.False(prompts[0].IsDanger);
        Assert.True(prompts[^1].IsDanger);
        Assert.Contains("Target Disk", prompts[0].Message);
        Assert.Contains("SinglePass", prompts[1].Message);
    }

    [Fact]
    public void CloneWorkflowService_BuildsPromptsAndSummary()
    {
        var source = new DiskIdentitySnapshot { DiskNumber = 1, FriendlyName = "Source", Size = 1000, PartitionStyle = "GPT" };
        var destination = new DiskIdentitySnapshot { DiskNumber = 2, FriendlyName = "Destination", Size = 1000, PartitionStyle = "GPT" };

        var prompts = CloneWorkflowService.BuildSectorClonePrompts(source, destination);
        var summary = CloneWorkflowService.BuildCompletionSummary(1, 2, "clone ok", "boot ok");

        Assert.Equal(2, prompts.Count);
        Assert.All(prompts, prompt => Assert.True(prompt.IsDanger));
        Assert.Contains("Source", prompts[0].Message);
        Assert.Contains("Destination", prompts[0].Message);
        Assert.Contains("Disk 1 -> Disk 2", summary);
        Assert.Contains("boot ok", summary);
    }

    [Fact]
    public void DestructiveWorkflowGuard_StopsPromptSequenceAfterRejection()
    {
        var dialog = new RecordingDialogService(true, false, true);
        var prompts = new[]
        {
            new WorkflowPrompt("Review", "First", IsDanger: false),
            new WorkflowPrompt("Confirm", "Second", IsDanger: true),
            new WorkflowPrompt("Never shown", "Third", IsDanger: true)
        };

        var confirmed = DestructiveWorkflowGuard.ConfirmPrompts(prompts, dialog);

        Assert.False(confirmed);
        Assert.Equal(new[] { "Warning:Review", "Danger:Confirm" }, dialog.Confirmations);
    }

    [Fact]
    public async Task DestructiveWorkflowGuard_ReportsIdentityMismatch()
    {
        var dialog = new RecordingDialogService();
        var log = new RecordingLog();
        var identity = new DiskIdentitySnapshot { DiskNumber = 99, FriendlyName = "Removed disk", Size = 1024 };

        var verified = await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
            identity, "Target Changed", new FakeWmiDiskService(), log, dialog);

        Assert.False(verified);
        Assert.Contains("Target identity check failed", Assert.Single(log.Messages));
        Assert.Equal("Target Changed", Assert.Single(dialog.Errors).Title);
    }

    [Fact]
    public async Task SupportBundleService_CreatesRedactedZip()
    {
        var root = CreateTempDir();
        try
        {
            var snapshots = Path.Combine(root, "snapshots");
            Directory.CreateDirectory(snapshots);
            File.WriteAllText(Path.Combine(snapshots, "snapshot.json"), """{"SerialNumber":"SN123","Path":"C:\\Users\\Alice\\disk.json"}""");

            var zipPath = Path.Combine(root, "support.zip");
            await SupportBundleService.CreateAsync(
                new SupportBundleOptions(
                    zipPath,
                    "PartitionPilot v1.2.3",
                    "Administrator",
                    "Mounted C:\\Users\\Alice\\Desktop\\disk.vhdx\nSerial: ABC123",
                    snapshots,
                    IsAdmin: true,
                    new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero)),
                new FakeWmiDiskService(),
                TestContext.Current.CancellationToken);

            using var archive = ZipFile.OpenRead(zipPath);
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("system-info.json", names);
            Assert.Contains("activity-log.txt", names);
            Assert.Contains("disk-summary.json", names);
            Assert.Contains("snapshots/snapshot.json", names);

            var log = ReadEntry(archive, "activity-log.txt");
            var snapshot = ReadEntry(archive, "snapshots/snapshot.json");
            Assert.DoesNotContain("Alice", log);
            Assert.DoesNotContain("ABC123", log);
            Assert.Contains("Serial: [redacted]", log);
            Assert.DoesNotContain("SN123", snapshot);
            Assert.Contains("\"SerialNumber\":\"[redacted]\"", snapshot);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SupportBundleService_LeavesNoDeviceIdsInTheZip()
    {
        const string usbSerial = "4C530001230123456789";
        const string eui = "0025385B91B04F2C";
        var devicePath = $@"\\?\usbstor#disk&ven_sandisk&prod_ultra&rev_1.00#{usbSerial}&0#{{53f56307-b6bf-11d0-94f2-00a0c91efb8b}}";
        var root = CreateTempDir();
        try
        {
            var snapshots = Path.Combine(root, "snapshots");
            Directory.CreateDirectory(snapshots);
            var snapshot = new
            {
                DiskIdentity = new DiskIdentitySnapshot
                {
                    DiskNumber = 1, UniqueId = $"eui.{eui}", Path = devicePath, Location = "PCIROOT(0)#PCI(1D00)#NVME(P00T00L00)"
                }
            };
            File.WriteAllText(Path.Combine(snapshots, "snapshot.json"), System.Text.Json.JsonSerializer.Serialize(snapshot));

            var zipPath = Path.Combine(root, "support.zip");
            await SupportBundleService.CreateAsync(
                new SupportBundleOptions(
                    zipPath,
                    "PartitionPilot v1.2.3",
                    "Administrator",
                    $"Opened {devicePath}\nUniqueId: eui.{eui}\nWinRE at \\\\?\\GLOBALROOT\\device\\harddisk0\\partition4\\Recovery\\WindowsRE",
                    snapshots,
                    IsAdmin: true,
                    new DateTimeOffset(2026, 6, 30, 12, 0, 0, TimeSpan.Zero)),
                new FakeWmiDiskService(),
                TestContext.Current.CancellationToken);

            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                var text = ReadEntry(archive, entry.FullName);
                Assert.DoesNotContain(usbSerial, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(eui, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("PCIROOT", text, StringComparison.OrdinalIgnoreCase);
            }
            Assert.Contains(@"\\?\GLOBALROOT\device\harddisk0\partition4", ReadEntry(archive, "activity-log.txt"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        var entry = archive.GetEntry(name) ?? throw new InvalidOperationException($"Missing {name}");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"pp-workflows-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Theory]
    [InlineData("10GB", 10240)]
    [InlineData("1TB", 1048576)]
    [InlineData("512MB", 512)]
    [InlineData("  2GB  ", 2048)]
    public void ParseSizeMB_ValidInputs(string input, long expected)
    {
        Assert.Equal(expected, PartitionPlanService.ParseSizeMB(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-5GB")]
    [InlineData("0GB")]
    [InlineData("NaNGB")]
    [InlineData("InfinityTB")]
    [InlineData("abc")]
    public void ParseSizeMB_RejectsInvalidInputs(string input)
    {
        Assert.ThrowsAny<Exception>(() => PartitionPlanService.ParseSizeMB(input));
    }

    private sealed class FakeWmiDiskService : IWmiDiskService
    {
        public Task<List<DiskInfo>> GetDisksAsync() => Task.FromResult(new List<DiskInfo>
        {
            new() { Number = 0, FriendlyName = "Disk", Size = 1024, PartitionStyle = "GPT", NumberOfPartitions = 1 }
        });

        public Task<List<PartitionInfo>> GetPartitionsAsync(int diskNumber) => Task.FromResult(new List<PartitionInfo>());
        public Task<List<VolumeInfo>> GetVolumesAsync() => Task.FromResult(new List<VolumeInfo>());
        public Task<List<PhysicalDiskInfo>> GetPhysicalDisksAsync() => Task.FromResult(new List<PhysicalDiskInfo>());
        public Task<SmartData?> GetSmartDataAsync(string deviceId) => Task.FromResult<SmartData?>(null);
        public Task<List<AlignmentInfo>> GetAlignmentAuditAsync() => Task.FromResult(new List<AlignmentInfo>());
        public Task<HashSet<char>> GetPagefileLocationsAsync() => Task.FromResult(new HashSet<char>());
        public Task<List<char>> GetAvailableLettersAsync() => Task.FromResult(new List<char>());
        public Task<(long Min, long Max)> GetPartitionSupportedSizeAsync(char driveLetter) => Task.FromResult((0L, 0L));
        public Task<List<MountedImageInfo>> GetMountedImagesAsync() => Task.FromResult(new List<MountedImageInfo>());
        public Task<Dictionary<char, string>> GetBitLockerStatusAsync() => Task.FromResult(new Dictionary<char, string>());
        public Task<List<string>> GetBitLockerProtectedTargetsAsync(int diskNumber) => Task.FromResult(new List<string>());
        public Task<Dictionary<int, string>> GetStoragePoolMembershipAsync() => Task.FromResult(new Dictionary<int, string>());
        public Task<Dictionary<string, (string Health, string Status, bool ReadOnly)>> GetStoragePoolHealthAsync() =>
            Task.FromResult(new Dictionary<string, (string Health, string Status, bool ReadOnly)>());
    }

    private sealed class RecordingLog : IActivityLog
    {
        public List<string> Messages { get; } = new();
        public void Log(string message) => Messages.Add(message);
    }

    private sealed class RecordingDialogService(params bool[] confirmations) : IDialogService
    {
        private readonly Queue<bool> _confirmations = new(confirmations);

        public List<string> Confirmations { get; } = new();
        public List<(string Message, string Title)> Errors { get; } = new();

        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) => Errors.Add((message, title));
        public bool Confirm(string message, string title) => NextConfirmation();

        public bool ConfirmWarning(string message, string title)
        {
            Confirmations.Add($"Warning:{title}");
            return NextConfirmation();
        }

        public bool ConfirmDanger(string message, string title)
        {
            Confirmations.Add($"Danger:{title}");
            return NextConfirmation();
        }

        private bool NextConfirmation() => _confirmations.Count == 0 || _confirmations.Dequeue();
    }
}
