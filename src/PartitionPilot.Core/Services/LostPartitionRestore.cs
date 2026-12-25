using System.Globalization;

namespace PartitionPilot;

/// <summary>
/// Puts a lost partition the scan found back in the partition table: a new entry at the exact start and length of
/// the volume, with the type that lets Windows (or Linux) recognize it, and no format. The volume's contents are
/// never written; only the table changes.
/// </summary>
public static class LostPartitionRestore
{
    public const string BasicDataType = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";
    public const string LinuxFilesystemType = "{0fc63daf-8483-4772-8e79-3d69d8477de4}";
    public const string LinuxSwapType = "{0657fd6d-a4ab-43c4-84e5-0933c84b4f4f}";

    /// <summary>Why the candidate can't go back in the table, or null when it can.</summary>
    public static string? Check(CandidatePartition candidate, DiskInfo disk, IReadOnlyList<PartitionInfo> partitions)
    {
        var isGpt = disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase);
        if (!isGpt && !disk.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase))
            return CoreStrings.Format("LostRestoreNeedsTable", disk.Number);
        if (candidate.EstimatedSize <= 0)
            return CoreStrings.Get("LostRestoreNoSize");

        var sector = Math.Max(512, disk.LogicalSectorSize);
        if (candidate.Offset % sector != 0 || candidate.EstimatedSize % sector != 0)
            return CoreStrings.Format("LostRestoreNotAligned", sector);

        // GPT keeps its header and entries in the first 34 sectors (6 with 4 KB sectors) and a copy in the last 33 (5).
        var end = candidate.Offset + candidate.EstimatedSize;
        var firstUsable = isGpt ? (sector >= 4096 ? 6L : 34L) * sector : sector;
        var lastUsable = isGpt ? disk.Size - (sector >= 4096 ? 5L : 33L) * sector : disk.Size;
        if (candidate.Offset < firstUsable || end > lastUsable)
            return CoreStrings.Format("LostRestoreOutsideDisk", SizeUtil.Format(candidate.Offset), SizeUtil.Format(end), disk.Number);

        var onDisk = partitions.Where(p => p.DiskNumber == disk.Number && p.Size > 0).ToList();
        if (onDisk.FirstOrDefault(p => p.Offset == candidate.Offset) is { } same)
            return CoreStrings.Format("LostRestoreAlreadyThere", same.PartitionNumber);
        if (onDisk.FirstOrDefault(p => candidate.Offset < p.Offset + p.Size && p.Offset < end) is { } overlap)
            return CoreStrings.Format("LostRestoreOverlaps", overlap.PartitionNumber, SizeUtil.Format(overlap.Offset), SizeUtil.Format(overlap.Size));
        if (!isGpt && onDisk.Count(p => !p.IsLogical) >= 4)
            return CoreStrings.Format("LostRestoreMbrFull", disk.Number);
        if (TypeArgument(candidate.FileSystem, isGpt) is null)
            return CoreStrings.Format("LostRestoreNoType", candidate.FileSystem, isGpt ? "GPT" : "MBR");
        return null;
    }

    /// <summary>The New-Partition type argument for the file system, or null when there's no type to give it.</summary>
    internal static string? TypeArgument(string fileSystem, bool isGpt) => fileSystem switch
    {
        "NTFS" or "exFAT" or "ReFS" or "BitLocker" or "BitLocker To Go" => isGpt ? $"-GptType '{BasicDataType}'" : "-MbrType IFS",
        "FAT32" => isGpt ? $"-GptType '{BasicDataType}'" : "-MbrType FAT32",
        "FAT16" => isGpt ? $"-GptType '{BasicDataType}'" : "-MbrType Huge",
        "FAT12" => isGpt ? $"-GptType '{BasicDataType}'" : "-MbrType FAT12",
        "ext2" or "ext3" or "ext4" or "XFS" or "btrfs" => isGpt ? $"-GptType '{LinuxFilesystemType}'" : null,
        "Linux Swap" => isGpt ? $"-GptType '{LinuxSwapType}'" : null,
        _ => null
    };

    /// <summary>
    /// Creates the entry and prints "number|offset|size" of what Windows made. No Format-Volume: the file system is
    /// already there. A drive letter is asked for so a Windows volume's files can be opened straight away.
    /// </summary>
    public static string BuildCreateCommand(int diskNumber, CandidatePartition candidate, bool isGpt)
    {
        var type = TypeArgument(candidate.FileSystem, isGpt)
            ?? throw new InvalidOperationException(CoreStrings.Format("LostRestoreNoType", candidate.FileSystem, isGpt ? "GPT" : "MBR"));
        var letter = WindowsCanMount(candidate.FileSystem) ? " -AssignDriveLetter" : "";
        return "$ErrorActionPreference = 'Stop'; " +
               $"$p = New-Partition -DiskNumber {diskNumber} " +
               $"-Offset {candidate.Offset.ToString(CultureInfo.InvariantCulture)} " +
               $"-Size {candidate.EstimatedSize.ToString(CultureInfo.InvariantCulture)} {type}{letter}; " +
               "\"$($p.PartitionNumber)|$($p.Offset)|$($p.Size)\"";
    }

    /// <summary>Removes the entry again when Windows put it somewhere other than asked. Only the table entry goes.</summary>
    public static string BuildUndoCommand(int diskNumber, int partitionNumber) =>
        $"Remove-Partition -DiskNumber {diskNumber} -PartitionNumber {partitionNumber} -Confirm:$false";

    /// <summary>Reads New-Partition's "number|offset|size" line.</summary>
    public static (int Number, long Offset, long Size)? ParseCreated(string output)
    {
        var line = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        var parts = line?.Split('|');
        return parts is { Length: 3 } &&
               int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) &&
               long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset) &&
               long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
            ? (number, offset, size)
            : null;
    }

    private static bool WindowsCanMount(string fileSystem) =>
        fileSystem is "NTFS" or "exFAT" or "ReFS" or "BitLocker" or "BitLocker To Go" ||
        fileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Writes the entry: through the destructive-operation gate (identity check and a partition table snapshot
    /// first), then New-Partition, then a check that Windows put it exactly where asked. A misplaced entry is
    /// removed again and reported, since a volume that starts in the wrong place would read as damaged.
    /// </summary>
    public static async Task<int> RestoreAsync(CandidatePartition candidate, DiskInfo disk, IWmiDiskService wmi,
        IProcessRunner runner, PartitionTableBackup backup, IActivityLog log, CancellationToken ct = default)
    {
        var isGpt = disk.PartitionStyle.Equals("GPT", StringComparison.OrdinalIgnoreCase);
        var created = 0;
        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(disk.Number, disk.ToIdentitySnapshot(), "restore lost partition", LockVolumes: false),
            wmi, backup, log,
            async token =>
            {
                // The table may have changed since the scan; check again against what's there now.
                var reason = Check(candidate, disk, await wmi.GetPartitionsAsync(disk.Number));
                if (reason is not null)
                    throw new InvalidOperationException(reason);

                log.Log($"Restoring the lost {candidate.FileSystem} partition on Disk {disk.Number} at byte {candidate.Offset}, {candidate.EstimatedSize} bytes, without formatting.");
                var output = await runner.RunPowerShellAsync(BuildCreateCommand(disk.Number, candidate, isGpt), log, token);
                if (ParseCreated(output) is not { } made)
                    throw new InvalidOperationException(CoreStrings.Format("LostRestoreNoAnswer", output.Trim()));
                if (made.Offset != candidate.Offset || made.Size != candidate.EstimatedSize)
                {
                    await runner.RunPowerShellAsync(BuildUndoCommand(disk.Number, made.Number), log, CancellationToken.None);
                    throw new InvalidOperationException(CoreStrings.Format("LostRestoreMisplaced",
                        made.Offset, made.Size, candidate.Offset, candidate.EstimatedSize));
                }
                created = made.Number;
                log.Log($"Restored as partition {made.Number} on Disk {disk.Number}.");
            },
            ct);
        return created;
    }
}
