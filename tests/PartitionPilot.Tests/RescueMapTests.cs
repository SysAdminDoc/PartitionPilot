using System.Globalization;
using Xunit;

namespace PartitionPilot.Tests;

public class RescueMapTests
{
    private const long OneMb = 1024 * 1024;
    private const long EightMb = 8 * OneMb;

    // Three bad regions: two before the point where the first run is stopped, one after it.
    private static readonly (long Offset, long Length)[] BadRegions =
    [
        (OneMb + 512, 1024),
        (3 * OneMb + 4096, 512),
        (6 * OneMb + 1536, 2048)
    ];

    [Fact]
    public void StoppedRescue_SavesAWholeMap_AndTheNextRunReadsOnlyWhatIsLeft()
    {
        var source = MemoryDisk.Patterned(EightMb);
        foreach (var (offset, length) in BadRegions)
            source.MakeUnreadable(offset, length);
        var destination = MemoryDisk.Filled(EightMb, 0xEE);
        var dir = Path.Combine(Path.GetTempPath(), "pp-rescue-map-" + Guid.NewGuid().ToString("N"));
        var options = new RescueMapOptions(Path.Combine(dir, "disk.map"), "Source, serial S1, 8388608 bytes", "Dest, serial D1, 8388608 bytes");

        try
        {
            // First run: stopped once the copy reaches half way.
            using (var stop = new CancellationTokenSource())
            {
                source.BeforeRead = offset =>
                {
                    if (offset >= EightMb / 2)
                        stop.Cancel();
                };
                Assert.ThrowsAny<OperationCanceledException>(() => SectorCloneService.CloneDevices(
                    source, destination, EightMb, new NullLog(), null, stop.Token, rescue: true, verify: false, map: options));
            }

            var first = ParseDdrescueMap(File.ReadAllLines(options.Path));
            Assert.Equal(EightMb, first.Sum(block => block.Size));
            Assert.Contains(first, block => block.Status == '+');
            Assert.Contains(first, block => block.Status == '*');
            Assert.Contains(first, block => block.Status == '?');
            var finishedBefore = first.Where(block => block.Status == '+').ToList();

            // Second run with the same map.
            source.BeforeRead = null;
            source.ReadLog = [];
            var result = SectorCloneService.CloneDevices(
                source, destination, EightMb, new NullLog(), null, CancellationToken.None, rescue: true, verify: false, map: options);

            // The disk ID check after the copy reads the first two sectors; every other read is the copy's.
            var copyReads = source.ReadLog.Where(read => !(read.Offset == 0 && read.Length == 2 * 512)).ToList();
            Assert.NotEmpty(copyReads);
            foreach (var (offset, length) in copyReads)
                Assert.DoesNotContain(finishedBefore, block => offset < block.Pos + block.Size && offset + length > block.Pos);
            foreach (var block in first.Where(block => block.Status is '?' or '*'))
                Assert.Contains(copyReads, read => read.Offset >= block.Pos && read.Offset < block.Pos + block.Size);
            // A block the first run set aside is reread one sector at a time.
            var setAside = first.First(block => block.Status == '*');
            Assert.All(copyReads.Where(read => read.Offset >= setAside.Pos && read.Offset < setAside.Pos + setAside.Size),
                read => Assert.Equal(512, read.Length));

            var final = ParseDdrescueMap(File.ReadAllLines(options.Path));
            Assert.Equal(EightMb, final.Sum(block => block.Size));
            Assert.Equal(BadRegions, final.Where(block => block.Status == '-').Select(block => (block.Pos, block.Size)).ToArray());
            Assert.All(final.Where(block => block.Status != '-'), block => Assert.Equal('+', block.Status));
            Assert.Equal(BadRegions, result.SkippedRanges.Select(range => (range.Offset, range.Length)).ToArray());

            for (long at = 0; at < EightMb; at += 512)
            {
                var sector = destination.Data.AsSpan((int)at, 512);
                if (BadRegions.Any(bad => at >= bad.Offset && at < bad.Offset + bad.Length))
                    Assert.True(sector.IndexOfAnyExcept((byte)0) < 0, $"sector at {at} should be zeros");
                else
                    Assert.True(sector.SequenceEqual(source.Data.AsSpan((int)at, 512)), $"sector at {at} differs from the source");
            }
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MapWrittenByGnuDdrescue_IsRead_AndAMapForOtherDisksIsRefused()
    {
        const string gnu = """
            # Mapfile. Created by GNU ddrescue version 1.27
            # Command line: ddrescue -d /dev/sdb sdb.img sdb.map
            # Start time:   2026-01-01 10:00:00
            # Current time: 2026-01-01 10:05:00
            # Copying non-tried blocks... Pass 1 (forwards)
            # current_pos  current_status  current_pass
            0x00100000     ?               1
            #      pos        size  status
            0x00000000  0x00100000  +
            0x00100000  0x00000200  -
            0x00100200  0x006FFE00  ?
            """;
        var map = RescueMap.Parse(new StringReader(gnu));
        Assert.Equal(EightMb, map.Size);
        Assert.Equal(OneMb, map.BytesWith(RescueMap.Finished));
        Assert.Equal(512, map.BytesWith(RescueMap.BadSector));
        Assert.Null(map.SourceIdentity);

        var dir = Path.Combine(Path.GetTempPath(), "pp-rescue-map-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "sdb.map");
            File.WriteAllText(path, gnu);
            // A map with no disk names is accepted for any disks of its size.
            var opened = SectorCloneService.OpenRescueMap(new RescueMapOptions(path, "A", "B"), EightMb, 512);
            Assert.Equal("A", opened.SourceIdentity);
            Assert.Throws<InvalidOperationException>(() =>
                SectorCloneService.OpenRescueMap(new RescueMapOptions(path, "A", "B"), EightMb * 2, 512));

            opened.Save(path);
            Assert.Throws<InvalidOperationException>(() =>
                SectorCloneService.OpenRescueMap(new RescueMapOptions(path, "A", "Other disk"), EightMb, 512));
            Assert.Throws<FormatException>(() => RescueMap.Parse(new StringReader("0x0 ?\n0x0 0x200 +\n0x400 0x200 +\n")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A small reader of ddrescue's mapfile format, separate from the app's, for checking what it wrote.</summary>
    private static List<(long Pos, long Size, char Status)> ParseDdrescueMap(IEnumerable<string> lines)
    {
        var blocks = new List<(long Pos, long Size, char Status)>();
        var statusLineSeen = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!statusLineSeen)
            {
                statusLineSeen = true;
                continue;
            }
            Assert.Equal(3, fields.Length);
            var pos = long.Parse(fields[0][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            var size = long.Parse(fields[1][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Assert.Equal(blocks.Count == 0 ? 0 : blocks[^1].Pos + blocks[^1].Size, pos);
            blocks.Add((pos, size, Assert.Single(fields[2])));
        }
        return blocks;
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message)
        {
        }
    }
}
