using System.IO;
using System.Text;
using System.Text.Json;

namespace PartitionPilot.Tests;

public class PartitionMoveServiceTests
{
    private const int SectorSize = 512;
    private const int EntryCount = 128;
    private const int EntrySize = 128;
    private const int EntrySectors = EntryCount * EntrySize / SectorSize;

    private const long GptDiskSectors = 131072;   // 64 MB
    private const long VolumeStart = 2048;        // 1 MB
    private const long VolumeSectors = 32768;     // 16 MB
    private const long OtherStart = 81920;        // 40 MB
    private const long OtherSectors = 16384;

    [Fact]
    public void Gpt_MovesTheDataBothWaysAndKeepsBothTablesValid()
    {
        var disk = GptDisk();
        var original = (byte[])disk.Data.Clone();

        // Toward the end, overlapping its own old range: copied back to front in 1 MB chunks.
        var right = PartitionMoveService.Plan(disk, VolumeStart, 4096);
        Assert.True(right.Overlaps);
        Assert.Equal("NTFS", right.FileSystem);
        Assert.Equal(2048, right.ChunkSectors);
        PartitionMoveService.Run(disk, right, _ => { });

        Assert.Equal(PartitionMovePhase.Done, right.Phase);
        var moved = Slice(disk.Data, 4096, VolumeSectors);
        var expected = Slice(original, VolumeStart, VolumeSectors);
        // The boot sector and NTFS's backup copy at the volume's last sector now record the new start.
        BitConverter.TryWriteBytes(expected.AsSpan(0x1C), 4096u);
        BitConverter.TryWriteBytes(expected.AsSpan((int)((VolumeSectors - 1) * SectorSize) + 0x1C), 4096u);
        Assert.Equal(expected, moved);
        AssertGptDescribes(disk, 4096);

        // And back toward the start, copied front to back: the table and the volume match the original.
        var left = PartitionMoveService.Plan(disk, 4096, VolumeStart);
        PartitionMoveService.Run(disk, left, _ => { });

        var after = disk.Data;
        Assert.Equal(Slice(original, VolumeStart, VolumeSectors), Slice(after, VolumeStart, VolumeSectors));
        Assert.Equal(Slice(original, 0, 34), Slice(after, 0, 34));
        Assert.Equal(Slice(original, GptDiskSectors - 33, 33), Slice(after, GptDiskSectors - 33, 33));
    }

    [Fact]
    public void Mbr_ResumesFromTheJournalAfterACrashPartWayThroughAChunk()
    {
        const long diskSectors = 65536;
        const long start = 4096;
        const long count = 16384;
        var inner = MbrFat32Disk(diskSectors, start, count);
        var original = (byte[])inner.Data.Clone();

        var journal = PartitionMoveService.Plan(inner, start, 2048);
        Assert.Equal("MBR", journal.Table);
        Assert.Equal("FAT32", journal.FileSystem);
        Assert.Equal(8, journal.ChunkCount);

        // The fourth chunk's write lands half way and the power goes. What survives is the last journal saved.
        string? saved = null;
        var crashing = new CrashingDisk(inner, crashOnWrite: 4);
        Assert.Throws<IOException>(() =>
            PartitionMoveService.Run(crashing, journal, j => saved = JsonSerializer.Serialize(j)));

        var resumed = JsonSerializer.Deserialize<PartitionMoveJournal>(saved!)!;
        Assert.Equal(3, resumed.ChunksDone);
        Assert.Equal(PartitionMovePhase.Copying, resumed.Phase);
        PartitionMoveService.Run(inner, resumed, _ => { });

        var after = inner.Data;
        var expected = Slice(original, start, count);
        BitConverter.TryWriteBytes(expected.AsSpan(0x1C), 2048u);
        BitConverter.TryWriteBytes(expected.AsSpan(6 * SectorSize + 0x1C), 2048u);
        Assert.Equal(expected, Slice(after, 2048, count));
        Assert.Equal(2048u, BitConverter.ToUInt32(after, 0x1BE + 8));
        Assert.Equal((uint)count, BitConverter.ToUInt32(after, 0x1BE + 12));
    }

    [Fact]
    public void JournalStore_KeepsTheCopyBeforeASaveThePowerCut()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pp-move-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var store = new PartitionMoveJournalStore(folder, 3);
            var journal = new PartitionMoveJournal { OldStartLba = 2048, NewStartLba = 4096, SectorCount = 10, ChunkSectors = 2 };
            for (var done = 0; done <= 2; done++)
            {
                journal.ChunksDone = done;
                store.Save(journal);
            }
            Assert.Equal(2, store.Load()!.ChunksDone);

            // The fourth save goes to the file holding the second, and the power goes half way through it.
            File.WriteAllText(Path.Combine(folder, "disk3.a.json"), "{\"Version\":1,\"Table\":\"GP");
            Assert.Equal(2, store.Load()!.ChunksDone);

            store.Delete();
            Assert.False(store.Exists);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("overlaps the other partition")]
    [InlineData("not on a 1 MB boundary")]
    [InlineData("past the usable area")]
    [InlineData("same start")]
    [InlineData("no partition there")]
    [InlineData("exFAT")]
    public void Refusals_WriteNothing(string reason)
    {
        var disk = GptDisk();
        if (reason == "exFAT")
        {
            "EXFAT   "u8.CopyTo(disk.Data.AsSpan((int)(VolumeStart * SectorSize) + 3));
        }
        var before = (byte[])disk.Data.Clone();

        var (current, target) = reason switch
        {
            "overlaps the other partition" => (VolumeStart, OtherStart - VolumeSectors / 2),
            "not on a 1 MB boundary" => (VolumeStart, 4097L),
            "past the usable area" => (VolumeStart, GptDiskSectors - 2048),
            "same start" => (VolumeStart, VolumeStart),
            "no partition there" => (3000L, 4096L),
            _ => (VolumeStart, 4096L)
        };

        Assert.Throws<InvalidOperationException>(() =>
            PartitionMoveService.Plan(disk, current, target));
        Assert.Equal(before, disk.Data);
    }

    private static void AssertGptDescribes(MemoryDisk disk, long start)
    {
        var image = disk.Data;
        foreach (var headerLba in new[] { 1L, GptDiskSectors - 1 })
        {
            var header = Slice(image, headerLba, 1);
            var stored = BitConverter.ToUInt32(header, 0x10);
            BitConverter.TryWriteBytes(header.AsSpan(0x10), 0u);
            Assert.Equal(stored, GptRepairService.Crc32(header.AsSpan(0, 92)));

            var entries = Slice(image, BitConverter.ToInt64(header, 0x48), EntrySectors);
            Assert.Equal(BitConverter.ToUInt32(header, 0x58), GptRepairService.Crc32(entries));
            Assert.Equal(start, BitConverter.ToInt64(entries, 0x20));
            Assert.Equal(start + VolumeSectors - 1, BitConverter.ToInt64(entries, 0x28));
            Assert.Equal(OtherStart, BitConverter.ToInt64(entries, EntrySize + 0x20));
        }
    }

    private static MemoryDisk GptDisk()
    {
        var image = new byte[GptDiskSectors * SectorSize];
        new Random(7).NextBytes(image.AsSpan((int)(VolumeStart * SectorSize), (int)(VolumeSectors * SectorSize)));

        // Protective MBR.
        image[0x1BE + 4] = 0xEE;
        BitConverter.TryWriteBytes(image.AsSpan(0x1BE + 8), 1u);
        BitConverter.TryWriteBytes(image.AsSpan(0x1BE + 12), (uint)(GptDiskSectors - 1));
        image[510] = 0x55;
        image[511] = 0xAA;

        var entries = new byte[EntryCount * EntrySize];
        var basicData = new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7").ToByteArray();
        WriteEntry(entries, 0, basicData, new Guid("11111111-2222-3333-4444-555555555555"), VolumeStart, VolumeSectors);
        WriteEntry(entries, 1, basicData, new Guid("66666666-7777-8888-9999-AAAAAAAAAAAA"), OtherStart, OtherSectors);
        var entriesCrc = GptRepairService.Crc32(entries);

        var lastLba = GptDiskSectors - 1;
        var backupEntryLba = lastLba - EntrySectors;
        Put(image, 2, entries);
        Put(image, backupEntryLba, entries);
        Put(image, 1, Header(1, lastLba, 2, backupEntryLba - 1, entriesCrc));
        Put(image, lastLba, Header(lastLba, 1, backupEntryLba, backupEntryLba - 1, entriesCrc));

        // An NTFS boot sector with its backup at the volume's last sector.
        var boot = BootSector("NTFS", VolumeStart);
        BitConverter.TryWriteBytes(boot.AsSpan(0x28), VolumeSectors - 1);
        Put(image, VolumeStart, boot);
        Put(image, VolumeStart + VolumeSectors - 1, boot);
        return new MemoryDisk { Data = image };
    }

    private static MemoryDisk MbrFat32Disk(long diskSectors, long start, long count)
    {
        var image = new byte[diskSectors * SectorSize];
        new Random(11).NextBytes(image.AsSpan((int)(start * SectorSize), (int)(count * SectorSize)));
        image[0x1BE + 4] = 0x0C;
        BitConverter.TryWriteBytes(image.AsSpan(0x1BE + 8), (uint)start);
        BitConverter.TryWriteBytes(image.AsSpan(0x1BE + 12), (uint)count);
        image[510] = 0x55;
        image[511] = 0xAA;

        var boot = BootSector("FAT32", start);
        BitConverter.TryWriteBytes(boot.AsSpan(0x32), (ushort)6);
        Put(image, start, boot);
        Put(image, start + 6, boot);
        return new MemoryDisk { Data = image };
    }

    private static byte[] BootSector(string fileSystem, long hiddenSectors)
    {
        var boot = new byte[SectorSize];
        boot[0] = 0xEB;
        boot[1] = 0x52;
        boot[2] = 0x90;
        if (fileSystem == "NTFS")
            Encoding.ASCII.GetBytes("NTFS    ").CopyTo(boot, 3);
        else
            Encoding.ASCII.GetBytes("FAT32   ").CopyTo(boot, 0x52);
        BitConverter.TryWriteBytes(boot.AsSpan(0x0B), (ushort)SectorSize);
        BitConverter.TryWriteBytes(boot.AsSpan(0x1C), (uint)hiddenSectors);
        boot[510] = 0x55;
        boot[511] = 0xAA;
        return boot;
    }

    private static void WriteEntry(byte[] entries, int index, byte[] type, Guid unique, long start, long count)
    {
        var offset = index * EntrySize;
        type.CopyTo(entries, offset);
        unique.ToByteArray().CopyTo(entries, offset + 0x10);
        BitConverter.TryWriteBytes(entries.AsSpan(offset + 0x20), start);
        BitConverter.TryWriteBytes(entries.AsSpan(offset + 0x28), start + count - 1);
    }

    private static byte[] Header(long myLba, long alternateLba, long entryLba, long lastUsableLba, uint entriesCrc)
    {
        var header = new byte[SectorSize];
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(header, 0);
        BitConverter.TryWriteBytes(header.AsSpan(0x08), 0x00010000u);
        BitConverter.TryWriteBytes(header.AsSpan(0x0C), 92u);
        BitConverter.TryWriteBytes(header.AsSpan(0x18), myLba);
        BitConverter.TryWriteBytes(header.AsSpan(0x20), alternateLba);
        BitConverter.TryWriteBytes(header.AsSpan(0x28), 34L);
        BitConverter.TryWriteBytes(header.AsSpan(0x30), lastUsableLba);
        BitConverter.TryWriteBytes(header.AsSpan(0x48), entryLba);
        BitConverter.TryWriteBytes(header.AsSpan(0x50), (uint)EntryCount);
        BitConverter.TryWriteBytes(header.AsSpan(0x54), (uint)EntrySize);
        BitConverter.TryWriteBytes(header.AsSpan(0x58), entriesCrc);
        BitConverter.TryWriteBytes(header.AsSpan(0x10), GptRepairService.Crc32(header.AsSpan(0, 92)));
        return header;
    }

    private static void Put(byte[] image, long lba, byte[] data) => data.CopyTo(image, lba * SectorSize);

    private static byte[] Slice(byte[] image, long lba, long sectors) =>
        image.AsSpan((int)(lba * SectorSize), (int)(sectors * SectorSize)).ToArray();

    /// <summary>A disk that loses power during one write: half of that write lands, then every call fails.</summary>
    private sealed class CrashingDisk(MemoryDisk inner, int crashOnWrite) : IRawDisk
    {
        private int _writes;

        public long Length => inner.Length;
        public int SectorSize => inner.SectorSize;
        public void ReadAt(long offset, Span<byte> buffer) => inner.ReadAt(offset, buffer);
        public void Dispose() { }

        public void WriteAt(long offset, ReadOnlySpan<byte> data)
        {
            if (++_writes == crashOnWrite)
            {
                inner.WriteAt(offset, data[..(data.Length / 2 / SectorSize * SectorSize)]);
                throw new IOException("Simulated power loss.");
            }

            inner.WriteAt(offset, data);
        }
    }
}
