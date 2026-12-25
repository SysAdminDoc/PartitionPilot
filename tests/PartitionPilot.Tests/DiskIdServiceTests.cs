using System.Text;
using Xunit;

namespace PartitionPilot.Tests;

public class DiskIdServiceTests
{
    private const long EightMb = 8L * 1024 * 1024;

    [Fact]
    public void Clone_OfAGptDisk_ReportsTheDiskGuidBothDisksNowShare()
    {
        var diskGuid = Guid.Parse("6c1f8a3e-92d4-4b7a-a1e5-3f0d9c2b8e47");
        var source = MemoryDisk.Patterned(EightMb);
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(source.Data, 512);
        Assert.True(diskGuid.TryWriteBytes(source.Data.AsSpan(512 + 56, 16)));
        var destination = MemoryDisk.Filled(EightMb, 0xEE);

        var result = SectorCloneService.CloneDevices(source, destination, EightMb, new NullLog(), null,
            TestContext.Current.CancellationToken, rescue: false, verify: false);

        Assert.Equal(new DiskId(true, "6C1F8A3E-92D4-4B7A-A1E5-3F0D9C2B8E47"), result.SharedDiskId);
        Assert.Contains(CoreStrings.Format("CloneSharedDiskId", "6C1F8A3E-92D4-4B7A-A1E5-3F0D9C2B8E47"),
            result.FormatReport());
    }

    [Fact]
    public void Parse_ReadsTheMbrSignatureTheWayDiskpartShowsIt_AndIgnoresAZeroOrMissingOne()
    {
        var sectors = new byte[1024];
        sectors[510] = 0x55;
        sectors[511] = 0xAA;
        Assert.Null(DiskIdService.Parse(sectors, 512));

        new byte[] { 0x4D, 0x3C, 0x2B, 0x1A }.CopyTo(sectors, 440);
        Assert.Equal(new DiskId(false, "1A2B3C4D"), DiskIdService.Parse(sectors, 512));

        sectors[511] = 0;
        Assert.Null(DiskIdService.Parse(sectors, 512));
    }

    [Fact]
    public void NewId_RefusesTheDiskWindowsStartedFrom_AndOnlyOnlinesAnOfflineDisk()
    {
        var running = new DiskInfo { Number = 0, PartitionStyle = "GPT" };
        var clone = new DiskInfo { Number = 2, PartitionStyle = "MBR", IsOffline = true };

        Assert.Equal(CoreStrings.Format("NewDiskIdRunningWindows", 0),
            DiskIdService.CheckNewId(running, [new PartitionInfo { PartitionNumber = 3, IsBoot = true }]));
        Assert.Equal(CoreStrings.Get("NewDiskIdNeedsGptOrMbr"),
            DiskIdService.CheckNewId(new DiskInfo { Number = 4, PartitionStyle = "RAW" }, []));
        Assert.Null(DiskIdService.CheckNewId(clone, [new PartitionInfo { PartitionNumber = 1, DriveLetter = 'F' }]));

        var id = new DiskId(false, "0BADF00D");
        Assert.Equal("select disk 2\nuniqueid disk id=0BADF00D\nonline disk", DiskIdService.BuildNewIdScript(clone, id));
        clone.IsOffline = false;
        Assert.Equal("select disk 2\nuniqueid disk id=0BADF00D", DiskIdService.BuildNewIdScript(clone, id));
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }
}
