using System.IO;

namespace PartitionPilot.Tests;

[Collection(LocalizationCollection.Name)]
public sealed class SectorCloneSourceGuardTests : IDisposable
{
    private const long OneGb = 1024L * 1024 * 1024;

    private static readonly DiskInfo Source = Disk(1);
    private static readonly DiskInfo Destination = Disk(2);

    private readonly string _backupDir = Path.Combine(Path.GetTempPath(), "pp-clone-source-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task TheDiskThatHoldsTheRunningWindows_IsRefusedAsACloneSource()
    {
        var wmi = new TwoDiskService { SourcePartitions = [new PartitionInfo { PartitionNumber = 3, DriveLetter = 'C', IsBoot = true }] };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SectorCloneService.ValidateCloneAsync(Source, Destination, wmi));

        Assert.Equal(CoreStrings.Format("CloneSourceRunsWindows", 1), error.Message);
    }

    [Fact]
    public async Task TheRunningWindowsRefusal_ComesBeforeTheSizeCheck()
    {
        // In the test VM an 80 GB system disk onto a 10 GB disk got "smaller than source", which would only
        // send someone to buy a disk that's then refused for holding the running Windows.
        var bigSource = new DiskInfo { Number = 1, FriendlyName = "Stub Disk 1", Size = 80 * OneGb, PartitionStyle = "GPT", SerialNumber = "SN-STUB-1", UniqueId = "UID-STUB-1" };
        var wmi = new TwoDiskService { SourcePartitions = [new PartitionInfo { PartitionNumber = 3, DriveLetter = 'C', IsBoot = true }] };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SectorCloneService.ValidateCloneAsync(bigSource, Destination, wmi));

        Assert.Equal(CoreStrings.Format("CloneSourceRunsWindows", 1), error.Message);
    }

    [Fact]
    public async Task ADiskWithAPageFile_IsRefusedAsACloneSource()
    {
        var wmi = new TwoDiskService
        {
            SourcePartitions = [new PartitionInfo { PartitionNumber = 1, DriveLetter = 'd' }],
            PageFiles = ['D']
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => SectorCloneService.ValidateCloneAsync(Source, Destination, wmi));

        Assert.Equal(CoreStrings.Format("CloneSourceHasPageFile", 1, 'D'), error.Message);
    }

    [Fact]
    public async Task APlainDataDisk_IsAcceptedAsACloneSource()
    {
        var wmi = new TwoDiskService { SourcePartitions = [new PartitionInfo { PartitionNumber = 1, DriveLetter = 'D' }], PageFiles = ['C'] };

        await SectorCloneService.ValidateCloneAsync(Source, Destination, wmi);
    }

    [Fact]
    public async Task ASourceVolumeThatCannotBeLocked_StopsTheCloneAndNamesTheVolume()
    {
        // A letter nothing is mounted at can't be opened, so its lock fails the way a busy volume's does.
        var mounted = DriveInfo.GetDrives().Select(drive => char.ToUpperInvariant(drive.Name[0])).ToHashSet();
        var letter = "ZYXWVUTSRQPONMLKJIHG".First(candidate => !mounted.Contains(candidate));
        var wmi = new TwoDiskService { SourcePartitions = [new PartitionInfo { PartitionNumber = 1, DriveLetter = letter }] };
        var log = new Lines();
        var copied = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(
                2, Destination.ToIdentitySnapshot(), "sector clone from Disk 1", SourceDiskNumber: 1),
            wmi, new PartitionTableBackup(wmi, log, _backupDir), log,
            _ => { copied = true; return Task.CompletedTask; },
            TestContext.Current.CancellationToken));

        Assert.Contains($"Volume {letter}:", error.Message);
        Assert.False(copied);
    }

    public void Dispose()
    {
        try { Directory.Delete(_backupDir, recursive: true); } catch { /* best effort */ }
    }

    private static DiskInfo Disk(int number) => new()
    {
        Number = number,
        FriendlyName = $"Stub Disk {number}",
        Size = number * OneGb,
        PartitionStyle = "GPT",
        SerialNumber = $"SN-STUB-{number}",
        UniqueId = $"UID-STUB-{number}"
    };

    private sealed class Lines : IActivityLog
    {
        public void Log(string message) { }
    }

    /// <summary>
    /// Disk 1 is the clone source with the partitions a test gives it. Disk 2 is the destination, whose one
    /// partition has no drive letter. Everything else delegates to the simulated service.
    /// </summary>
    private sealed class TwoDiskService : IWmiDiskService
    {
        private readonly SimulatedDiskService _inner = new();

        public List<PartitionInfo> SourcePartitions { get; init; } = new();
        public HashSet<char> PageFiles { get; init; } = new();

        public Task<List<DiskInfo>> GetDisksAsync() => Task.FromResult(new List<DiskInfo> { Disk(1), Disk(2) });

        public Task<List<PartitionInfo>> GetPartitionsAsync(int diskNumber) => Task.FromResult(diskNumber == 1
            ? SourcePartitions
            : new List<PartitionInfo> { new() { PartitionNumber = 1, Size = OneGb / 2, Offset = 1024 * 1024, FileSystem = "NTFS" } });

        public Task<HashSet<char>> GetPagefileLocationsAsync() => Task.FromResult(PageFiles);

        public Task<List<VolumeInfo>> GetVolumesAsync() => _inner.GetVolumesAsync();
        public Task<List<PhysicalDiskInfo>> GetPhysicalDisksAsync() => _inner.GetPhysicalDisksAsync();
        public Task<SmartData?> GetSmartDataAsync(string deviceId) => _inner.GetSmartDataAsync(deviceId);
        public Task<List<AlignmentInfo>> GetAlignmentAuditAsync() => _inner.GetAlignmentAuditAsync();
        public Task<List<char>> GetAvailableLettersAsync() => _inner.GetAvailableLettersAsync();
        public Task<(long Min, long Max)> GetPartitionSupportedSizeAsync(char driveLetter) =>
            _inner.GetPartitionSupportedSizeAsync(driveLetter);
        public Task<List<MountedImageInfo>> GetMountedImagesAsync() => _inner.GetMountedImagesAsync();
        public Task<Dictionary<char, string>> GetBitLockerStatusAsync() => _inner.GetBitLockerStatusAsync();
        public Task<List<string>> GetBitLockerProtectedTargetsAsync(int diskNumber) =>
            _inner.GetBitLockerProtectedTargetsAsync(diskNumber);
        public Task<Dictionary<int, string>> GetStoragePoolMembershipAsync() => _inner.GetStoragePoolMembershipAsync();
        public Task<Dictionary<string, (string Health, string Status, bool ReadOnly)>> GetStoragePoolHealthAsync() =>
            _inner.GetStoragePoolHealthAsync();
    }
}
