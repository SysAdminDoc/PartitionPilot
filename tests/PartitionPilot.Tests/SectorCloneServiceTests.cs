namespace PartitionPilot.Tests;

public class SectorCloneServiceTests
{
    [Fact]
    public void ValidateClone_ThrowsForSameDisk()
    {
        var disk = new DiskInfo { Number = 0, Size = 1000 };
        Assert.Throws<InvalidOperationException>(() =>
            SectorCloneService.ValidateClone(disk, disk));
    }

    [Fact]
    public void ValidateClone_ThrowsWhenDestinationSmaller()
    {
        var source = new DiskInfo { Number = 0, Size = 500_000_000_000 };
        var dest = new DiskInfo { Number = 1, Size = 256_000_000_000 };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SectorCloneService.ValidateClone(source, dest));
        Assert.Contains("smaller", ex.Message);
    }

    [Fact]
    public void ValidateClone_ThrowsWhenDestinationPooled()
    {
        var source = new DiskInfo { Number = 0, Size = 500_000_000_000 };
        var dest = new DiskInfo { Number = 1, Size = 500_000_000_000, StoragePoolName = "MyPool" };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SectorCloneService.ValidateClone(source, dest));
        Assert.Contains("pooled", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateClone_ThrowsWhenSourcePooled()
    {
        var source = new DiskInfo { Number = 0, Size = 500_000_000_000, StoragePoolName = "Pool1" };
        var dest = new DiskInfo { Number = 1, Size = 500_000_000_000 };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SectorCloneService.ValidateClone(source, dest));
        Assert.Contains("pooled", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ValidateClone_AllowsEqualSizeDisks()
    {
        var source = new DiskInfo { Number = 0, Size = 500_000_000_000 };
        var dest = new DiskInfo { Number = 1, Size = 500_000_000_000 };

        SectorCloneService.ValidateClone(source, dest);
    }

    [Fact]
    public void ValidateClone_AllowsLargerDestination()
    {
        var source = new DiskInfo { Number = 0, Size = 256_000_000_000 };
        var dest = new DiskInfo { Number = 1, Size = 500_000_000_000 };

        SectorCloneService.ValidateClone(source, dest);
    }

    [Fact]
    public void SectorCloneProgress_PercentComplete_CalculatesCorrectly()
    {
        var progress = new SectorCloneProgress { BytesCopied = 250, TotalBytes = 1000 };
        Assert.Equal(25.0, progress.PercentComplete);
    }

    [Fact]
    public void SectorCloneProgress_PercentComplete_HandlesZeroTotal()
    {
        var progress = new SectorCloneProgress { BytesCopied = 100, TotalBytes = 0 };
        Assert.Equal(0, progress.PercentComplete);
    }

    [Fact]
    public void SectorCloneProgress_RateText_FormatsWhenPositive()
    {
        var progress = new SectorCloneProgress { BytesPerSecond = 104_857_600 };
        Assert.Contains("/s", progress.RateText);
    }

    [Fact]
    public void SectorCloneProgress_RateText_EmptyWhenZero()
    {
        var progress = new SectorCloneProgress { BytesPerSecond = 0 };
        Assert.Equal("", progress.RateText);
    }

    [Fact]
    public void SectorCloneProgress_ProgressText_IncludesPercent()
    {
        var progress = new SectorCloneProgress { BytesCopied = 500, TotalBytes = 1000 };
        Assert.Contains("50.0%", progress.ProgressText);
    }

    [Fact]
    public void SectorCloneProgress_ProgressText_IncludesPhase()
    {
        var progress = new SectorCloneProgress { BytesCopied = 500, TotalBytes = 1000, Phase = "Verifying" };
        Assert.StartsWith("Verifying:", progress.ProgressText);
    }

    [Fact]
    public void SectorCloneResult_FormatReport_ShowsBadSectors()
    {
        var result = new SectorCloneResult
        {
            BytesCopied = 1_048_576,
            TotalBytes = 1_048_576,
            CopyDuration = TimeSpan.FromSeconds(5),
            SkippedRanges = [new SkippedRange(4096, 512), new SkippedRange(1_048_576, 1024)]
        };
        var report = result.FormatReport();
        Assert.Contains("in 2 range(s)", report);
        Assert.Contains("offset 4096, 512 bytes", report);
        Assert.Contains("offset 1048576, 1024 bytes", report);
    }

    [Fact]
    public void SectorCloneResult_FormatReport_ShowsVerificationPassed()
    {
        var result = new SectorCloneResult
        {
            BytesCopied = 1_048_576,
            TotalBytes = 1_048_576,
            CopyDuration = TimeSpan.FromSeconds(5),
            VerificationPassed = true,
            VerifyDuration = TimeSpan.FromSeconds(3)
        };
        var report = result.FormatReport();
        Assert.Contains("PASSED", report);
    }

    [Fact]
    public void SectorCloneResult_FormatReport_ShowsVerificationFailed()
    {
        var result = new SectorCloneResult
        {
            BytesCopied = 1_048_576,
            TotalBytes = 1_048_576,
            CopyDuration = TimeSpan.FromSeconds(5),
            VerificationPassed = false,
            VerificationMismatches = 3,
            VerifyDuration = TimeSpan.FromSeconds(3)
        };
        var report = result.FormatReport();
        Assert.Contains("FAILED", report);
        Assert.Contains("3 mismatched", report);
    }

    [Fact]
    public void SectorCloneResult_HasBadSectors_ReturnsFalseWhenEmpty()
    {
        var result = new SectorCloneResult();
        Assert.False(result.HasBadSectors);
    }

    private const long EightMb = 8L * 1024 * 1024;

    [Fact]
    public void Rescue_OneBadSector_IsTheOnlyDifferenceAndIsReportedAsOneRange()
    {
        const long bad = 4L * 1024 * 1024 + 3 * 512;
        var source = MemoryDisk.Patterned(EightMb);
        source.MakeUnreadable(bad, 512);
        var destination = MemoryDisk.Filled(EightMb, 0xEE);

        var result = SectorCloneService.CloneDevices(source, destination, EightMb, new NullLog(), null,
            TestContext.Current.CancellationToken, rescue: true, verify: true);

        Assert.Equal([new SkippedRange(bad, 512)], result.SkippedRanges);
        Assert.True(destination.Data.AsSpan(0, (int)bad).SequenceEqual(source.Data.AsSpan(0, (int)bad)));
        Assert.Equal(-1, destination.Data.AsSpan((int)bad, 512).IndexOfAnyExcept((byte)0));
        Assert.True(destination.Data.AsSpan((int)bad + 512).SequenceEqual(source.Data.AsSpan((int)bad + 512)));
        Assert.True(result.VerificationPassed);
    }

    [Fact]
    public void Rescue_TwoBadRegions_LeaveEveryByteAfterThemAligned()
    {
        var source = MemoryDisk.Patterned(EightMb);
        source.MakeUnreadable(1_048_576 + 512, 3 * 512);
        source.MakeUnreadable(6L * 1024 * 1024 - 512, 1024);
        var destination = MemoryDisk.Filled(EightMb, 0xEE);

        var result = SectorCloneService.CloneDevices(source, destination, EightMb, new NullLog(), null,
            TestContext.Current.CancellationToken, rescue: true, verify: true);

        Assert.Equal(2, result.SkippedRanges.Count);
        var after = (int)result.SkippedRanges[1].End;
        Assert.True(destination.Data.AsSpan(after).SequenceEqual(source.Data.AsSpan(after)));
        Assert.True(result.VerificationPassed);
        Assert.Equal(0, result.VerificationMismatches);
    }

    [Fact]
    public void WithoutRescue_AReadErrorStopsTheCloneAndNamesTheOffset()
    {
        var source = MemoryDisk.Patterned(EightMb);
        source.MakeUnreadable(2L * 1024 * 1024, 512);

        var error = Assert.Throws<IOException>(() => SectorCloneService.CloneDevices(source,
            MemoryDisk.Filled(EightMb, 0), EightMb, new NullLog(), null,
            TestContext.Current.CancellationToken, rescue: false, verify: false));

        Assert.Equal(CoreStrings.Format("CloneReadFailed", 2L * 1024 * 1024), error.Message);
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message)
        {
        }
    }
}
