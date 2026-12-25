namespace PartitionPilot.Tests;

public class KeepAwakeScopeTests
{
    private const long FourMb = 4L * 1024 * 1024;

    [Fact]
    public async Task SurfaceScan_HoldsTheRequestWhileReading_AndReleasesItOnSuccessFailureAndCancel()
    {
        var power = new FakePower();
        KeepAwakeScope.Override = power;
        var ct = TestContext.Current.CancellationToken;

        var disk = MemoryDisk.Patterned(FourMb);
        var heldWhileReading = false;
        disk.BeforeRead = _ => heldWhileReading |= power.Held;
        await SurfaceScanService.ScanDiskAsync(1, new NullLog(), opener: new Opener(() => disk), ct: ct);
        Assert.True(heldWhileReading);
        Assert.False(power.Held);

        await Assert.ThrowsAsync<IOException>(() => SurfaceScanService.ScanDiskAsync(2, new NullLog(),
            opener: new Opener(() => throw new IOException("The device is not ready.")), ct: ct));
        Assert.False(power.Held);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopped = await SurfaceScanService.ScanVolumeAsync('e', new NullLog(),
            opener: new Opener(() => MemoryDisk.Patterned(FourMb)), ct: cancelled.Token);
        Assert.True(stopped.Stopped);
        Assert.False(power.Held);

        Assert.Equal(
            ["PartitionPilot: surface-scanning Disk 1", "PartitionPilot: surface-scanning Disk 2", "PartitionPilot: surface-scanning E:"],
            power.Reasons);
        Assert.Equal(3, power.Closed);
    }

    [Fact]
    public void Begin_GoesOnWithoutTheRequestWhenWindowsRefusesIt_AndClosesAHalfMadeOne()
    {
        var power = new FakePower { RefuseSet = true };
        KeepAwakeScope.Override = power;

        using (var scope = KeepAwakeScope.Begin("wiping Disk 4"))
            Assert.False(scope.IsHeld);

        Assert.Equal(1, power.Closed);
        Assert.Equal(0, power.Cleared);
    }

    private sealed class FakePower : IPowerRequests
    {
        private int _next = 100;
        public List<string> Reasons { get; } = [];
        public bool RefuseSet { get; init; }
        public bool Held { get; private set; }
        public int Cleared { get; private set; }
        public int Closed { get; private set; }

        public IntPtr Create(string reason)
        {
            Reasons.Add(reason);
            return new IntPtr(_next++);
        }

        public bool SetSystemRequired(IntPtr request) => Held = !RefuseSet;

        public bool ClearSystemRequired(IntPtr request)
        {
            Held = false;
            Cleared++;
            return true;
        }

        public void Close(IntPtr request) => Closed++;
    }

    private sealed class Opener(Func<IRawDisk> open) : IRawDeviceOpener
    {
        public IRawDisk OpenDisk(int diskNumber, bool writable) => open();
        public IRawDisk OpenVolume(char driveLetter, bool writable) => open();
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }
}
