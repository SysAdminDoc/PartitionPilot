namespace PartitionPilot.Tests;

public class CapacityCheckTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Fact]
    public void Check_ReportsAFakeThatWrapsAt8GiBAs8GiBAndPutsEverythingBack()
    {
        using var device = new FakeFlash(declared: 64 * GiB, real: 8 * GiB);

        var result = CapacityCheckService.Check(device, new TestLog(), null, CancellationToken.None, seed: 1);

        Assert.False(result.Genuine);
        Assert.Equal(8 * GiB, result.FirstBadOffset);
        Assert.InRange(result.RealBytes, 8 * GiB - CapacityCheckService.RefineGapBytes, 8 * GiB);
        Assert.True(device.HoldsOnlyItsOriginalData());
    }

    [Fact]
    public void Check_ReportsAnHonestDeviceAtFullSizeAndLeavesItByteIdentical()
    {
        using var device = new FakeFlash(declared: 64 * GiB, real: 64 * GiB);

        var result = CapacityCheckService.Check(device, new TestLog(), null, CancellationToken.None, seed: 2);

        Assert.True(result.Genuine);
        Assert.Equal(64 * GiB, result.RealBytes);
        Assert.True(device.Writes >= CapacityCheckService.BlocksPerPass * 2);
        Assert.True(device.HoldsOnlyItsOriginalData());
    }

    [Fact]
    public void GetRefusal_RefusesAFixedInternalDisk()
    {
        Assert.NotNull(CapacityCheckService.GetRefusal(new DiskInfo { Number = 0, BusType = "NVMe", Size = GiB }, []));
        Assert.NotNull(CapacityCheckService.GetRefusal(new DiskInfo { Number = 1, BusType = "SATA", Size = GiB }, []));
        Assert.Null(CapacityCheckService.GetRefusal(new DiskInfo { Number = 3, BusType = "USB", Size = GiB }, []));
        Assert.Null(CapacityCheckService.GetRefusal(new DiskInfo { Number = 4, BusType = "SD", Size = GiB }, []));
    }

    private sealed class TestLog : IActivityLog
    {
        public void Log(string message) { }
    }

    /// <summary>
    /// Flash that reports <c>declared</c> bytes but stores <c>real</c>, mapping every address back onto the
    /// first <c>real</c> bytes the way a controller that ignores the high address bits does. Unwritten
    /// blocks read as data derived from their physical address, so anything left changed shows up.
    /// </summary>
    private sealed class FakeFlash(long declared, long real) : IRawDisk
    {
        private readonly Dictionary<long, byte[]> _written = new();

        public long Length => declared;
        public int SectorSize => 512;
        public int Writes { get; private set; }

        public void WriteAt(long offset, ReadOnlySpan<byte> data)
        {
            Assert.Equal(0, offset % CapacityCheckService.BlockSize);
            Assert.Equal(CapacityCheckService.BlockSize, data.Length);
            Writes++;
            _written[offset % real] = data.ToArray();
        }

        public void ReadAt(long offset, Span<byte> buffer)
        {
            var physical = offset % real;
            if (_written.TryGetValue(physical, out var data))
                data.CopyTo(buffer);
            else
                Original(physical, buffer);
        }

        public bool HoldsOnlyItsOriginalData()
        {
            var expected = new byte[CapacityCheckService.BlockSize];
            foreach (var (physical, data) in _written)
            {
                Original(physical, expected);
                if (!data.AsSpan().SequenceEqual(expected))
                    return false;
            }
            return true;
        }

        private static void Original(long physical, Span<byte> buffer) =>
            new Random((int)(physical / CapacityCheckService.BlockSize * 2654435761L % int.MaxValue)).NextBytes(buffer);

        public void Dispose() { }
    }
}
