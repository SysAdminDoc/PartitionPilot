namespace PartitionPilot.Tests;

/// <summary>
/// One disk whose partitions carry no drive letters, so the test never locks a real volume.
/// Everything else delegates to the simulated service.
/// </summary>
internal sealed class StubWmiService : IWmiDiskService
{
    private readonly SimulatedDiskService _inner = new();

    public Task<List<DiskInfo>> GetDisksAsync() => Task.FromResult(new List<DiskInfo>
    {
        new()
        {
            Number = 1,
            FriendlyName = "Stub Disk",
            Size = 1024L * 1024 * 1024,
            PartitionStyle = "GPT",
            SerialNumber = "SN-STUB",
            UniqueId = "UID-STUB"
        }
    });

    public Task<List<PartitionInfo>> GetPartitionsAsync(int diskNumber) => Task.FromResult(new List<PartitionInfo>
    {
        new() { PartitionNumber = 1, Size = 512L * 1024 * 1024, Offset = 1024 * 1024, FileSystem = "NTFS" }
    });

    public Task<List<VolumeInfo>> GetVolumesAsync() => _inner.GetVolumesAsync();
    public Task<List<PhysicalDiskInfo>> GetPhysicalDisksAsync() => _inner.GetPhysicalDisksAsync();
    public Task<SmartData?> GetSmartDataAsync(string deviceId) => _inner.GetSmartDataAsync(deviceId);
    public Task<List<AlignmentInfo>> GetAlignmentAuditAsync() => _inner.GetAlignmentAuditAsync();
    public Task<HashSet<char>> GetPagefileLocationsAsync() => _inner.GetPagefileLocationsAsync();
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
