using System.Buffers.Binary;
using System.Text;

namespace PartitionPilot.Tests;

public class LostPartitionTests
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;

    [Fact]
    public void RootFolderReader_ListsAFat32RootFolderAcrossItsClusterChain()
    {
        // 512-byte sectors, one sector per cluster, 32 reserved sectors, two one-sector FATs: cluster 2 is
        // sector 34. The root folder starts in cluster 2 and goes on in cluster 3.
        const int volume = 8192;
        var image = new byte[volume + 200 * 512];
        var boot = image.AsSpan(volume);
        Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(boot[3..]);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[11..], 512);
        boot[13] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(boot[14..], 32);
        boot[16] = 2;
        BinaryPrimitives.WriteUInt32LittleEndian(boot[32..], 190);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[36..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(boot[44..], 2);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(boot[82..]);

        var fat = image.AsSpan(volume + 32 * 512);
        BinaryPrimitives.WriteUInt32LittleEndian(fat[8..], 3);
        BinaryPrimitives.WriteUInt32LittleEndian(fat[12..], 0x0FFFFFFF);

        var root = volume + 34 * 512;
        var at = root;
        WriteShortEntry(image, ref at, "TESTVOL    ", 0x08, 0, 0);
        WriteLongNameEntry(image, ref at, "Family Photos", "FAMILY~1   ");
        WriteShortEntry(image, ref at, "FAMILY~1   ", 0x10, 0, 0);
        WriteShortEntry(image, ref at, "README  TXT", 0x20, 1234, 0x18);
        while (at < root + 512)
        {
            // Deleted entries (first byte 0xE5) fill the rest of the first cluster.
            WriteShortEntry(image, ref at, "OLD     TXT", 0x20, 9, 0);
            image[at - 32] = 0xE5;
        }
        WriteShortEntry(image, ref at, "TAXES   PDF", 0x20, 5000, 0);

        var listing = RootFolderReader.List(PartitionRecoveryScanner.ImageReader(image), volume, "FAT32", 100);

        Assert.Equal(
            [("Family Photos", true, 0L), ("readme.txt", false, 1234L), ("TAXES.PDF", false, 5000L)],
            listing.Entries.Select(e => (e.Name, e.IsFolder, e.Size)));
        Assert.False(listing.Truncated);
    }

    [Fact]
    public void RootFolderReader_ListsAnNtfsRootFolderFromItsIndexRootAndInUseIndexBlocks()
    {
        // 4 KB clusters, $MFT at cluster 4 with 1 KB records, 4 KB index blocks at clusters 16 and 17.
        const int volume = 8192;
        var image = new byte[volume + 18 * 4096];
        var boot = image.AsSpan(volume);
        Encoding.ASCII.GetBytes("NTFS    ").CopyTo(boot[3..]);
        BinaryPrimitives.WriteUInt16LittleEndian(boot[0x0B..], 512);
        boot[0x0D] = 8;
        BinaryPrimitives.WriteInt64LittleEndian(boot[0x28..], 18 * 8 - 1);
        BinaryPrimitives.WriteInt64LittleEndian(boot[0x30..], 4);
        boot[0x40] = 0xF6;   // 2^10 = 1 KB file records
        boot[0x44] = 1;      // one cluster per index block

        // $MFT record 5, the root folder: $INDEX_ROOT, $INDEX_ALLOCATION over clusters 16-17, $BITMAP with only
        // the first block in use.
        var record = volume + 4 * 4096 + 5 * 1024;
        var r = image.AsSpan(record, 1024);
        Encoding.ASCII.GetBytes("FILE").CopyTo(r);
        BinaryPrimitives.WriteUInt16LittleEndian(r[0x14..], 0x38);
        var attribute = 0x38;

        var rootEntries = Concat(
            IndexEntry(64, "Documents", folder: true, 0, nameSpace: 1),
            IndexEntry(65, "notes.txt", folder: false, 777, nameSpace: 1),
            IndexEntry(65, "NOTES~1.TXT", folder: false, 777, nameSpace: 2),
            IndexEntry(0, "$MFT", folder: false, 16384, nameSpace: 3),
            LastIndexEntry());
        var indexRoot = new byte[32 + rootEntries.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(indexRoot, 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(indexRoot.AsSpan(8), 4096);
        indexRoot[12] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(indexRoot.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt32LittleEndian(indexRoot.AsSpan(20), (uint)(16 + rootEntries.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(indexRoot.AsSpan(24), (uint)(16 + rootEntries.Length));
        indexRoot[28] = 1;
        rootEntries.CopyTo(indexRoot, 32);
        attribute += WriteResident(r, attribute, 0x90, indexRoot);

        var allocationLength = 0x50;
        BinaryPrimitives.WriteUInt32LittleEndian(r[attribute..], 0xA0);
        BinaryPrimitives.WriteUInt32LittleEndian(r[(attribute + 4)..], (uint)allocationLength);
        r[attribute + 8] = 1;
        r[attribute + 9] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(r[(attribute + 10)..], 0x40);
        BinaryPrimitives.WriteInt64LittleEndian(r[(attribute + 24)..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(r[(attribute + 32)..], 0x48);
        Encoding.Unicode.GetBytes("$I30").CopyTo(r[(attribute + 0x40)..]);
        r[attribute + 0x48] = 0x11;   // one length byte, one offset byte
        r[attribute + 0x49] = 2;      // two clusters
        r[attribute + 0x4A] = 16;     // starting at cluster 16
        attribute += allocationLength;

        attribute += WriteResident(r, attribute, 0xB0, [0x01, 0, 0, 0, 0, 0, 0, 0]);
        BinaryPrimitives.WriteUInt32LittleEndian(r[attribute..], 0xFFFFFFFF);
        ProtectWithFixups(image, record, 1024, 0x30);

        WriteIndexBlock(image, volume + 16 * 4096,
            IndexEntry(70, "Pictures", folder: true, 0, nameSpace: 3),
            IndexEntry(71, "zz.txt", folder: false, 42, nameSpace: 1));
        // A block the bitmap says is free still holds the name of a file deleted long ago.
        WriteIndexBlock(image, volume + 17 * 4096,
            IndexEntry(72, "deleted.txt", folder: false, 10, nameSpace: 1));

        var listing = RootFolderReader.List(PartitionRecoveryScanner.ImageReader(image), volume, "NTFS", 100);

        Assert.Equal(
            [("Documents", true, 0L), ("Pictures", true, 0L), ("notes.txt", false, 777L), ("zz.txt", false, 42L)],
            listing.Entries.Select(e => (e.Name, e.IsFolder, e.Size)));
    }

    [Fact]
    public void LostPartitionRestore_RefusesAnOverlapAndCreatesTheExactEntryWithoutAFormat()
    {
        var disk = new DiskInfo { Number = 3, PartitionStyle = "GPT", Size = 100 * GiB, LogicalSectorSize = 512 };
        List<PartitionInfo> partitions = [new() { DiskNumber = 3, PartitionNumber = 1, Offset = MiB, Size = 10 * GiB }];

        var overlapping = new CandidatePartition { Offset = 5 * GiB, EstimatedSize = 10 * GiB, FileSystem = "NTFS" };
        Assert.Equal(
            CoreStrings.Format("LostRestoreOverlaps", 1, SizeUtil.Format(MiB), SizeUtil.Format(10 * GiB)),
            LostPartitionRestore.Check(overlapping, disk, partitions));

        var lost = new CandidatePartition { Offset = 20 * GiB + MiB, EstimatedSize = 30 * GiB - 4096, FileSystem = "NTFS" };
        Assert.Null(LostPartitionRestore.Check(lost, disk, partitions));

        var command = LostPartitionRestore.BuildCreateCommand(3, lost, isGpt: true);
        Assert.Contains($"New-Partition -DiskNumber 3 -Offset {lost.Offset} -Size {lost.EstimatedSize} -GptType '{LostPartitionRestore.BasicDataType}'", command);
        Assert.DoesNotContain("Format", command, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((4, lost.Offset, lost.EstimatedSize), LostPartitionRestore.ParseCreated($"4|{lost.Offset}|{lost.EstimatedSize}\r\n"));
        Assert.Contains("-MbrType FAT32", LostPartitionRestore.BuildCreateCommand(3, new CandidatePartition
        {
            Offset = MiB, EstimatedSize = GiB, FileSystem = "FAT32"
        }, isGpt: false));
    }

    private static void WriteShortEntry(byte[] image, ref int at, string name83, byte attributes, uint size, byte caseFlags)
    {
        Encoding.Latin1.GetBytes(name83).CopyTo(image, at);
        image[at + 11] = attributes;
        image[at + 12] = caseFlags;
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(at + 28), size);
        at += 32;
    }

    private static void WriteLongNameEntry(byte[] image, ref int at, string name, string shortName)
    {
        Assert.Equal(13, name.Length);
        byte sum = 0;
        foreach (var b in Encoding.ASCII.GetBytes(shortName))
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + b);
        image[at] = 0x41;
        image[at + 11] = 0x0F;
        image[at + 13] = sum;
        var chars = name.ToCharArray();
        var slots = new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
        for (var i = 0; i < 13; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(at + slots[i]), chars[i]);
        at += 32;
    }

    private static byte[] IndexEntry(ulong recordNumber, string name, bool folder, long size, byte nameSpace)
    {
        var keyLength = 0x42 + name.Length * 2;
        var entry = new byte[(16 + keyLength + 7) / 8 * 8];
        BinaryPrimitives.WriteUInt64LittleEndian(entry, recordNumber | (1UL << 48));
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(8), (ushort)entry.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(10), (ushort)keyLength);
        var key = entry.AsSpan(16);
        BinaryPrimitives.WriteUInt64LittleEndian(key, 5);
        BinaryPrimitives.WriteInt64LittleEndian(key[0x30..], size);
        BinaryPrimitives.WriteUInt32LittleEndian(key[0x38..], folder ? 0x10000000u : 0x20u);
        key[0x40] = (byte)name.Length;
        key[0x41] = nameSpace;
        Encoding.Unicode.GetBytes(name).CopyTo(key[0x42..]);
        return entry;
    }

    private static byte[] LastIndexEntry()
    {
        var entry = new byte[16];
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(8), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(12), 2);
        return entry;
    }

    private static void WriteIndexBlock(byte[] image, int at, params byte[][] entries)
    {
        var all = Concat([.. entries, LastIndexEntry()]);
        Encoding.ASCII.GetBytes("INDX").CopyTo(image, at);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(at + 0x18), 0x28);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(at + 0x1C), (uint)(0x28 + all.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(at + 0x20), 4096 - 0x18);
        all.CopyTo(image, at + 0x40);
        ProtectWithFixups(image, at, 4096, 0x28);
    }

    private static int WriteResident(Span<byte> record, int at, uint type, byte[] value)
    {
        const int valueOffset = 0x20;   // header 0x18, then the name "$I30"
        var length = (valueOffset + value.Length + 7) / 8 * 8;
        BinaryPrimitives.WriteUInt32LittleEndian(record[at..], type);
        BinaryPrimitives.WriteUInt32LittleEndian(record[(at + 4)..], (uint)length);
        record[at + 9] = 4;
        BinaryPrimitives.WriteUInt16LittleEndian(record[(at + 10)..], 0x18);
        BinaryPrimitives.WriteUInt32LittleEndian(record[(at + 16)..], (uint)value.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(record[(at + 20)..], valueOffset);
        Encoding.Unicode.GetBytes("$I30").CopyTo(record[(at + 0x18)..]);
        value.CopyTo(record[(at + valueOffset)..]);
        return length;
    }

    /// <summary>Swaps the last two bytes of each 512-byte stride for a check number, as NTFS writes records.</summary>
    private static void ProtectWithFixups(byte[] image, int at, int length, int usaOffset)
    {
        var count = length / 512 + 1;
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(at + 4), (ushort)usaOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(at + 6), (ushort)count);
        BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(at + usaOffset), 1);
        for (var i = 1; i < count; i++)
        {
            var tail = at + i * 512 - 2;
            image[at + usaOffset + i * 2] = image[tail];
            image[at + usaOffset + i * 2 + 1] = image[tail + 1];
            BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(tail), 1);
        }
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(part => part).ToArray();
}
