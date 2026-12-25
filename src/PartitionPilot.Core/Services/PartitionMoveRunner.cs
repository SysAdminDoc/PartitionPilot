using System.IO;
using System.Text.Json;

namespace PartitionPilot;

/// <summary>
/// Keeps a move's journal in two files written in turn. Each save goes to the file holding the older copy,
/// written through to the disk before it returns, so a crash during a save still leaves the copy before it.
/// That copy is never more than one chunk behind, and the chunk it names next can be copied again safely.
/// </summary>
public sealed class PartitionMoveJournalStore(string folder, int diskNumber)
{
    private string SlotA => Path.Combine(folder, $"disk{diskNumber}.a.json");
    private string SlotB => Path.Combine(folder, $"disk{diskNumber}.b.json");

    public bool Exists => File.Exists(SlotA) || File.Exists(SlotB);

    /// <summary>The newer readable copy, or null when neither file holds one.</summary>
    public PartitionMoveJournal? Load() =>
        new[] { Read(SlotA), Read(SlotB) }
            .Where(journal => journal is not null)
            .MaxBy(journal => journal!.Sequence);

    public void Save(PartitionMoveJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);
        journal.Sequence++;
        var path = journal.Sequence % 2 == 0 ? SlotA : SlotB;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(journal);
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 4096,
            FileOptions.WriteThrough);
        file.Write(bytes);
        file.SetLength(bytes.Length);
        file.Flush(flushToDisk: true);
    }

    public void Delete()
    {
        File.Delete(SlotA);
        File.Delete(SlotB);
    }

    private static PartitionMoveJournal? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<PartitionMoveJournal>(File.ReadAllBytes(path)) : null;
        }
        catch (JsonException)
        {
            // A save the power cut short. The other file holds the copy before it.
            return null;
        }
    }
}

/// <summary>
/// Moves a partition on a real disk: the checks only Windows can answer, the destructive-operation gate
/// (identity re-check, partition snapshot, the disk's volumes locked and dismounted), the journal, and the
/// drive letter afterwards.
/// </summary>
public static class PartitionMoveRunner
{
    private static readonly TimeSpan LetterWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Kept in ProgramData even for a portable copy: it has to outlive a crash and sit on a disk the move
    /// doesn't touch, and moves on the Windows disk are refused.
    /// </summary>
    public static PartitionMoveJournalStore JournalFor(int diskNumber) =>
        new(AdminOnlyDirectory.Ensure(Path.Combine(AppDataPaths.MachineRoot, "partition-move")), diskNumber);

    /// <summary>Why this partition can't be moved, or null when Core's own checks are next.</summary>
    public static string? GetRefusal(DiskInfo disk, IReadOnlyList<PartitionInfo> partitions, PartitionInfo partition,
        IReadOnlySet<char> pageFileLetters)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(partition);
        if (partitions.Any(p => p.IsBoot || p.IsSystem))
            return CoreStrings.Format("MoveRefusedWindowsDisk", disk.Number);
        if (disk.IsPooled)
            return CoreStrings.Format("MoveRefusedPooled", disk.Number);
        if (partition.DriveLetter is { } letter && pageFileLetters.Contains(char.ToUpperInvariant(letter)))
            return CoreStrings.Format("MoveRefusedPagefile", char.ToUpperInvariant(letter));
        return null;
    }

    /// <summary>Checks the move on a read-only handle and returns its journal. Writes nothing.</summary>
    public static async Task<PartitionMoveJournal> PlanAsync(
        DiskInfo disk, PartitionInfo partition, long newOffset, IWmiDiskService wmiService)
    {
        SimulationGuard.ThrowIfActive();
        var partitions = await wmiService.GetPartitionsAsync(disk.Number);
        if (GetRefusal(disk, partitions, partition, await wmiService.GetPagefileLocationsAsync()) is { } refusal)
            throw new InvalidOperationException(refusal);
        if (JournalFor(disk.Number).Exists)
            throw new InvalidOperationException(CoreStrings.Format("MoveUnfinished", disk.Number));

        var journal = await Task.Run(() =>
        {
            using var device = PhysicalDisk.Open(disk.Number, writable: false);
            if (newOffset % device.SectorSize != 0 || partition.Offset % device.SectorSize != 0)
                throw new InvalidOperationException(CoreStrings.Get("MoveRefusedAlignment"));
            return PartitionMoveService.Plan(device, partition.Offset / device.SectorSize, newOffset / device.SectorSize);
        });

        // Only a lettered volume gets locked and dismounted by the gate, and a mounted file system must not
        // change under the copy.
        if (journal.FileSystem.Length > 0 && partition.DriveLetter is null)
            throw new InvalidOperationException(CoreStrings.Format("MoveRefusedNoLetter", partition.PartitionNumber));

        journal.Disk = disk.ToIdentitySnapshot();
        journal.DriveLetter = partition.DriveLetter is { } letter ? char.ToUpperInvariant(letter) : null;
        return journal;
    }

    /// <summary>Runs a journal from <see cref="PlanAsync"/>, or the one an earlier move left behind.</summary>
    public static async Task RunAsync(
        DiskInfo disk, PartitionMoveJournal journal, IWmiDiskService wmiService, PartitionTableBackup backup,
        IProcessRunner runner, IActivityLog log, Action<long, long>? progress = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        var mismatch = "?";
        if (journal.Disk is null || !journal.Disk.Matches(disk, out mismatch))
            throw new InvalidOperationException(CoreStrings.Format("MoveResumeWrongDisk", disk.Number, mismatch));

        var store = JournalFor(disk.Number);
        using var awake = KeepAwakeScope.Begin($"moving a partition on Disk {disk.Number}", log);
        log.Log($"Partition move on Disk {disk.Number}: sectors {journal.OldStartLba} to {journal.NewStartLba}, " +
                $"{journal.SectorCount} sectors, {journal.ChunksDone} of {journal.ChunkCount} chunks already copied.");

        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(disk.Number, disk.ToIdentitySnapshot(), "partition move"),
            wmiService, backup, log,
            token => Task.Run(() =>
            {
                using var device = PhysicalDisk.Open(disk.Number, writable: true);
                PartitionMoveService.Run(device, journal, store.Save, progress, token);
                device.RefreshLayout();
            }, token),
            ct);

        store.Delete();
        log.Log($"Partition move on Disk {disk.Number} finished: the partition starts at sector {journal.NewStartLba}.");

        if (journal.DriveLetter is { } letter)
            await RestoreLetterAsync(disk.Number, journal, letter, wmiService, runner, log);
    }

    /// <summary>
    /// Windows keys an MBR volume's drive letter on the partition's offset, so after a move it may come
    /// back with another letter or none. A GPT volume is keyed on its partition GUID and keeps its letter.
    /// </summary>
    private static async Task RestoreLetterAsync(
        int diskNumber, PartitionMoveJournal journal, char letter, IWmiDiskService wmiService,
        IProcessRunner runner, IActivityLog log)
    {
        var offset = journal.NewStartLba * journal.SectorSize;
        PartitionInfo? moved = null;
        var deadline = DateTime.UtcNow + LetterWait;
        while (DateTime.UtcNow < deadline)
        {
            moved = (await wmiService.GetPartitionsAsync(diskNumber)).FirstOrDefault(p => p.Offset == offset);
            if (moved?.DriveLetter is not null)
                break;
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        if (moved is null || (moved.DriveLetter is { } current && char.ToUpperInvariant(current) == letter))
            return;

        if (!(await wmiService.GetAvailableLettersAsync()).Contains(letter))
        {
            log.Log($"Partition move: {letter}: is taken now, so the moved partition keeps the letter Windows gave it.");
            return;
        }

        var script = $"select disk {diskNumber}\nselect partition {moved.PartitionNumber}\n" +
                     (moved.DriveLetter is { } other ? $"remove letter={char.ToUpperInvariant(other)}\n" : "") +
                     $"assign letter={letter}";
        await runner.RunDiskpartAsync(script, log);
        log.Log($"Partition move: gave the moved partition its letter {letter}: back.");
    }
}
