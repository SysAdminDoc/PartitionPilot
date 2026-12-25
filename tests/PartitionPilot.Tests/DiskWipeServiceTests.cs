namespace PartitionPilot.Tests;

public sealed class DiskWipeServiceTests
{
    // 64 MiB plus three sectors, so the last block is shorter than a whole MiB.
    private const long DiskLength = 64L * 1024 * 1024 + 3 * 512;

    [Fact]
    public void OnePass_LeavesEveryByteZero_IncludingAShortLastBlock()
    {
        var disk = MemoryDisk.Filled(DiskLength, 0x5A);

        var result = DiskWipeService.Wipe(disk, passes: 1, new NullLog());

        Assert.True(result.Wiped);
        Assert.Equal(DiskLength, result.BytesWritten);
        Assert.Equal(DiskLength, result.ReadBack!.BytesRead);
        Assert.Equal(-1, disk.Data.AsSpan().IndexOfAnyExcept((byte)0));
    }

    [Fact]
    public void AWriteThatFails_StopsTheWipeAndNamesThePassAndOffset()
    {
        const long failAt = 5L * 1024 * 1024;
        var disk = MemoryDisk.Filled(DiskLength, 0x5A);
        disk.FailWriteAt = failAt;

        var error = Assert.Throws<DiskWipeException>(() => DiskWipeService.Wipe(disk, passes: 1, new NullLog()));

        Assert.Equal(1, error.Pass);
        Assert.Equal(failAt, error.Offset);
    }

    [Fact]
    public void AByteThatDoesNotTakeTheWrite_IsReportedByTheReadBack_AndTheDiskIsNotWiped()
    {
        const long stuckAt = 40L * 1024 * 1024 + 7;
        var disk = MemoryDisk.Filled(DiskLength, 0x5A);
        disk.StuckByteAt = stuckAt;

        var result = DiskWipeService.Wipe(disk, passes: 1, new NullLog());

        Assert.False(result.Wiped);
        Assert.Equal(1, result.ReadBack!.NonZeroBytes);
        Assert.Equal(stuckAt, result.ReadBack.FirstNonZeroOffset);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void EachPass_WritesTheWholeDiskOnce_ThroughRawWritesOnly(int passes)
    {
        var disk = MemoryDisk.Filled(DiskLength, 0x5A);

        var result = DiskWipeService.Wipe(disk, passes, new NullLog());

        Assert.True(result.Wiped);
        Assert.Equal(passes, result.PassesCompleted);
        Assert.Equal(passes * DiskLength, disk.BytesWritten);
    }

    [Fact]
    public void AWriteErrorInPassTwoOfThree_NamesPassTwoAndTheOffset()
    {
        const long failAt = 9L * 1024 * 1024;
        var disk = MemoryDisk.Filled(DiskLength, 0x5A);
        disk.FailWriteAt = failAt;
        disk.FailFromPass = 2;

        var error = Assert.Throws<DiskWipeException>(() => DiskWipeService.Wipe(disk, passes: 3, new NullLog()));

        Assert.Equal(2, error.Pass);
        Assert.Equal(failAt, error.Offset);
    }

    [Fact]
    public void ReadBack_CountsTheNonZeroBytes_AndWritesNothing()
    {
        var disk = MemoryDisk.Filled(DiskLength, 0);
        disk.Data[1234] = 1;
        disk.Data[DiskLength - 1] = 0xFF;

        var result = DiskWipeService.ReadBack(disk, new NullLog());

        Assert.Equal(2, result.NonZeroBytes);
        Assert.Equal(1234, result.FirstNonZeroOffset);
        Assert.False(result.AllZero);
        Assert.Equal(0, disk.Writes);
    }

    private sealed class MemoryDisk : IRawDisk
    {
        public required byte[] Data { get; init; }
        public long? FailWriteAt { get; set; }
        public int FailFromPass { get; set; } = 1;
        public long? StuckByteAt { get; set; }
        public int Writes { get; private set; }
        public long BytesWritten { get; private set; }

        // A pass starts with the write at offset 0.
        private int _pass;

        public long Length => Data.LongLength;

        public static MemoryDisk Filled(long length, byte value)
        {
            var data = new byte[length];
            Array.Fill(data, value);
            return new MemoryDisk { Data = data };
        }

        public void WriteAt(long offset, ReadOnlySpan<byte> data)
        {
            if (offset == 0)
                _pass++;
            if (_pass >= FailFromPass && FailWriteAt is { } failAt && failAt >= offset && failAt < offset + data.Length)
                throw new IOException("The request could not be performed because of an I/O device error.");

            Writes++;
            BytesWritten += data.Length;
            data.CopyTo(Data.AsSpan(checked((int)offset), data.Length));
            if (StuckByteAt is { } stuck && stuck >= offset && stuck < offset + data.Length)
                Data[stuck] = 0xAB;
        }

        public void ReadAt(long offset, Span<byte> buffer) =>
            Data.AsSpan(checked((int)offset), buffer.Length).CopyTo(buffer);

        public void Dispose()
        {
        }
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message)
        {
        }
    }
}
