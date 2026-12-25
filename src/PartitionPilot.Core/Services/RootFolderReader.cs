using System.IO;
using System.Text;

namespace PartitionPilot;

public sealed record RootFolderEntry(string Name, bool IsFolder, long Size)
{
    public string SizeText => IsFolder ? "" : SizeUtil.Format(Size);
}

/// <param name="Truncated">More names were found than the listing holds.</param>
public sealed record RootFolderListing(IReadOnlyList<RootFolderEntry> Entries, bool Truncated);

/// <summary>
/// Lists the names in the root folder of a lost NTFS, FAT or exFAT volume straight from the disk, without mounting
/// it and without writing anything, so a find can be recognized before its partition entry is written back.
/// </summary>
public static class RootFolderReader
{
    public const int DefaultLimit = 500;

    private const int Align = 4096;

    /// <summary>A root folder bigger than this is listed only as far as this reaches.</summary>
    private const long MaxFolderBytes = 32L * 1024 * 1024;

    /// <summary>NTFS records 0 to 15 are the file system's own files ($MFT, $Bitmap, $Extend and the root itself).</summary>
    private const ulong FirstUserRecord = 16;

    public static bool CanList(string fileSystem) =>
        fileSystem is "NTFS" or "exFAT" || fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);

    public static RootFolderListing List(int diskNumber, CandidatePartition candidate, int limit = DefaultLimit) =>
        PartitionRecoveryScanner.ReadDisk(diskNumber, read => List(read, candidate.Offset, candidate.FileSystem, limit));

    internal static RootFolderListing List(PartitionRecoveryScanner.SectorReader read, long volumeOffset, string fileSystem, int limit)
    {
        var volume = new VolumeReader(read, volumeOffset);
        var entries = fileSystem switch
        {
            "NTFS" => ReadNtfs(volume),
            "exFAT" => ReadExfat(volume),
            _ when fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase) => ReadFat(volume),
            _ => throw new NotSupportedException(CoreStrings.Format("RootListNotSupported", fileSystem))
        };
        var sorted = entries
            .OrderByDescending(entry => entry.IsFolder)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return new RootFolderListing(sorted.Take(limit).ToList(), sorted.Count > limit);
    }

    // ───────────────────────── NTFS ─────────────────────────

    private static List<RootFolderEntry> ReadNtfs(VolumeReader volume)
    {
        var boot = volume.Read(0, 512);
        int bytesPerSector = U16(boot, 0x0B);
        // Clusters of 128 KB and up store the sectors per cluster as a negative power of two.
        long sectorsPerCluster = boot[0x0D] <= 0x80 ? boot[0x0D] : 1L << (256 - boot[0x0D]);
        if (bytesPerSector is not (512 or 1024 or 2048 or 4096) || sectorsPerCluster <= 0)
            throw Damaged("NTFS boot sector");
        var cluster = bytesPerSector * sectorsPerCluster;
        var mftCluster = I64(boot, 0x30);
        var recordSize = NtfsUnitSize((sbyte)boot[0x40], cluster);
        var indexRecordSize = NtfsUnitSize((sbyte)boot[0x44], cluster);
        if (mftCluster <= 0 || recordSize is < 512 or > 65536 || indexRecordSize is < 512 or > 65536)
            throw Damaged("NTFS boot sector");

        // Record 5 of $MFT is the root folder.
        var record = volume.Read(mftCluster * cluster + 5L * recordSize, (int)recordSize);
        if (!ApplyFixups(record, "FILE"u8))
            throw Damaged("$MFT record 5");

        var names = new Dictionary<ulong, RootFolderEntry>();
        List<(long Cluster, long Count)>? runs = null;
        byte[]? bitmap = null;
        int attribute = U16(record, 0x14);
        while (attribute + 16 <= record.Length)
        {
            var type = U32(record, attribute);
            if (type == 0xFFFFFFFF)
                break;
            var length = (int)U32(record, attribute + 4);
            if (length < 16 || attribute + length > record.Length)
                throw Damaged("$MFT record 5");
            var nonResident = record[attribute + 8] != 0;
            if (!nonResident)
            {
                var value = attribute + U16(record, attribute + 0x14);
                var valueLength = (int)U32(record, attribute + 0x10);
                if (value + valueLength > attribute + length)
                    throw Damaged("$MFT record 5");
                if (type == 0x90)
                    ReadIndexNode(record, value + 0x10, value + valueLength, names);       // $INDEX_ROOT
                else if (type == 0xB0)
                    bitmap = record[value..(value + valueLength)];                         // $BITMAP of the index
            }
            else if (type == 0xA0)
            {
                runs = ParseRuns(record, attribute + U16(record, attribute + 0x20), attribute + length);  // $INDEX_ALLOCATION
            }
            attribute += length;
        }

        if (runs is not null)
        {
            var blocksPerCluster = Math.Max(1, cluster / indexRecordSize);
            long block = 0;
            long readBytes = 0;
            foreach (var (start, count) in runs)
            {
                var bytes = count * cluster;
                if (start < 0)
                {
                    block += count * blocksPerCluster;
                    continue;
                }
                bytes = Math.Min(bytes, MaxFolderBytes - readBytes);
                if (bytes <= 0)
                    break;
                var data = volume.Read(start * cluster, (int)bytes);
                readBytes += bytes;
                for (var at = 0L; at + indexRecordSize <= data.Length; at += indexRecordSize, block++)
                {
                    // Index blocks not in use can still hold names of files deleted long ago.
                    if (bitmap is not null && (block / 8 >= bitmap.Length || (bitmap[block / 8] & (1 << (int)(block % 8))) == 0))
                        continue;
                    var indexRecord = data[(int)at..(int)(at + indexRecordSize)];
                    if (ApplyFixups(indexRecord, "INDX"u8))
                        ReadIndexNode(indexRecord, 0x18, indexRecord.Length, names);
                }
            }
        }

        return names.Values.ToList();
    }

    /// <summary>Reads the entries of one index node, whose header starts at <paramref name="header"/>.</summary>
    private static void ReadIndexNode(byte[] buffer, int header, int limit, Dictionary<ulong, RootFolderEntry> names)
    {
        if (header + 16 > limit)
            return;
        var at = header + (int)U32(buffer, header);
        var end = Math.Min(limit, header + (int)U32(buffer, header + 4));
        while (at + 16 <= end)
        {
            var entryLength = U16(buffer, at + 8);
            var keyLength = U16(buffer, at + 10);
            var flags = U16(buffer, at + 12);
            if ((flags & 2) != 0 || entryLength < 16 || at + entryLength > end)
                break;
            var key = at + 16;
            if (keyLength >= 0x42 && key + keyLength <= end)
            {
                var recordNumber = U64(buffer, at) & 0xFFFFFFFFFFFF;
                int nameLength = buffer[key + 0x40];
                var nameSpace = buffer[key + 0x41];
                // A DOS-only name is the 8.3 twin of a long name listed beside it.
                if (recordNumber >= FirstUserRecord && nameSpace != 2 && key + 0x42 + nameLength * 2 <= end)
                {
                    var name = Encoding.Unicode.GetString(buffer, key + 0x42, nameLength * 2);
                    var isFolder = (U32(buffer, key + 0x38) & 0x10000000) != 0;
                    names[recordNumber] = new RootFolderEntry(name, isFolder, isFolder ? 0 : I64(buffer, key + 0x30));
                }
            }
            at += entryLength;
        }
    }

    /// <summary>A file record's or index record's size: clusters when positive, 2^-n bytes when negative.</summary>
    private static long NtfsUnitSize(sbyte value, long cluster) => value > 0 ? value * cluster : 1L << -value;

    /// <summary>
    /// Puts back the last two bytes of each 512-byte stride, which NTFS swaps for a check number on disk. False when
    /// the magic or a check number is wrong, which means a torn or stale record.
    /// </summary>
    private static bool ApplyFixups(byte[] record, ReadOnlySpan<byte> magic)
    {
        if (record.Length < 8 || !record.AsSpan(0, 4).SequenceEqual(magic))
            return false;
        int offset = U16(record, 4);
        int count = U16(record, 6);
        if (count < 2 || offset + count * 2 > record.Length)
            return false;
        var stride = record.Length / (count - 1);
        var check = U16(record, offset);
        for (var i = 1; i < count; i++)
        {
            var at = i * stride - 2;
            if (U16(record, at) != check)
                return false;
            record[at] = record[offset + i * 2];
            record[at + 1] = record[offset + i * 2 + 1];
        }
        return true;
    }

    /// <summary>A non-resident attribute's runs: (first cluster, cluster count), with -1 for a sparse run.</summary>
    private static List<(long Cluster, long Count)> ParseRuns(byte[] record, int at, int end)
    {
        var runs = new List<(long, long)>();
        long cluster = 0;
        while (at < end && record[at] != 0)
        {
            var lengthSize = record[at] & 0x0F;
            var offsetSize = record[at] >> 4;
            at++;
            if (lengthSize is 0 or > 8 || offsetSize > 8 || at + lengthSize + offsetSize > end)
                throw Damaged("$INDEX_ALLOCATION runs");
            long count = 0;
            for (var i = 0; i < lengthSize; i++)
                count |= (long)record[at + i] << (8 * i);
            at += lengthSize;
            if (offsetSize == 0)
            {
                runs.Add((-1, count));
                continue;
            }
            long delta = 0;
            for (var i = 0; i < offsetSize; i++)
                delta |= (long)record[at + i] << (8 * i);
            if (offsetSize < 8 && (record[at + offsetSize - 1] & 0x80) != 0)
                delta |= -1L << (8 * offsetSize);
            at += offsetSize;
            cluster += delta;
            runs.Add((cluster, count));
        }
        return runs;
    }

    // ───────────────────────── FAT ─────────────────────────

    private static List<RootFolderEntry> ReadFat(VolumeReader volume)
    {
        var boot = volume.Read(0, 512);
        int bytesPerSector = U16(boot, 11);
        int sectorsPerCluster = boot[13];
        int reserved = U16(boot, 14);
        int fats = boot[16];
        int rootEntries = U16(boot, 17);
        long totalSectors = U16(boot, 19);
        if (totalSectors == 0)
            totalSectors = U32(boot, 32);
        long fatSize = U16(boot, 22);
        if (fatSize == 0)
            fatSize = U32(boot, 36);
        if (bytesPerSector is not (512 or 1024 or 2048 or 4096) || sectorsPerCluster == 0 ||
            (sectorsPerCluster & (sectorsPerCluster - 1)) != 0 || reserved == 0 || fats == 0 || fatSize == 0)
            throw Damaged("FAT boot sector");

        var rootSectors = (rootEntries * 32L + bytesPerSector - 1) / bytesPerSector;
        var firstDataSector = reserved + fats * fatSize + rootSectors;
        var clusterBytes = (long)bytesPerSector * sectorsPerCluster;
        var clusterCount = (totalSectors - firstDataSector) / sectorsPerCluster;

        // FAT12 and FAT16 keep the root folder in a fixed area after the FATs; FAT32 keeps it in clusters.
        var folder = rootEntries > 0
            ? volume.Read((reserved + fats * fatSize) * bytesPerSector, (int)(rootSectors * bytesPerSector))
            : ReadChain(volume, U32(boot, 44), clusterBytes, firstDataSector * bytesPerSector,
                (long)reserved * bytesPerSector, 0x0FFFFFFF, 0x0FFFFFF8, clusterCount);
        return ReadFatEntries(folder);
    }

    private static List<RootFolderEntry> ReadFatEntries(byte[] folder)
    {
        var entries = new List<RootFolderEntry>();
        var parts = new string?[21];
        var haveLongName = false;
        byte checksum = 0;
        for (var at = 0; at + 32 <= folder.Length; at += 32)
        {
            var first = folder[at];
            if (first == 0)
                break;
            if (first == 0xE5)
            {
                haveLongName = false;
                continue;
            }
            var attributes = folder[at + 11];
            if (attributes == 0x0F)
            {
                // Long name parts come last part first; the first one written carries 0x40.
                var sequence = first & 0x1F;
                if ((first & 0x40) != 0)
                {
                    Array.Clear(parts);
                    haveLongName = true;
                    checksum = folder[at + 13];
                }
                if (haveLongName && sequence is >= 1 and <= 20 && folder[at + 13] == checksum)
                    parts[sequence] = LongNamePart(folder, at);
                else
                    haveLongName = false;
                continue;
            }
            if ((attributes & 0x08) != 0)
            {
                haveLongName = false;   // the volume label
                continue;
            }
            var name = ShortName(folder, at);
            if (haveLongName && ShortNameChecksum(folder, at) == checksum)
            {
                var longName = new StringBuilder();
                for (var i = 1; i <= 20 && parts[i] is { } part; i++)
                    longName.Append(part);
                if (longName.Length > 0)
                    name = longName.ToString();
            }
            haveLongName = false;
            if (name is "." or "..")
                continue;
            var isFolder = (attributes & 0x10) != 0;
            entries.Add(new RootFolderEntry(name, isFolder, isFolder ? 0 : U32(folder, at + 28)));
        }
        return entries;
    }

    private static string LongNamePart(byte[] entry, int at)
    {
        var name = new StringBuilder(13);
        foreach (var (start, count) in new[] { (1, 5), (14, 6), (28, 2) })
        {
            for (var i = 0; i < count; i++)
            {
                var c = (char)U16(entry, at + start + i * 2);
                if (c == '\0')
                    return name.ToString();
                if (c != '\uFFFF')
                    name.Append(c);
            }
        }
        return name.ToString();
    }

    private static string ShortName(byte[] entry, int at)
    {
        var raw = entry[at..(at + 11)];
        if (raw[0] == 0x05)
            raw[0] = 0xE5;
        var caseFlags = entry[at + 12];
        var baseName = Encoding.Latin1.GetString(raw, 0, 8).TrimEnd();
        var extension = Encoding.Latin1.GetString(raw, 8, 3).TrimEnd();
        if ((caseFlags & 0x08) != 0)
            baseName = baseName.ToLowerInvariant();
        if ((caseFlags & 0x10) != 0)
            extension = extension.ToLowerInvariant();
        return extension.Length > 0 ? $"{baseName}.{extension}" : baseName;
    }

    private static byte ShortNameChecksum(byte[] entry, int at)
    {
        byte sum = 0;
        for (var i = 0; i < 11; i++)
            sum = (byte)(((sum & 1) << 7) + (sum >> 1) + entry[at + i]);
        return sum;
    }

    // ───────────────────────── exFAT ─────────────────────────

    private static List<RootFolderEntry> ReadExfat(VolumeReader volume)
    {
        var boot = volume.Read(0, 512);
        int sectorShift = boot[108];
        int clusterShift = boot[109];
        if (sectorShift is < 9 or > 12 || clusterShift > 25 - sectorShift)
            throw Damaged("exFAT boot sector");
        var bytesPerSector = 1L << sectorShift;
        var clusterBytes = bytesPerSector << clusterShift;
        var folder = ReadChain(volume, U32(boot, 96), clusterBytes, U32(boot, 88) * bytesPerSector,
            U32(boot, 80) * bytesPerSector, 0xFFFFFFFF, 0xFFFFFFF7, U32(boot, 92));

        var entries = new List<RootFolderEntry>();
        var at = 0;
        while (at + 32 <= folder.Length)
        {
            var type = folder[at];
            if (type == 0)
                break;
            // 0x85 is an in-use File entry; a deleted one has the in-use bit cleared and is skipped.
            int secondaries = folder[at + 1];
            if (type != 0x85 || secondaries < 2 || at + 32 * (secondaries + 1) > folder.Length || folder[at + 32] != 0xC0)
            {
                at += 32;
                continue;
            }
            var isFolder = (U16(folder, at + 4) & 0x10) != 0;
            int nameLength = folder[at + 32 + 3];
            var size = I64(folder, at + 32 + 24);
            var name = new StringBuilder(nameLength);
            for (var i = 2; i <= secondaries && name.Length < nameLength; i++)
            {
                var part = at + 32 * i;
                if (folder[part] != 0xC1)
                    break;
                for (var c = 0; c < 15 && name.Length < nameLength; c++)
                    name.Append((char)U16(folder, part + 2 + c * 2));
            }
            entries.Add(new RootFolderEntry(name.ToString(), isFolder, isFolder ? 0 : size));
            at += 32 * (secondaries + 1);
        }
        return entries;
    }

    // ───────────────────────── Shared ─────────────────────────

    /// <summary>Reads a cluster chain through a 32-bit FAT (FAT32 or exFAT), stopping at a loop or the size cap.</summary>
    private static byte[] ReadChain(VolumeReader volume, uint first, long clusterBytes, long dataStart, long fatStart,
        uint mask, uint lastValid, long clusterCount)
    {
        if (clusterBytes is <= 0 or > 32 * 1024 * 1024)
            throw Damaged("cluster size");
        using var data = new MemoryStream();
        var seen = new HashSet<uint>();
        var fatPages = new Dictionary<long, byte[]>();
        var cluster = first;
        while (cluster >= 2 && cluster < clusterCount + 2 && seen.Add(cluster) && data.Length + clusterBytes <= MaxFolderBytes)
        {
            data.Write(volume.Read(dataStart + (cluster - 2) * clusterBytes, (int)clusterBytes));
            var entry = fatStart + cluster * 4L;
            var page = entry / Align * Align;
            if (!fatPages.TryGetValue(page, out var fat))
                fatPages[page] = fat = volume.Read(page, Align);
            var next = U32(fat, (int)(entry - page)) & mask;
            if (next > lastValid)
                break;
            cluster = next;
        }
        if (data.Length == 0)
            throw Damaged("root folder cluster chain");
        return data.ToArray();
    }

    private static InvalidDataException Damaged(string part) => new(CoreStrings.Format("RootListDamaged", part));

    private static ushort U16(byte[] buffer, int at) => BitConverter.ToUInt16(buffer, at);
    private static uint U32(byte[] buffer, int at) => BitConverter.ToUInt32(buffer, at);
    private static ulong U64(byte[] buffer, int at) => BitConverter.ToUInt64(buffer, at);
    private static long I64(byte[] buffer, int at) => BitConverter.ToInt64(buffer, at);

    /// <summary>Reads byte ranges of a volume through 4 KB-aligned disk reads.</summary>
    private sealed class VolumeReader(PartitionRecoveryScanner.SectorReader read, long start)
    {
        private const int MaxRead = 1024 * 1024;

        public byte[] Read(long offset, int length)
        {
            if (offset < 0 || length <= 0)
                throw Damaged("volume layout");
            var from = start + offset;
            var alignedFrom = from / Align * Align;
            var alignedTo = (from + length + Align - 1) / Align * Align;
            var result = new byte[length];
            var chunk = new byte[(int)Math.Min(alignedTo - alignedFrom, MaxRead)];
            for (var at = alignedFrom; at < alignedTo; at += chunk.Length)
            {
                var want = (int)Math.Min(chunk.Length, alignedTo - at);
                if (!read(at, chunk, want, out var got) || got < want)
                    throw new IOException(CoreStrings.Format("RootListReadFailed", SizeUtil.Format(at)));
                var copyFrom = Math.Max(at, from);
                var copyTo = Math.Min(at + want, from + length);
                if (copyTo > copyFrom)
                    Array.Copy(chunk, copyFrom - at, result, copyFrom - from, copyTo - copyFrom);
            }
            return result;
        }
    }
}
