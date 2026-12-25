namespace PartitionPilot.Tests;

public class SecureEraseServiceTests
{
    [Fact]
    public void CanSanitizeDisk_RejectsUnknownPhysicalDisk()
    {
        var disk = new DiskInfo { Number = 3, FriendlyName = "Unknown", Size = 1000 };

        var allowed = SecureEraseService.CanSanitizeDisk(disk, [], osSupportsNvmeSanitize: true, out var reason);

        Assert.False(allowed);
        Assert.Contains("Could not verify", reason);
    }

    [Fact]
    public void CanSanitizeDisk_RejectsNonNvmeDisk()
    {
        var disk = new DiskInfo { Number = 1, FriendlyName = "SATA SSD", Size = 1000 };
        var physical = new[]
        {
            new PhysicalDiskInfo { DeviceId = "1", FriendlyName = "SATA SSD", Size = 1000, BusType = "SATA" }
        };

        var allowed = SecureEraseService.CanSanitizeDisk(disk, physical, osSupportsNvmeSanitize: true, out var reason);

        Assert.False(allowed);
        Assert.Contains("not NVMe", reason);
    }

    [Fact]
    public void CanSanitizeDisk_AllowsMatchingNvmeDisk()
    {
        var disk = new DiskInfo { Number = 2, FriendlyName = "NVMe SSD", Size = 2000 };
        var physical = new[]
        {
            new PhysicalDiskInfo { DeviceId = "2", FriendlyName = "NVMe SSD", Size = 2000, BusType = "NVMe" }
        };

        var allowed = SecureEraseService.CanSanitizeDisk(disk, physical, osSupportsNvmeSanitize: true, out var reason);

        Assert.True(allowed);
        Assert.Contains("NVMe", reason);
    }

    [Theory]
    [InlineData(SecureEraseService.SanitizeMethod.BlockErase, 1u)]
    [InlineData(SecureEraseService.SanitizeMethod.CryptoErase, 2u)]
    public void Request_Is16Bytes_WithVersionAndSizeSet_AndTheMethodInTheLowFourBits(
        SecureEraseService.SanitizeMethod method, uint expected)
    {
        var request = StorageReinitializeMedia.For(method, 600);
        var size = System.Runtime.InteropServices.Marshal.SizeOf<StorageReinitializeMedia>();
        var bytes = new byte[size];
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(size);
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(request, buffer, false);
            System.Runtime.InteropServices.Marshal.Copy(buffer, bytes, 0, size);
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer);
        }

        Assert.Equal(16, bytes.Length);
        Assert.Equal(16u, BitConverter.ToUInt32(bytes, 0));
        Assert.Equal(16u, BitConverter.ToUInt32(bytes, 4));
        Assert.Equal(600u, BitConverter.ToUInt32(bytes, 8));
        Assert.Equal(expected, BitConverter.ToUInt32(bytes, 12) & 0xF);
    }

    [Fact]
    public void AVolumeThatWontLock_StopsTheRunBeforeTheDriveIsOpened()
    {
        var first = new Lock();
        var opened = false;

        var error = Assert.Throws<InvalidOperationException>(() => SecureEraseService.RunSanitize(
            1, ['E', 'F'], SecureEraseService.SanitizeMethod.BlockErase,
            letter => letter == 'F' ? throw new InvalidOperationException("F: is in use") : first,
            () =>
            {
                opened = true;
                return new FakeDevice();
            },
            null, null, TimeSpan.Zero, TestContext.Current.CancellationToken));

        Assert.Equal("F: is in use", error.Message);
        Assert.False(opened);
        Assert.True(first.Disposed);
    }

    [Fact]
    public async Task TheDiskWindowsRunsFrom_IsRefused_ExceptInWinPE()
    {
        var service = new SimulatedDiskService();
        var windowsDisk = (await service.GetDisksAsync()).Single(d => d.Number == 0);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureEraseService.ValidateTargetAsync(windowsDisk, service, runningInWinPE: false));
        Assert.Equal(CoreStrings.Format("SanitizeDiskRunsWindows", 0), error.Message);

        await SecureEraseService.ValidateTargetAsync(windowsDisk, service, runningInWinPE: true);
    }

    [Fact]
    public void AStatusLogThatReportsFailure_GivesAFailureResult()
    {
        var device = new FakeDevice(StatusLog(state: 0), StatusLog(state: 3));

        var result = SecureEraseService.RunSanitize(
            1, [], SecureEraseService.SanitizeMethod.CryptoErase, _ => new Lock(), () => device,
            null, null, TimeSpan.Zero, TestContext.Current.CancellationToken);

        Assert.Single(device.Requests);
        Assert.False(result.Completed);
        Assert.Equal(SanitizeState.Failed, result.Status?.State);
        Assert.Equal(CoreStrings.Format("SanitizeResultFailed", 1), result.Summary(1));
        Assert.False(device.Refreshed);
    }

    [Fact]
    public void TheRun_FollowsTheDrivesProgressToCompletion_AndHoldsTheLocksUntilThen()
    {
        var volumeLock = new Lock();
        var device = new FakeDevice(
            StatusLog(state: 0, blockEraseSeconds: 900),
            StatusLog(state: 2, progress: 0x8000),
            StatusLog(state: 1));
        var progress = new Reports();

        var result = SecureEraseService.RunSanitize(
            1, ['E'], SecureEraseService.SanitizeMethod.BlockErase, _ => volumeLock,
            () =>
            {
                Assert.False(volumeLock.Disposed);
                return device;
            },
            null, progress, TimeSpan.Zero, TestContext.Current.CancellationToken);

        Assert.True(result.Completed);
        Assert.Equal([50.0], progress.Values);
        Assert.Equal(1800u, Assert.Single(device.Requests).TimeoutInSeconds);
        Assert.True(device.Refreshed);
        Assert.True(volumeLock.Disposed);
    }

    /// <summary>A sanitize status log page (81h) with the given state, progress and block-erase estimate.</summary>
    private static SanitizeStatus StatusLog(int state, ushort progress = 0xFFFF, uint blockEraseSeconds = uint.MaxValue)
    {
        var page = new byte[SanitizeStatus.LogLength];
        BitConverter.TryWriteBytes(page.AsSpan(0), progress);
        BitConverter.TryWriteBytes(page.AsSpan(2), (ushort)state);
        BitConverter.TryWriteBytes(page.AsSpan(8), uint.MaxValue);
        BitConverter.TryWriteBytes(page.AsSpan(12), blockEraseSeconds);
        BitConverter.TryWriteBytes(page.AsSpan(16), uint.MaxValue);
        return SanitizeStatus.Parse(page);
    }

    private sealed class FakeDevice(params SanitizeStatus[] statuses) : INvmeSanitizeDevice
    {
        private readonly Queue<SanitizeStatus> _statuses = new(statuses);

        public List<StorageReinitializeMedia> Requests { get; } = [];
        public bool Refreshed { get; private set; }

        // The last status repeats, the way a drive keeps reporting its most recent sanitize.
        public SanitizeStatus? ReadStatus() =>
            _statuses.Count switch { 0 => null, 1 => _statuses.Peek(), _ => _statuses.Dequeue() };

        public void Sanitize(StorageReinitializeMedia request) => Requests.Add(request);

        public void RefreshLayout() => Refreshed = true;

        public void Dispose()
        {
        }
    }

    private sealed class Lock : IDisposable
    {
        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class Reports : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value) => Values.Add(value);
    }
}
