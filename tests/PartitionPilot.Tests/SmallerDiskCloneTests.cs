namespace PartitionPilot.Tests;

public class SmallerDiskCloneTests
{
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * Mb;

    [Fact]
    public void Planner_FitsAWindowsDiskOntoASmallerOneInProportion()
    {
        // A 500 GB Windows disk: EFI, MSR, C: (400 GB, 150 GB minimum), Recovery, D: (99 GB, 10 GB minimum).
        ClonePartitionSource[] source =
        [
            new(1, 1 * Mb, 100 * Mb, false, 0),
            new(2, 101 * Mb, 16 * Mb, false, 0),
            new(3, 117 * Mb, 400 * Gb, true, 150 * Gb),
            new(4, 117 * Mb + 400 * Gb, 750 * Mb, false, 0),
            new(5, 117 * Mb + 400 * Gb + 750 * Mb, 99 * Gb, true, 10 * Gb)
        ];
        const long destination = 256L * 1000 * 1000 * 1000;

        var plan = SmallerDiskClonePlanner.Plan(source, destination, 512);

        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, plan.Select(p => p.Number));
        Assert.All(plan, p => Assert.Equal(0, p.Offset % Mb));
        Assert.Equal(1 * Mb, plan[0].Offset);
        Assert.Equal(new[] { 100 * Mb, 16 * Mb, 750 * Mb }, new[] { plan[0].Size, plan[1].Size, plan[3].Size });
        for (var i = 1; i < plan.Count; i++)
            Assert.True(plan[i].Offset >= plan[i - 1].Offset + plan[i - 1].Size);
        Assert.True(plan[^1].Offset + plan[^1].Size <= destination - 128 * 128 - 512);

        // C: and D: share what's left about 4 to 1, as on the source, and both stay above their minimums.
        Assert.True(plan[2].Shrinks && plan[4].Shrinks);
        Assert.True(plan[2].Size >= 150 * Gb && plan[4].Size >= 10 * Gb);
        Assert.InRange((double)plan[2].Size / plan[4].Size, 3.9, 4.2);
        Assert.True(destination - (plan[^1].Offset + plan[^1].Size) < 3 * Mb);
    }

    [Fact]
    public void Planner_RefusesADestinationSmallerThanTheMinimums()
    {
        ClonePartitionSource[] source =
        [
            new(1, 1 * Mb, 100 * Mb, false, 0),
            new(2, 101 * Mb, 400 * Gb, true, 150 * Gb)
        ];

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            SmallerDiskClonePlanner.Plan(source, 128L * 1000 * 1000 * 1000, 512));
        Assert.Contains(SizeUtil.Format(128L * 1000 * 1000 * 1000), refusal.Message);
    }

    [Fact]
    public void Copier_CopiesTheUsedClustersAndTheBackupBootSectorOnly()
    {
        const int cluster = 4096;
        const long volumeOffset = 1 * Mb;
        const long volumeBytes = 64 * cluster;      // 64 clusters, the last one holding the backup boot sector
        var source = MemoryDisk.Patterned(4 * Mb);
        var destination = MemoryDisk.Filled(4 * Mb, 0);

        // Clusters 0-2 and 10-11 in use, bit order as FSCTL_GET_VOLUME_BITMAP returns it.
        var bitmap = new byte[8];
        bitmap[0] = 0b0000_0111;
        bitmap[1] = 0b0000_1100;
        var runs = AllocatedClusterCopier.RunsFromBitmap(bitmap, 63);
        Assert.Equal(new[] { new ClusterRun(0, 3), new ClusterRun(10, 2) }, runs);

        var copied = AllocatedClusterCopier.Copy(source, volumeOffset, destination, 2 * Mb, runs, cluster, volumeBytes);

        Assert.Equal(5 * cluster + 512, copied);
        byte[] At(MemoryDisk disk, long offset, long length) => disk.Data.AsSpan((int)offset, (int)length).ToArray();
        Assert.Equal(At(source, volumeOffset, 3 * cluster), At(destination, 2 * Mb, 3 * cluster));
        Assert.Equal(At(source, volumeOffset + 10 * cluster, 2 * cluster), At(destination, 2 * Mb + 10 * cluster, 2 * cluster));
        Assert.Equal(At(source, volumeOffset + volumeBytes - 512, 512), At(destination, 2 * Mb + volumeBytes - 512, 512));
        Assert.All(At(destination, 2 * Mb + 3 * cluster, 7 * cluster), b => Assert.Equal(0, b));
        Assert.All(At(destination, 2 * Mb + 12 * cluster, volumeBytes - 12 * cluster - 512), b => Assert.Equal(0, b));
    }

    [Fact]
    public void GptLayout_WritesATableThatReadsBackAndThatTheMoveServiceAccepts()
    {
        var disk = MemoryDisk.Filled(64 * Mb, 0);
        var layout = new GptDiskLayout(Guid.NewGuid(),
        [
            new GptPartitionEntry(new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B"), Guid.NewGuid(), 2048, 2048 + 204799 / 4, 0x8000000000000000, "EFI system partition"),
            new GptPartitionEntry(new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7"), Guid.NewGuid(), 65536, 98303, 0, "Basic data partition")
        ]);

        GptLayout.Write(disk, layout);

        var read = GptLayout.Read(disk);
        Assert.NotNull(read);
        Assert.Equal(layout.DiskGuid, read.DiskGuid);
        Assert.Equal(layout.Entries, read.Entries);
        // The table is valid where another reader looks too: the move service plans against it.
        var journal = PartitionMoveService.Plan(disk, 65536, 57344);
        Assert.Equal("GPT", journal.Table);
        Assert.Equal(1, journal.EntryIndex);
    }
}
