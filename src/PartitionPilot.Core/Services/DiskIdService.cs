using System.Buffers.Binary;
using System.Security.Cryptography;

namespace PartitionPilot;

/// <summary>
/// A disk's ID as diskpart's <c>uniqueid disk</c> shows and takes it: the GPT disk GUID, or the MBR
/// disk signature as eight hex digits.
/// </summary>
public sealed record DiskId(bool IsGpt, string Value);

/// <summary>
/// Disk ID collisions. A sector clone copies the source's MBR signature or GPT disk GUID, and with both
/// disks attached Windows keeps one of them offline. Bringing that one online in Disk Management gives it
/// a new ID, which orphans the boot entries that name the old one.
/// </summary>
public static class DiskIdService
{
    /// <summary>The ID in the first two sectors of <paramref name="disk"/>, or null when it has none.</summary>
    public static DiskId? Read(IRawDisk disk)
    {
        var buffer = new AlignedBuffer(disk.SectorSize * 2);
        disk.ReadAt(0, buffer.Span);
        return Parse(buffer.Span, disk.SectorSize);
    }

    /// <summary>
    /// The GPT header at LBA 1 wins over the MBR at LBA 0, since a GPT disk carries a protective MBR.
    /// A zero MBR signature is no ID: Windows writes a fresh one when it next sees the disk.
    /// </summary>
    public static DiskId? Parse(ReadOnlySpan<byte> firstTwoSectors, int sectorSize)
    {
        if (firstTwoSectors.Length < sectorSize * 2 || sectorSize < 512)
            return null;

        var header = firstTwoSectors.Slice(sectorSize, sectorSize);
        if (header[..8].SequenceEqual("EFI PART"u8))
            return new DiskId(true, new Guid(header.Slice(56, 16)).ToString("D").ToUpperInvariant());

        var mbr = firstTwoSectors[..sectorSize];
        if (mbr[510] != 0x55 || mbr[511] != 0xAA)
            return null;

        var signature = BinaryPrimitives.ReadUInt32LittleEndian(mbr.Slice(440, 4));
        return signature == 0 ? null : new DiskId(false, signature.ToString("X8"));
    }

    /// <summary>
    /// The ID both disks carry after a clone, or null when they differ or one can't be read. A failed read
    /// is only logged: it mustn't turn a finished clone into a failed one.
    /// </summary>
    public static DiskId? FindShared(IRawDisk source, IRawDisk destination, IActivityLog log)
    {
        try
        {
            var sourceId = Read(source);
            return sourceId is not null && sourceId == Read(destination) ? sourceId : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Log($"Couldn't compare the disk IDs after the clone: {ex.Message}");
            return null;
        }
    }

    public static DiskId NewId(bool isGpt)
    {
        if (isGpt)
            return new DiskId(true, Guid.NewGuid().ToString("D").ToUpperInvariant());

        uint signature;
        do
        {
            signature = BinaryPrimitives.ReadUInt32LittleEndian(RandomNumberGenerator.GetBytes(4));
        } while (signature == 0);
        return new DiskId(false, signature.ToString("X8"));
    }

    /// <summary>
    /// Why <paramref name="disk"/> can't get a new ID, or null when it can. The disk Windows started from
    /// is refused: its boot entries and the running system both name the current ID.
    /// </summary>
    public static string? CheckNewId(DiskInfo disk, IEnumerable<PartitionInfo> partitions)
    {
        if (!IsGpt(disk) && !disk.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase))
            return CoreStrings.Get("NewDiskIdNeedsGptOrMbr");

        if (disk.IsPooled)
            return CoreStrings.Format("NewDiskIdPooled", disk.Number, disk.StoragePoolName);

        if (partitions.Any(partition => partition.IsBoot || partition.IsSystem))
            return CoreStrings.Format("NewDiskIdRunningWindows", disk.Number);

        return null;
    }

    /// <summary>
    /// Sets the new ID, then brings the disk online if Windows had it offline. <c>online disk</c> on a disk
    /// that is already online prints an error, so it's only in the script when it's needed.
    /// </summary>
    public static string BuildNewIdScript(DiskInfo disk, DiskId newId)
    {
        var lines = new List<string>
        {
            $"select disk {disk.Number}",
            $"uniqueid disk id={newId.Value}"
        };
        if (disk.IsOffline)
            lines.Add("online disk");
        return string.Join("\n", lines);
    }

    public static async Task<DiskId> AssignNewIdAsync(
        DiskInfo disk, IProcessRunner runner, IActivityLog log, CancellationToken ct = default)
    {
        var newId = NewId(IsGpt(disk));
        log.Log($"Giving Disk {disk.Number} the new ID {newId.Value}{(disk.IsOffline ? " and bringing it online" : "")}...");
        await runner.RunDiskpartAsync(BuildNewIdScript(disk, newId), log, ct);
        log.Log($"Disk {disk.Number} now has the ID {newId.Value}.");
        return newId;
    }

    /// <summary>The first lettered partition that holds a Windows installation, or null.</summary>
    public static char? FindWindowsDrive(IEnumerable<PartitionInfo> partitions, Func<string, bool> fileExists)
    {
        foreach (var partition in partitions.OrderBy(partition => partition.Offset))
        {
            if (partition.DriveLetter is { } letter &&
                fileExists($"{char.ToUpperInvariant(letter)}:\\Windows\\System32\\config\\SYSTEM"))
            {
                return char.ToUpperInvariant(letter);
            }
        }

        return null;
    }

    private static bool IsGpt(DiskInfo disk) => disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase);
}
