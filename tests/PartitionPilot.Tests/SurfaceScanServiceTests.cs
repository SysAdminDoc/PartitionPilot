namespace PartitionPilot.Tests;

public sealed class SurfaceScanServiceTests
{
    private const long EightMb = 8L * 1024 * 1024;

    [Fact]
    public async Task DiskAndVolumeScans_OpenTheTargetForReadingOnly()
    {
        var opener = new RecordingOpener();

        var disk = await SurfaceScanService.ScanDiskAsync(3, new NullLog(), opener: opener,
            ct: TestContext.Current.CancellationToken);
        var volume = await SurfaceScanService.ScanVolumeAsync('e', new NullLog(), opener: opener,
            ct: TestContext.Current.CancellationToken);

        Assert.Equal(["disk 3 writable=False", "volume E writable=False"], opener.Calls);
        Assert.Equal(0, opener.Opened.Sum(device => device.Writes));
        Assert.Equal("Disk 3", disk.Target);
        Assert.Equal("E:", volume.Target);
        Assert.True(disk.Clean);
    }

    [Fact]
    public void AnUnreadableSectorAndASlowBlock_AreBothReportedByOffset()
    {
        const long badSector = 3L * 1024 * 1024 + 7 * 512;
        const long slowBlock = 5L * 1024 * 1024;
        var clock = new ManualClock();
        var device = MemoryDisk.Patterned(EightMb);
        device.MakeUnreadable(badSector, 512);
        device.BeforeRead = offset =>
        {
            if (offset == slowBlock)
                clock.Advance(TimeSpan.FromMilliseconds(600));
        };

        var report = SurfaceScanService.Scan(device, "Disk 9", SurfaceScanService.DefaultSlowLimit, clock,
            new NullLog(), null, TestContext.Current.CancellationToken);

        Assert.Equal([new SkippedRange(badSector, 512)], report.Unreadable);
        var slow = Assert.Single(report.SlowReads);
        Assert.Equal(slowBlock, slow.Offset);
        Assert.Equal(TimeSpan.FromMilliseconds(600), slow.Duration);
        Assert.Equal(EightMb, report.BytesScanned);
        Assert.False(report.Clean);
        Assert.Contains(CoreStrings.Format("SurfaceScanUnreadableLine", badSector, 512), report.FormatReport());
        Assert.Contains(CoreStrings.Format("SurfaceScanSlowLine", slowBlock, 600), report.FormatReport());
    }

    private sealed class RecordingOpener : IRawDeviceOpener
    {
        public List<string> Calls { get; } = [];
        public List<MemoryDisk> Opened { get; } = [];

        public IRawDisk OpenDisk(int diskNumber, bool writable) => Open($"disk {diskNumber} writable={writable}");

        public IRawDisk OpenVolume(char driveLetter, bool writable) => Open($"volume {driveLetter} writable={writable}");

        private MemoryDisk Open(string call)
        {
            Calls.Add(call);
            var device = MemoryDisk.Filled(2L * 1024 * 1024, 0x11);
            Opened.Add(device);
            return device;
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by) => _ticks += by.Ticks;
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message)
        {
        }
    }
}
