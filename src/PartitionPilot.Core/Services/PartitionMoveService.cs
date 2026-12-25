using System.Text;
using System.Text.Json.Serialization;

namespace PartitionPilot;

public enum PartitionMovePhase
{
    /// <summary>Data is being copied; <see cref="PartitionMoveJournal.ChunksDone"/> chunks are on disk.</summary>
    Copying,

    /// <summary>All data sits at the new start; the boot sector and partition table still need updating.</summary>
    Copied,

    /// <summary>The partition table points at the new start.</summary>
    Done
}

/// <summary>
/// Everything a partition move needs to finish after a crash or a cancel. The caller saves it somewhere
/// other than the disk being changed, before the first write and after every chunk.
/// </summary>
public sealed class PartitionMoveJournal
{
    public int Version { get; set; } = 1;

    /// <summary>"GPT" or "MBR".</summary>
    public string Table { get; set; } = "";

    /// <summary>The GPT entry index or the MBR slot (0 to 3).</summary>
    public int EntryIndex { get; set; }

    /// <summary>The GPT unique partition GUID, empty on MBR.</summary>
    public string PartitionGuid { get; set; } = "";

    public int SectorSize { get; set; }
    public long DiskSectors { get; set; }
    public long OldStartLba { get; set; }
    public long NewStartLba { get; set; }
    public long SectorCount { get; set; }
    public long ChunkSectors { get; set; }
    public long ChunksDone { get; set; }
    public PartitionMovePhase Phase { get; set; }

    /// <summary>"NTFS", "FAT32", "FAT" or empty for data with no file system this recognizes.</summary>
    public string FileSystem { get; set; } = "";

    /// <summary>The disk the move belongs to, set and checked by the caller before a resume.</summary>
    public DiskIdentitySnapshot? Disk { get; set; }

    /// <summary>The volume's drive letter before the move, so the caller can give it back afterwards.</summary>
    public char? DriveLetter { get; set; }

    /// <summary>Counts saves, so the newer of two saved copies wins.</summary>
    public long Sequence { get; set; }

    [JsonIgnore]
    public long ChunkCount => ChunkSectors <= 0 ? 0 : (SectorCount + ChunkSectors - 1) / ChunkSectors;

    /// <summary>
    /// The old and new ranges share sectors. Until the copy finishes the volume can't be read at either
    /// start, so a stopped move has to be resumed, not abandoned.
    /// </summary>
    [JsonIgnore]
    public bool Overlaps => Math.Abs(NewStartLba - OldStartLba) < SectorCount;
}

/// <summary>
/// Moves a partition's data to a new start on the same disk and points its table entry there. Works on a
/// whole disk through <see cref="IRawDisk"/>, so it runs the same against a write-through disk handle and
/// a test image.
/// <para>
/// The copy runs in chunks no larger than the move distance, from the end that can't overwrite data still
/// to be read (front first when moving toward the start of the disk, back first when moving toward the
/// end). A chunk's source is then never overwritten by its own write, and only data already copied is
/// overwritten by the next one, so after a crash the chunk the journal names next can simply be copied
/// again. The table changes only after every chunk is on disk: the backup GPT first, then the primary,
/// so one of the two always describes the partition consistently.
/// </para>
/// </summary>
public static class PartitionMoveService
{
    public const int DefaultMaxChunkBytes = 8 * 1024 * 1024;
    private const int AlignmentBytes = 1024 * 1024;

    private const int GptHeaderSizeOffset = 0x0C;
    private const int GptHeaderCrcOffset = 0x10;
    private const int GptMyLbaOffset = 0x18;
    private const int GptAlternateLbaOffset = 0x20;
    private const int GptFirstUsableLbaOffset = 0x28;
    private const int GptLastUsableLbaOffset = 0x30;
    private const int GptEntryLbaOffset = 0x48;
    private const int GptEntryCountOffset = 0x50;
    private const int GptEntrySizeOffset = 0x54;
    private const int GptEntriesCrcOffset = 0x58;
    private const int GptMinimumHeaderSize = 92;
    private const int GptEntryUniqueGuidOffset = 0x10;
    private const int GptEntryStartOffset = 0x20;
    private const int GptEntryEndOffset = 0x28;

    private const int MbrEntriesOffset = 0x1BE;
    private const int MbrEntrySize = 16;
    private const byte ProtectiveMbrType = 0xEE;

    private const int BootBytesPerSectorOffset = 0x0B;
    private const int BootHiddenSectorsOffset = 0x1C;
    private const int NtfsTotalSectorsOffset = 0x28;
    private const int Fat32BackupBootSectorOffset = 0x32;

    private static ReadOnlySpan<byte> GptSignature => "EFI PART"u8;

    private sealed record TableEntry(int Index, long StartLba, long SectorCount, bool IsExtended, string Guid)
    {
        public long EndLba => StartLba + SectorCount - 1;
        public int Number => Index + 1;
    }

    private sealed record TableView(string Kind, long FirstUsableLba, long LastUsableLba, IReadOnlyList<TableEntry> Entries);

    /// <summary>
    /// Checks a move of the partition that starts at <paramref name="currentStartLba"/> and returns the journal
    /// that runs it. Throws <see cref="InvalidOperationException"/> with the reason when the move isn't safe.
    /// Reads only.
    /// </summary>
    public static PartitionMoveJournal Plan(
        IRawDisk disk, long currentStartLba, long newStartLba, int maxChunkBytes = DefaultMaxChunkBytes)
    {
        ArgumentNullException.ThrowIfNull(disk);
        var sectorSize = disk.SectorSize;
        var diskSectors = disk.Length / sectorSize;
        if (sectorSize < 512 || sectorSize % 512 != 0)
            throw new ArgumentOutOfRangeException(nameof(sectorSize), "Sector size must be a multiple of 512.");
        if (diskSectors < 64)
            throw new ArgumentOutOfRangeException(nameof(diskSectors), "The disk is too small to hold a partition table.");
        if (maxChunkBytes < sectorSize)
            throw new ArgumentOutOfRangeException(nameof(maxChunkBytes), "A chunk must hold at least one sector.");

        var table = ReadTable(disk, sectorSize, diskSectors, requirePrimaryGpt: true);
        var entry = table.Entries.FirstOrDefault(e => e.StartLba == currentStartLba)
            ?? throw Refuse("MoveRefusedNotFound", currentStartLba);
        if (entry.IsExtended)
            throw Refuse("MoveRefusedExtended");
        if (newStartLba == currentStartLba)
            throw Refuse("MoveRefusedSameStart");
        if (newStartLba < 0 || newStartLba * sectorSize % AlignmentBytes != 0)
            throw Refuse("MoveRefusedAlignment");

        var newEnd = newStartLba + entry.SectorCount - 1;
        if (table.Kind == "MBR" && newEnd > uint.MaxValue)
            throw Refuse("MoveRefusedMbrLimit");
        if (newStartLba < table.FirstUsableLba || newEnd > table.LastUsableLba)
            throw Refuse("MoveRefusedOutside", table.FirstUsableLba, table.LastUsableLba);

        var blocking = table.Entries.FirstOrDefault(other =>
            other.Index != entry.Index && newStartLba <= other.EndLba && newEnd >= other.StartLba);
        if (blocking is not null)
            throw Refuse("MoveRefusedOverlap", blocking.Number);

        var fileSystem = DetectFileSystem(ReadSectors(disk, sectorSize, currentStartLba, 1));
        if (fileSystem is "exFAT" or "ReFS")
            throw Refuse("MoveRefusedFileSystem", fileSystem);
        if (fileSystem == "BitLocker")
            throw Refuse("MoveRefusedBitLocker");

        var distance = Math.Abs(newStartLba - currentStartLba);
        return new PartitionMoveJournal
        {
            Table = table.Kind,
            EntryIndex = entry.Index,
            PartitionGuid = entry.Guid,
            SectorSize = sectorSize,
            DiskSectors = diskSectors,
            OldStartLba = currentStartLba,
            NewStartLba = newStartLba,
            SectorCount = entry.SectorCount,
            ChunkSectors = Math.Max(1, Math.Min(maxChunkBytes / sectorSize, distance)),
            Phase = PartitionMovePhase.Copying,
            FileSystem = fileSystem
        };
    }

    /// <summary>
    /// Runs a planned move, or finishes one a crash or cancel stopped. <paramref name="save"/> gets the journal
    /// before the first write and after every step, and must have stored it before it returns. A cancel is
    /// honored between chunks; the saved journal then resumes the move.
    /// </summary>
    public static void Run(
        IRawDisk disk, PartitionMoveJournal journal, Action<PartitionMoveJournal> save,
        Action<long, long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(save);

        var distance = Math.Abs(journal.NewStartLba - journal.OldStartLba);
        if (journal.Version != 1 || journal.SectorSize != disk.SectorSize ||
            journal.DiskSectors != disk.Length / disk.SectorSize || journal.SectorCount <= 0 ||
            journal.ChunkSectors <= 0 || journal.ChunkSectors > distance || journal.ChunksDone < 0 ||
            journal.ChunksDone > journal.ChunkCount)
        {
            throw Refuse("MoveJournalMismatch", journal.OldStartLba, journal.SectorCount);
        }

        // A crash while the primary GPT was being written leaves only the backup whole, so a resume reads that.
        var table = ReadTable(disk, journal.SectorSize, journal.DiskSectors, requirePrimaryGpt: false);
        var entry = table.Entries.FirstOrDefault(e => e.Index == journal.EntryIndex);
        var sameEntry = entry is not null && entry.SectorCount == journal.SectorCount &&
                        table.Kind == journal.Table &&
                        string.Equals(entry.Guid, journal.PartitionGuid, StringComparison.OrdinalIgnoreCase);
        var atOld = sameEntry && entry!.StartLba == journal.OldStartLba;
        var atNew = sameEntry && entry!.StartLba == journal.NewStartLba;
        if (!atOld && !(atNew && journal.Phase != PartitionMovePhase.Copying))
            throw Refuse("MoveJournalMismatch", journal.OldStartLba, journal.SectorCount);

        if (journal.Phase == PartitionMovePhase.Copying)
        {
            save(journal);
            CopyChunks(disk, journal, save, progress, cancellationToken);
            journal.Phase = PartitionMovePhase.Copied;
            save(journal);
        }

        if (journal.Phase == PartitionMovePhase.Copied)
        {
            PatchBootSectors(disk, journal);
            if (journal.Table == "GPT")
                WriteGpt(disk, journal);
            else
                WriteMbr(disk, journal);
            journal.Phase = PartitionMovePhase.Done;
            save(journal);
        }
    }

    private static void CopyChunks(
        IRawDisk disk, PartitionMoveJournal journal, Action<PartitionMoveJournal> save,
        Action<long, long>? progress, CancellationToken cancellationToken)
    {
        var size = journal.SectorSize;
        var chunk = journal.ChunkSectors;
        var total = journal.SectorCount;
        var towardEnd = journal.NewStartLba > journal.OldStartLba;
        var buffer = new AlignedBuffer(checked((int)(chunk * size)));

        for (var index = journal.ChunksDone; index < journal.ChunkCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            long first;
            long length;
            if (towardEnd)
            {
                var end = total - index * chunk;
                first = Math.Max(0, end - chunk);
                length = end - first;
            }
            else
            {
                first = index * chunk;
                length = Math.Min(chunk, total - first);
            }

            var span = buffer.Span[..checked((int)(length * size))];
            disk.ReadAt((journal.OldStartLba + first) * size, span);
            disk.WriteAt((journal.NewStartLba + first) * size, span);

            journal.ChunksDone = index + 1;
            save(journal);
            progress?.Invoke(Math.Min(total, journal.ChunksDone * chunk), total);
        }
    }

    /// <summary>
    /// NTFS and FAT record the partition's start in the boot sector (the BPB's hidden sectors). Windows mounts
    /// a data volume without it, but chkdsk and boot code read it, so it follows the move. The field is left
    /// alone when it didn't hold the old start to begin with.
    /// </summary>
    private static void PatchBootSectors(IRawDisk disk, PartitionMoveJournal journal)
    {
        var size = journal.SectorSize;
        var boot = ReadSectors(disk, size, journal.NewStartLba, 1);
        var fileSystem = DetectFileSystem(boot);
        if (fileSystem is not ("NTFS" or "FAT32" or "FAT"))
            return;

        int bytesPerSector = BitConverter.ToUInt16(boot, BootBytesPerSectorOffset);
        if (bytesPerSector < 512 || bytesPerSector % 512 != 0)
            return;

        PatchHiddenSectors(disk, journal, 0, boot, bytesPerSector);

        long backupFsSector = fileSystem switch
        {
            "NTFS" => BitConverter.ToInt64(boot, NtfsTotalSectorsOffset),
            "FAT32" => BitConverter.ToUInt16(boot, Fat32BackupBootSectorOffset),
            _ => 0
        };
        if (backupFsSector <= 0 || (fileSystem == "FAT32" && backupFsSector == 0xFFFF))
            return;

        var backupByte = backupFsSector * bytesPerSector;
        if (backupByte % size != 0)
            return;
        var backupSector = backupByte / size;
        if (backupSector >= journal.SectorCount)
            return;

        var backup = ReadSectors(disk, size, journal.NewStartLba + backupSector, 1);
        if (DetectFileSystem(backup) == fileSystem)
            PatchHiddenSectors(disk, journal, backupSector, backup, bytesPerSector);
    }

    private static void PatchHiddenSectors(
        IRawDisk disk, PartitionMoveJournal journal, long relativeSector, byte[] sector, int bytesPerSector)
    {
        var oldValue = journal.OldStartLba * journal.SectorSize / bytesPerSector;
        var newValue = journal.NewStartLba * journal.SectorSize / bytesPerSector;
        if (newValue > uint.MaxValue)
            return;

        var current = BitConverter.ToUInt32(sector, BootHiddenSectorsOffset);
        if (current == newValue || current != (uint)oldValue)
            return;

        BitConverter.TryWriteBytes(sector.AsSpan(BootHiddenSectorsOffset), (uint)newValue);
        WriteSectors(disk, journal.SectorSize, journal.NewStartLba + relativeSector, sector);
    }

    private static void WriteGpt(IRawDisk disk, PartitionMoveJournal journal)
    {
        var size = journal.SectorSize;
        var gpt = ReadGpt(disk, size, journal.DiskSectors)
            ?? throw Refuse("MoveRefusedGptDamaged");

        var entries = gpt.Entries;
        var offset = checked(journal.EntryIndex * gpt.EntrySize);
        BitConverter.TryWriteBytes(entries.AsSpan(offset + GptEntryStartOffset), journal.NewStartLba);
        BitConverter.TryWriteBytes(entries.AsSpan(offset + GptEntryEndOffset), journal.NewStartLba + journal.SectorCount - 1);
        var entriesCrc = GptRepairService.Crc32(entries.AsSpan(0, gpt.EntryCount * gpt.EntrySize));

        var primary = (byte[])gpt.Header.Clone();
        BitConverter.TryWriteBytes(primary.AsSpan(GptMyLbaOffset), 1L);
        BitConverter.TryWriteBytes(primary.AsSpan(GptAlternateLbaOffset), gpt.BackupHeaderLba);
        BitConverter.TryWriteBytes(primary.AsSpan(GptEntryLbaOffset), gpt.PrimaryEntryLba);
        BitConverter.TryWriteBytes(primary.AsSpan(GptEntriesCrcOffset), entriesCrc);
        StampHeaderCrc(primary, gpt.HeaderSize);

        var backup = (byte[])primary.Clone();
        BitConverter.TryWriteBytes(backup.AsSpan(GptMyLbaOffset), gpt.BackupHeaderLba);
        BitConverter.TryWriteBytes(backup.AsSpan(GptAlternateLbaOffset), 1L);
        BitConverter.TryWriteBytes(backup.AsSpan(GptEntryLbaOffset), gpt.BackupEntryLba);
        StampHeaderCrc(backup, gpt.HeaderSize);

        WriteSectors(disk, size, gpt.BackupEntryLba, entries);
        WriteSectors(disk, size, gpt.BackupHeaderLba, backup);
        WriteSectors(disk, size, gpt.PrimaryEntryLba, entries);
        WriteSectors(disk, size, 1, primary);
    }

    private static void WriteMbr(IRawDisk disk, PartitionMoveJournal journal)
    {
        var mbr = ReadSectors(disk, journal.SectorSize, 0, 1);
        var offset = MbrEntriesOffset + journal.EntryIndex * MbrEntrySize;
        BitConverter.TryWriteBytes(mbr.AsSpan(offset + 8), (uint)journal.NewStartLba);
        // Past the CHS range: the conventional "use the LBA fields" marker, which Windows writes too.
        mbr[offset + 1] = 0xFE;
        mbr[offset + 2] = 0xFF;
        mbr[offset + 3] = 0xFF;
        mbr[offset + 5] = 0xFE;
        mbr[offset + 6] = 0xFF;
        mbr[offset + 7] = 0xFF;
        WriteSectors(disk, journal.SectorSize, 0, mbr);
    }

    private static TableView ReadTable(IRawDisk disk, int sectorSize, long diskSectors, bool requirePrimaryGpt)
    {
        var mbr = ReadSectors(disk, sectorSize, 0, 1);
        var hasSignature = mbr[510] == 0x55 && mbr[511] == 0xAA;
        var protective = hasSignature && Enumerable.Range(0, 4)
            .Any(slot => mbr[MbrEntriesOffset + slot * MbrEntrySize + 4] == ProtectiveMbrType);

        var lba1 = ReadSectors(disk, sectorSize, 1, 1);
        if (lba1.AsSpan(0, GptSignature.Length).SequenceEqual(GptSignature) || protective)
        {
            var gpt = ReadGpt(disk, sectorSize, diskSectors, requirePrimaryGpt)
                ?? throw Refuse("MoveRefusedGptDamaged");
            var entries = new List<TableEntry>();
            for (var index = 0; index < gpt.EntryCount; index++)
            {
                var offset = index * gpt.EntrySize;
                if (gpt.Entries.AsSpan(offset, 16).IndexOfAnyExcept((byte)0) < 0)
                    continue;
                var start = BitConverter.ToInt64(gpt.Entries, offset + GptEntryStartOffset);
                var end = BitConverter.ToInt64(gpt.Entries, offset + GptEntryEndOffset);
                if (start <= 0 || end < start)
                    throw Refuse("MoveRefusedGptDamaged");
                var guid = new Guid(gpt.Entries.AsSpan(offset + GptEntryUniqueGuidOffset, 16)).ToString("D");
                entries.Add(new TableEntry(index, start, end - start + 1, false, guid));
            }

            return new TableView("GPT",
                BitConverter.ToInt64(gpt.Header, GptFirstUsableLbaOffset),
                BitConverter.ToInt64(gpt.Header, GptLastUsableLbaOffset),
                entries);
        }

        // A volume formatted straight onto the disk (no partition table) also ends in 55 AA.
        if (!hasSignature || DetectFileSystem(mbr).Length > 0)
            throw Refuse("MoveRefusedNoTable");

        var mbrEntries = new List<TableEntry>();
        for (var slot = 0; slot < 4; slot++)
        {
            var offset = MbrEntriesOffset + slot * MbrEntrySize;
            var status = mbr[offset];
            var type = mbr[offset + 4];
            if (status is not (0x00 or 0x80))
                throw Refuse("MoveRefusedNoTable");
            var start = BitConverter.ToUInt32(mbr, offset + 8);
            var count = BitConverter.ToUInt32(mbr, offset + 12);
            if (type == 0 || count == 0)
                continue;
            mbrEntries.Add(new TableEntry(slot, start, count, MbrPartitionTypes.IsExtended(type) || type == 0x85, ""));
        }

        return new TableView("MBR", 1, Math.Min(diskSectors - 1, uint.MaxValue), mbrEntries);
    }

    private sealed record GptCopy(
        byte[] Header, int HeaderSize, byte[] Entries, int EntryCount, int EntrySize,
        long PrimaryEntryLba, long BackupHeaderLba, long BackupEntryLba);

    /// <summary>
    /// The primary GPT when its header and entry array both pass their CRCs; otherwise the backup, unless
    /// <paramref name="requirePrimary"/>. Returns null when neither copy is whole.
    /// </summary>
    private static GptCopy? ReadGpt(IRawDisk disk, int sectorSize, long diskSectors, bool requirePrimary = false)
    {
        var primary = ReadSectors(disk, sectorSize, 1, 1);
        var primaryHeaderValid = HeaderIsValid(primary, sectorSize, out var primarySize);
        var primaryCopy = primaryHeaderValid ? ReadCopy(disk, sectorSize, diskSectors, primary, primarySize) : null;

        long backupLba = primaryHeaderValid ? BitConverter.ToInt64(primary, GptAlternateLbaOffset) : diskSectors - 1;
        byte[]? backup = backupLba > 1 && backupLba < diskSectors ? ReadSectors(disk, sectorSize, backupLba, 1) : null;
        var backupHeaderValid = backup is not null && HeaderIsValid(backup, sectorSize, out _) &&
                                BitConverter.ToInt64(backup, GptMyLbaOffset) == backupLba;

        if (primaryCopy is not null)
        {
            var entrySectors = SectorsFor(primaryCopy.EntryCount, primaryCopy.EntrySize, sectorSize);
            var backupEntryLba = backupHeaderValid
                ? BitConverter.ToInt64(backup!, GptEntryLbaOffset)
                : backupLba - entrySectors;
            return primaryCopy with { BackupHeaderLba = backupLba, BackupEntryLba = backupEntryLba };
        }

        if (requirePrimary || !backupHeaderValid)
            return null;

        HeaderIsValid(backup!, sectorSize, out var backupSize);
        var backupCopy = ReadCopy(disk, sectorSize, diskSectors, backup!, backupSize);
        if (backupCopy is null)
            return null;

        return backupCopy with
        {
            PrimaryEntryLba = primaryHeaderValid ? BitConverter.ToInt64(primary, GptEntryLbaOffset) : 2,
            BackupHeaderLba = backupLba,
            BackupEntryLba = BitConverter.ToInt64(backup!, GptEntryLbaOffset)
        };
    }

    private static GptCopy? ReadCopy(IRawDisk disk, int sectorSize, long diskSectors, byte[] header, int headerSize)
    {
        var entryCount = BitConverter.ToUInt32(header, GptEntryCountOffset);
        var entrySize = BitConverter.ToUInt32(header, GptEntrySizeOffset);
        var entryLba = BitConverter.ToInt64(header, GptEntryLbaOffset);
        if (entryCount is 0 or > 4096 || entrySize is < 128 or > 4096 || entrySize % 8 != 0)
            return null;

        var entrySectors = SectorsFor((int)entryCount, (int)entrySize, sectorSize);
        if (entryLba < 2 || entryLba + entrySectors > diskSectors)
            return null;

        var entries = ReadSectors(disk, sectorSize, entryLba, entrySectors);
        if (GptRepairService.Crc32(entries.AsSpan(0, (int)(entryCount * entrySize))) !=
            BitConverter.ToUInt32(header, GptEntriesCrcOffset))
        {
            return null;
        }

        return new GptCopy(header, headerSize, entries, (int)entryCount, (int)entrySize, entryLba, 0, 0);
    }

    private static bool HeaderIsValid(byte[] header, int sectorSize, out int headerSize)
    {
        headerSize = (int)BitConverter.ToUInt32(header, GptHeaderSizeOffset);
        return header.AsSpan(0, GptSignature.Length).SequenceEqual(GptSignature) &&
               headerSize >= GptMinimumHeaderSize && headerSize <= sectorSize &&
               BitConverter.ToUInt32(header, GptHeaderCrcOffset) == HeaderCrc(header, headerSize);
    }

    private static long SectorsFor(int entryCount, int entrySize, int sectorSize) =>
        ((long)entryCount * entrySize + sectorSize - 1) / sectorSize;

    private static void StampHeaderCrc(byte[] header, int headerSize) =>
        BitConverter.TryWriteBytes(header.AsSpan(GptHeaderCrcOffset), HeaderCrc(header, headerSize));

    private static uint HeaderCrc(byte[] header, int headerSize)
    {
        var scratch = header.AsSpan(0, headerSize).ToArray();
        scratch.AsSpan(GptHeaderCrcOffset, sizeof(uint)).Clear();
        return GptRepairService.Crc32(scratch);
    }

    /// <summary>The file system a boot sector belongs to, or empty when it's none of these.</summary>
    internal static string DetectFileSystem(byte[] boot)
    {
        bool At(int offset, string text) =>
            boot.Length >= offset + text.Length && Encoding.ASCII.GetString(boot, offset, text.Length) == text;

        if (At(3, "NTFS    ")) return "NTFS";
        if (At(3, "EXFAT   ")) return "exFAT";
        if (At(3, "ReFS")) return "ReFS";
        if (At(3, "-FVE-FS-")) return "BitLocker";
        if (At(0x52, "FAT32   ")) return "FAT32";
        if (At(0x36, "FAT")) return "FAT";
        return "";
    }

    private static InvalidOperationException Refuse(string key, params object?[] args) =>
        new(CoreStrings.Format(key, args));

    // An unbuffered disk handle wants sector-aligned memory, so table and boot sector I/O goes through an
    // aligned block and the parsing works on a plain copy.
    private static byte[] ReadSectors(IRawDisk disk, int sectorSize, long lba, long sectorCount)
    {
        var buffer = new AlignedBuffer(checked((int)(sectorCount * sectorSize)));
        disk.ReadAt(lba * sectorSize, buffer.Span);
        return buffer.Span.ToArray();
    }

    private static void WriteSectors(IRawDisk disk, int sectorSize, long lba, byte[] data)
    {
        var buffer = new AlignedBuffer(data.Length);
        data.CopyTo(buffer.Span);
        disk.WriteAt(lba * sectorSize, buffer.Span);
    }
}
