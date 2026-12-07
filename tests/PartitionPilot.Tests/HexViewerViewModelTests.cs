namespace PartitionPilot.Tests;

public class HexViewerViewModelTests
{
    [Fact]
    public async Task SimulationMode_ShowsSyntheticSectorsWithoutOpeningADisk()
    {
        // No machine has a PhysicalDrive250, so a real open would fail and leave the dump empty.
        var viewModel = new HexViewerViewModel(new SimulatedDiskService(), new ActivityLog())
        {
            SelectedDisk = new DiskInfo
            {
                Number = 250,
                FriendlyName = "Simulated GPT disk",
                Size = 2_000_398_934_016,
                PartitionStyle = "GPT",
                LogicalSectorSize = 512
            }
        };

        await viewModel.ReadSectorAsync();

        Assert.Contains("000001F0", viewModel.HexText);
        Assert.Contains("55 AA  |", viewModel.HexText);
    }

    [Fact]
    public void SimulatedSectors_LookLikeTheDiskTheyBelongTo()
    {
        var gpt = new DiskInfo { Size = 1_048_576, PartitionStyle = "GPT", LogicalSectorSize = 512 };
        var mbr = new DiskInfo { Size = 1_048_576, PartitionStyle = "MBR", LogicalSectorSize = 512 };

        var gptBoot = SimulatedDiskService.ReadSector(gpt, 0, 512);
        Assert.Equal(512, gptBoot.Length);
        Assert.Equal(0xEE, gptBoot[0x1BE + 4]);
        Assert.Equal(new byte[] { 0x55, 0xAA }, gptBoot[0x1FE..]);
        Assert.Equal("EFI PART"u8.ToArray(), SimulatedDiskService.ReadSector(gpt, 1, 512)[..8]);

        Assert.Equal(0x0C, SimulatedDiskService.ReadSector(mbr, 0, 512)[0x1BE + 4]);
        Assert.All(SimulatedDiskService.ReadSector(mbr, 1, 512), b => Assert.Equal(0, b));
        Assert.Equal(4096, SimulatedDiskService.ReadSector(gpt, 2, 4096).Length);
    }

    [Fact]
    public void SimulatedSectors_PastTheEndOfTheDiskFailLikeARealRead()
    {
        var disk = new DiskInfo { Size = 1_048_576, PartitionStyle = "GPT", LogicalSectorSize = 512 };

        Assert.Throws<IOException>(() => SimulatedDiskService.ReadSector(disk, 2048, 512));
        Assert.Equal(512, SimulatedDiskService.ReadSector(disk, 2047, 512).Length);
    }
}
