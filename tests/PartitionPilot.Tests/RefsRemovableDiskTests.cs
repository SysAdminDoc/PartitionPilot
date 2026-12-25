namespace PartitionPilot.Tests;

[Collection(LocalizationCollection.Name)]
public sealed class RefsRemovableDiskTests
{
    [Theory]
    [InlineData("USB", FilesystemOperation.Create, false)]
    [InlineData("USB", FilesystemOperation.Format, false)]
    [InlineData("SD", FilesystemOperation.Create, false)]
    [InlineData("MMC", FilesystemOperation.Format, false)]
    [InlineData("usb", FilesystemOperation.Format, false)]
    [InlineData("SATA", FilesystemOperation.Create, true)]
    [InlineData("NVMe", FilesystemOperation.Format, true)]
    [InlineData("SAS", FilesystemOperation.Create, true)]
    [InlineData("", FilesystemOperation.Create, true)]
    [InlineData(null, FilesystemOperation.Format, true)]
    // A ReFS volume that is already on the stick can still be checked, labelled and extended.
    [InlineData("USB", FilesystemOperation.Check, true)]
    [InlineData("USB", FilesystemOperation.Label, true)]
    [InlineData("USB", FilesystemOperation.Extend, true)]
    public void Refs_ByBusType(string? busType, FilesystemOperation operation, bool allowed)
    {
        var result = FilesystemCapabilityService.Evaluate("ReFS", operation, busType);

        Assert.Equal(allowed, result.IsAllowed);
        if (!allowed)
            Assert.Equal(CoreStrings.Format("RefsRemovableBlocked", busType!.Trim()), result.Reason);
    }

    [Theory]
    [InlineData("NTFS")]
    [InlineData("exFAT")]
    [InlineData("FAT32")]
    public void OtherFileSystems_StayAllowedOnUsb(string fileSystem)
    {
        Assert.True(FilesystemCapabilityService.Evaluate(fileSystem, FilesystemOperation.Create, "USB").IsAllowed);
        Assert.True(FilesystemCapabilityService.Evaluate(fileSystem, FilesystemOperation.Format, "USB").IsAllowed);
    }

    [Theory]
    [InlineData(7, "USB")]
    [InlineData(10, "SAS")]
    [InlineData(11, "SATA")]
    [InlineData(12, "SD")]
    [InlineData(13, "MMC")]
    [InlineData(17, "NVMe")]
    public void BusTypeNumbers_FollowWindowsOwnTable(int number, string name)
    {
        Assert.Equal(name, WmiDiskService.MapBusType(number));
    }

    [Fact]
    public void PlanAndLayout_RefuseRefsOnAUsbDisk_AndAnExistingVolumeIsFlagged()
    {
        var planError = Assert.Throws<ArgumentException>(() => PartitionPlanService.Build(
            new PartitionPlanRequest("format", 3, 1, "ReFS", null, null, null, Apply: false, BusType: "USB")));
        Assert.Equal(CoreStrings.Format("RefsRemovableBlocked", "USB"), planError.Message);

        var usbDisk = new DiskInfo { Number = 3, PartitionStyle = "GPT", BusType = "USB", Size = 64L << 30 };
        var spec = new PartitionLayoutSpec
        {
            Style = "GPT",
            Partitions = [new PartitionSpec { FileSystem = "ReFS", UseMaximumSize = true }]
        };
        var blocked = Assert.Single(LayoutDiffService.ComputeDiff(spec, usbDisk, [], allowDestructiveReplace: true));
        Assert.Equal("Blocked", blocked.Action);

        var existing = new PartitionInfo { PartitionNumber = 1, DriveLetter = 'G', FileSystem = "ReFS" };
        existing.RefsOnRemovableDisk = FilesystemCapabilityService.IsRefsOnRemovableBus(existing.FileSystem, usbDisk.BusType);
        Assert.StartsWith(CoreStrings.Get("PartitionDetailRefsRemovable"), existing.Details);
        Assert.Equal(CoreStrings.Get("RefsRemovableExistingWarning"), existing.WarningText);
    }
}
