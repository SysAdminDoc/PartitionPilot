using System.Text;

namespace PartitionPilot;

/// <summary>One GPT partition entry.</summary>
public sealed record GptPartitionEntry(Guid Type, Guid Unique, long FirstLba, long LastLba, ulong Attributes, string Name)
{
    public long SectorCount => LastLba - FirstLba + 1;
}

/// <summary>A disk's GPT: the disk GUID and the used entries, in entry order.</summary>
public sealed record GptDiskLayout(Guid DiskGuid, IReadOnlyList<GptPartitionEntry> Entries);

/// <summary>
/// Reads a GPT and writes a whole new one (protective MBR, primary header and entry array, backup entry
/// array and header). Writing keeps the entries' GUIDs, so a layout copied from another disk still matches
/// what its boot configuration names.
/// </summary>
public static class GptLayout
{
    private const int EntryCount = 128;
    private const int EntrySize = 128;
    private const int HeaderSize = 92;

    /// <summary>The primary GPT, or null when it's missing or fails a CRC.</summary>
    public static GptDiskLayout? Read(IRawDisk disk)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var sectorSize = disk.SectorSize;
        var header = ReadSectors(disk, 1, 1);
        if (!header.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
            return null;

        var headerSize = BitConverter.ToInt32(header, 0x0C);
        if (headerSize < HeaderSize || headerSize > sectorSize || HeaderCrc(header, headerSize) != BitConverter.ToUInt32(header, 0x10))
            return null;

        var count = BitConverter.ToInt32(header, 0x50);
        var size = BitConverter.ToInt32(header, 0x54);
        if (count is <= 0 or > 4096 || size is < 128 or > 4096)
            return null;

        var entryBytes = count * size;
        var entries = ReadSectors(disk, BitConverter.ToInt64(header, 0x48), (entryBytes + sectorSize - 1) / sectorSize);
        if (GptRepairService.Crc32(entries.AsSpan(0, entryBytes)) != BitConverter.ToUInt32(header, 0x58))
            return null;

        var list = new List<GptPartitionEntry>();
        for (var index = 0; index < count; index++)
        {
            var entry = entries.AsSpan(index * size, size);
            var type = new Guid(entry[..16]);
            if (type == Guid.Empty)
                continue;
            var name = Encoding.Unicode.GetString(entry.Slice(0x38, 72)).TrimEnd('\0');
            list.Add(new GptPartitionEntry(type, new Guid(entry.Slice(0x10, 16)),
                BitConverter.ToInt64(entry[0x20..]), BitConverter.ToInt64(entry[0x28..]),
                BitConverter.ToUInt64(entry[0x30..]), name));
        }

        return new GptDiskLayout(new Guid(header.AsSpan(0x38, 16)), list);
    }

    /// <summary>Writes <paramref name="layout"/> as the disk's whole GPT, backup first.</summary>
    public static void Write(IRawDisk disk, GptDiskLayout layout)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(layout);
        var sectorSize = disk.SectorSize;
        var diskSectors = disk.Length / sectorSize;
        var entrySectors = (long)EntryCount * EntrySize / sectorSize;
        var lastLba = diskSectors - 1;
        var backupEntryLba = lastLba - entrySectors;
        var firstUsable = 2 + entrySectors;
        var lastUsable = backupEntryLba - 1;
        if (layout.Entries.Count > EntryCount)
            throw new ArgumentException("A GPT holds 128 entries.", nameof(layout));
        foreach (var entry in layout.Entries)
        {
            if (entry.FirstLba < firstUsable || entry.LastLba > lastUsable || entry.LastLba < entry.FirstLba)
                throw new ArgumentException($"Entry {entry.Name} at {entry.FirstLba}-{entry.LastLba} is outside sectors {firstUsable}-{lastUsable}.", nameof(layout));
        }

        var entries = new byte[entrySectors * sectorSize];
        for (var index = 0; index < layout.Entries.Count; index++)
        {
            var entry = layout.Entries[index];
            var slot = entries.AsSpan(index * EntrySize, EntrySize);
            entry.Type.TryWriteBytes(slot[..16]);
            entry.Unique.TryWriteBytes(slot.Slice(0x10, 16));
            BitConverter.TryWriteBytes(slot[0x20..], entry.FirstLba);
            BitConverter.TryWriteBytes(slot[0x28..], entry.LastLba);
            BitConverter.TryWriteBytes(slot[0x30..], entry.Attributes);
            var name = Encoding.Unicode.GetBytes(entry.Name);
            name.AsSpan(0, Math.Min(name.Length, 72)).CopyTo(slot.Slice(0x38, 72));
        }
        var entriesCrc = GptRepairService.Crc32(entries.AsSpan(0, EntryCount * EntrySize));

        byte[] Header(long myLba, long alternateLba, long entryLba)
        {
            var header = new byte[sectorSize];
            "EFI PART"u8.CopyTo(header);
            BitConverter.TryWriteBytes(header.AsSpan(0x08), 0x00010000u);
            BitConverter.TryWriteBytes(header.AsSpan(0x0C), (uint)HeaderSize);
            BitConverter.TryWriteBytes(header.AsSpan(0x18), myLba);
            BitConverter.TryWriteBytes(header.AsSpan(0x20), alternateLba);
            BitConverter.TryWriteBytes(header.AsSpan(0x28), firstUsable);
            BitConverter.TryWriteBytes(header.AsSpan(0x30), lastUsable);
            layout.DiskGuid.TryWriteBytes(header.AsSpan(0x38, 16));
            BitConverter.TryWriteBytes(header.AsSpan(0x48), entryLba);
            BitConverter.TryWriteBytes(header.AsSpan(0x50), (uint)EntryCount);
            BitConverter.TryWriteBytes(header.AsSpan(0x54), (uint)EntrySize);
            BitConverter.TryWriteBytes(header.AsSpan(0x58), entriesCrc);
            BitConverter.TryWriteBytes(header.AsSpan(0x10), HeaderCrc(header, HeaderSize));
            return header;
        }

        var mbr = new byte[sectorSize];
        mbr[0x1BE + 2] = 0x02;
        mbr[0x1BE + 4] = 0xEE;
        mbr[0x1BE + 5] = 0xFF;
        mbr[0x1BE + 6] = 0xFF;
        mbr[0x1BE + 7] = 0xFF;
        BitConverter.TryWriteBytes(mbr.AsSpan(0x1BE + 8), 1u);
        BitConverter.TryWriteBytes(mbr.AsSpan(0x1BE + 12), (uint)Math.Min(diskSectors - 1, uint.MaxValue));
        mbr[510] = 0x55;
        mbr[511] = 0xAA;

        WriteSectors(disk, backupEntryLba, entries);
        WriteSectors(disk, lastLba, Header(lastLba, 1, backupEntryLba));
        WriteSectors(disk, 2, entries);
        WriteSectors(disk, 1, Header(1, lastLba, 2));
        WriteSectors(disk, 0, mbr);
    }

    private static uint HeaderCrc(byte[] header, int headerSize)
    {
        var scratch = header.AsSpan(0, headerSize).ToArray();
        scratch.AsSpan(0x10, 4).Clear();
        return GptRepairService.Crc32(scratch);
    }

    private static byte[] ReadSectors(IRawDisk disk, long lba, long count)
    {
        var buffer = new AlignedBuffer(checked((int)(count * disk.SectorSize)));
        disk.ReadAt(lba * disk.SectorSize, buffer.Span);
        return buffer.Span.ToArray();
    }

    private static void WriteSectors(IRawDisk disk, long lba, byte[] data)
    {
        var buffer = new AlignedBuffer(data.Length);
        data.CopyTo(buffer.Span);
        disk.WriteAt(lba * disk.SectorSize, buffer.Span);
    }
}
