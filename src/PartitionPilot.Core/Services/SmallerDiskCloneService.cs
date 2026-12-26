using System.Globalization;
using System.Management;

namespace PartitionPilot;

/// <summary>How a partition gets onto the destination.</summary>
public enum CloneCopyMode
{
    /// <summary>Every sector, straight off the source disk: EFI, MSR, Recovery, other file systems.</summary>
    Whole,

    /// <summary>The clusters a VSS snapshot's bitmap marks as used: an NTFS volume that fits at its size.</summary>
    UsedClusters,

    /// <summary>File by file with wimlib onto a new, smaller NTFS volume: an NTFS volume that has to shrink.</summary>
    Files
}

/// <summary>One source partition in a smaller-disk clone, with where it lands.</summary>
/// <param name="EntryIndex">Its position in the source's GPT entry list, kept on the destination.</param>
/// <param name="HoldsWindows">It holds a Windows installation the clone should boot.</param>
public sealed record SmallerClonePart(
    int EntryIndex, GptPartitionEntry Entry, int PartitionNumber, char? DriveLetter, string FileSystem,
    string Label, long UsedBytes, bool HoldsWindows, ClonePartitionPlacement Placement)
{
    public bool IsLetteredNtfs => DriveLetter is not null && FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);

    public CloneCopyMode CopyMode =>
        !IsLetteredNtfs ? CloneCopyMode.Whole
        : Placement.Size < Placement.SourceSize ? CloneCopyMode.Files
        : CloneCopyMode.UsedClusters;

    public bool IsEfiSystemPartition => Entry.Type == SmallerDiskCloneService.EfiSystemPartitionType;

    public string Describe() => DriveLetter is { } letter
        ? $"partition {PartitionNumber} ({letter}:{(FileSystem.Length > 0 ? ", " + FileSystem : "")})"
        : $"partition {PartitionNumber}{(Entry.Name.Length > 0 ? $" ({Entry.Name})" : "")}";
}

/// <summary>A clone onto a smaller disk, planned and checked but not started.</summary>
public sealed record SmallerDiskClonePlan(
    DiskInfo Source, DiskInfo Destination, GptDiskLayout SourceLayout, int SectorSize,
    IReadOnlyList<SmallerClonePart> Parts);

/// <summary>What a partition's block copy reads: <paramref name="Bytes"/> from <paramref name="Offset"/> of
/// <paramref name="Disk"/>, only the clusters in <paramref name="Runs"/> plus the tail past the last whole one.</summary>
public sealed record SmallerCloneVolume(IRawDisk Disk, long Offset, long Bytes, IReadOnlyList<ClusterRun> Runs, int ClusterSize)
{
    public long BytesToCopy
    {
        get
        {
            var whole = Bytes / ClusterSize;
            var used = Runs.Sum(run => Math.Max(0, Math.Min(run.FirstCluster + run.Count, whole) - run.FirstCluster)) * ClusterSize;
            // The copier always copies the last sector (NTFS's backup boot sector), even inside a used cluster.
            return used + Bytes - Math.Min(whole * ClusterSize, Bytes - Disk.SectorSize);
        }
    }

    /// <summary>All of a partition, straight off the disk, in 1 MB steps.</summary>
    public static SmallerCloneVolume Whole(IRawDisk disk, long offset, long bytes) =>
        new(disk, offset, bytes, [new ClusterRun(0, bytes / SmallerDiskClonePlanner.Alignment)], (int)SmallerDiskClonePlanner.Alignment);
}

public sealed record SmallerDiskCloneResult(long BytesCopied, string SnapshotPath, string? BootFiles);

/// <summary>
/// Clones a GPT disk onto a smaller one without writing to the source. An NTFS volume that has to shrink
/// is copied file by file with wimlib from a VSS snapshot onto a new, smaller volume; one that fits is
/// copied by the used clusters of its snapshot; everything else (EFI, MSR, Recovery, other file systems) is
/// copied whole. The destination gets a new disk GUID and new partition GUIDs, so Windows keeps it online
/// next to the source, and when the source holds Windows, bcdboot rebuilds the clone's boot files for it.
/// </summary>
public static class SmallerDiskCloneService
{
    public static readonly Guid EfiSystemPartitionType = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    /// <summary>
    /// How much bigger than its used space a file-copied volume is planned: a tenth, plus 2 GB. Files
    /// Windows keeps compressed with CompactOS come out uncompressed, and the copy needs room to work in.
    /// </summary>
    internal static long FileCopyMinimum(long usedBytes) => usedBytes + usedBytes / 10 + 2L * 1024 * 1024 * 1024;

    /// <summary>Files in a volume's root that wimlib leaves out of a copy.</summary>
    internal static readonly string[] FilesLeftOut = ["pagefile.sys", "hiberfil.sys", "swapfile.sys"];

    /// <summary>
    /// The part of a volume's used space a file copy moves. Windows counts the page file, the hibernation
    /// file, the swap file and the shadow copy storage on the volume as used, and wimlib copies none of them;
    /// with System Restore and hibernation on, that's easily 10 to 30 GB the destination doesn't need.
    /// </summary>
    internal static long FileCopyBytes(long volumeUsed, long shadowStorage, IEnumerable<long> filesLeftOut) =>
        Math.Max(0, volumeUsed - shadowStorage - filesLeftOut.Sum());

    private static IEnumerable<long> LeftOutFileSizes(char letter)
    {
        foreach (var name in FilesLeftOut)
        {
            long size;
            try
            {
                // FileInfo reads the size from the directory when the file is in use, as these always are.
                var file = new FileInfo($@"{letter}:\{name}");
                size = file.Exists ? file.Length : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                size = 0;
            }

            yield return size;
        }
    }

    /// <summary>Shadow copy storage kept on the volume at <paramref name="letter"/>, or 0 when Windows won't say.</summary>
    private static long ShadowStorageOn(char letter)
    {
        try
        {
            using var volumes = new ManagementObjectSearcher($"SELECT DeviceID FROM Win32_Volume WHERE DriveLetter = '{letter}:'");
            var deviceId = volumes.Get().Cast<ManagementObject>().Select(volume => volume["DeviceID"] as string).FirstOrDefault();
            var start = deviceId?.IndexOf("Volume{", StringComparison.OrdinalIgnoreCase) ?? -1;
            if (start < 0)
                return 0;
            var volumeName = deviceId![start..].TrimEnd('\\');

            // DiffVolume is a WMI reference with every backslash doubled; the Volume{guid} part is enough.
            using var storage = new ManagementObjectSearcher("SELECT DiffVolume, UsedSpace FROM Win32_ShadowStorage");
            return storage.Get().Cast<ManagementObject>()
                .Where(area => (area["DiffVolume"] as string)?.Contains(volumeName, StringComparison.OrdinalIgnoreCase) == true)
                .Sum(area => Convert.ToInt64(area["UsedSpace"], CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // The plan then counts the storage as copied: a larger minimum, never a destination that's too small.
            return 0;
        }
    }

    public static async Task<SmallerDiskClonePlan> PlanAsync(DiskInfo source, DiskInfo destination, IWmiDiskService wmi)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(wmi);

        if (source.Number == destination.Number)
            throw new InvalidOperationException(CoreStrings.Get("CloneSameDisk"));
        if (source.IsPooled)
            throw new InvalidOperationException(CoreStrings.Get("CloneFromPooled"));
        if (destination.IsPooled)
            throw new InvalidOperationException(CoreStrings.Get("CloneToPooled"));
        if (source.LogicalSectorSize != destination.LogicalSectorSize)
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerSectorSize",
                source.Number, source.LogicalSectorSize, destination.Number, destination.LogicalSectorSize));

        var destinationPartitions = await wmi.GetPartitionsAsync(destination.Number);
        if (destinationPartitions.Any(partition => partition.IsBoot || partition.IsSystem))
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerDestinationWindows", destination.Number));

        var protectedTargets = await wmi.GetBitLockerProtectedTargetsAsync(source.Number);
        if (protectedTargets.Count > 0)
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerBitLocker", string.Join(", ", protectedTargets)));

        GptDiskLayout? layout;
        using (var disk = PhysicalDisk.Open(source.Number, writable: false))
            layout = GptLayout.Read(disk);
        if (layout is null)
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerNotGpt", source.Number));

        var sectorSize = source.LogicalSectorSize;
        var partitions = await wmi.GetPartitionsAsync(source.Number);
        var volumes = await wmi.GetVolumesAsync();
        WmiDiskService.EnrichPartitionsWithVolumes(partitions, volumes);

        var sources = new List<ClonePartitionSource>();
        var found = new List<(GptPartitionEntry Entry, PartitionInfo? Info, long Used, long FileCopy)>();
        for (var index = 0; index < layout.Entries.Count; index++)
        {
            var entry = layout.Entries[index];
            var info = partitions.FirstOrDefault(partition => partition.Offset == entry.FirstLba * sectorSize);
            var volume = info?.DriveLetter is { } letter ? volumes.FirstOrDefault(v => v.DriveLetter == letter) : null;
            var used = volume is { Size: > 0 } ? Math.Max(0, volume.Size - volume.SizeRemaining) : 0;
            var resizable = info is { DriveLetter: not null } && volume is { Size: > 0 }
                            && info.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
            var fileCopy = resizable
                ? FileCopyBytes(used, ShadowStorageOn(info!.DriveLetter!.Value), LeftOutFileSizes(info.DriveLetter.Value))
                : used;

            sources.Add(new ClonePartitionSource(index, entry.FirstLba * sectorSize, entry.SectorCount * sectorSize,
                resizable, resizable ? FileCopyMinimum(fileCopy) : 0));
            found.Add((entry, info, used, fileCopy));
        }

        var placements = SmallerDiskClonePlanner.Plan(sources, destination.Size, sectorSize);
        var parts = placements
            .Select(placement =>
            {
                var (entry, info, used, fileCopy) = found[placement.Number];
                var holdsWindows = info?.DriveLetter is { } letter && File.Exists($@"{letter}:\Windows\System32\winload.efi");
                var part = new SmallerClonePart(placement.Number, entry, info?.PartitionNumber ?? placement.Number + 1,
                    info?.DriveLetter, info?.FileSystem ?? "", info?.Label ?? "", used, holdsWindows, placement);
                // A file copy's progress counts what wimlib moves, not the space Windows reports as used.
                return part.CopyMode == CloneCopyMode.Files ? part with { UsedBytes = fileCopy } : part;
            })
            .ToList();

        return new SmallerDiskClonePlan(source, destination, layout, sectorSize, parts);
    }

    /// <summary>
    /// The destination's GPT: the source's entries in their order, at their new places, with a new disk GUID
    /// and new partition GUIDs. Two online disks with one GUID make Windows take the second offline.
    /// </summary>
    internal static GptDiskLayout DestinationLayout(
        GptDiskLayout source, IReadOnlyList<SmallerClonePart> parts, int sectorSize, Func<Guid> newGuid)
    {
        var entries = source.Entries.Select(entry => entry with { Unique = newGuid() }).ToArray();
        foreach (var part in parts)
        {
            var first = part.Placement.Offset / sectorSize;
            entries[part.EntryIndex] = entries[part.EntryIndex] with
            {
                FirstLba = first,
                LastLba = first + part.Placement.Size / sectorSize - 1
            };
        }

        return new GptDiskLayout(newGuid(), entries);
    }

    /// <summary>
    /// Block-copies the given partitions to their places on <paramref name="destination"/>, then writes the new
    /// GPT. The table goes last, so a copy that stops part way doesn't leave a disk that looks finished.
    /// </summary>
    internal static long Copy(
        IRawDisk destination, GptDiskLayout layout,
        IReadOnlyList<(SmallerClonePart Part, SmallerCloneVolume Volume)> copies,
        Action<long, long>? progress, CancellationToken cancellationToken)
    {
        foreach (var (part, volume) in copies)
        {
            if (volume.Bytes > part.Placement.Size)
                throw new InvalidOperationException(CoreStrings.Format("CloneSmallerDoesNotFit",
                    part.Describe(), SizeUtil.Format(volume.Bytes), SizeUtil.Format(part.Placement.Size)));
        }

        var total = copies.Sum(copy => copy.Volume.BytesToCopy);
        long done = 0;
        foreach (var (part, volume) in copies)
        {
            var before = done;
            done += AllocatedClusterCopier.Copy(
                volume.Disk, volume.Offset, destination, part.Placement.Offset,
                volume.Runs, volume.ClusterSize, volume.Bytes,
                progress is null ? null : (copied, _) => progress(before + copied, total),
                cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        GptLayout.Write(destination, layout);
        return done;
    }

    /// <summary>The NTFS cluster size from a boot sector, or 0 when it isn't one.</summary>
    internal static int NtfsClusterSize(ReadOnlySpan<byte> bootSector)
    {
        if (bootSector.Length < 512 || !bootSector.Slice(3, 8).SequenceEqual("NTFS    "u8))
            return 0;

        int bytesPerSector = BitConverter.ToUInt16(bootSector[0x0B..]);
        int sectorsPerCluster = bootSector[0x0D];
        if (sectorsPerCluster > 0x80)
            sectorsPerCluster = 1 << (256 - sectorsPerCluster);
        return bytesPerSector is >= 512 and <= 4096 && sectorsPerCluster is > 0 and <= 65536
            ? bytesPerSector * sectorsPerCluster
            : 0;
    }

    public static async Task<SmallerDiskCloneResult> RunAsync(
        SmallerDiskClonePlan plan, IWmiDiskService wmi, PartitionTableBackup backup, IProcessRunner runner,
        IShadowCopyProvider shadowCopies, IActivityLog log, Action<string>? status = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        SimulationGuard.ThrowIfActive();
        var source = plan.Source;
        var destinationNumber = plan.Destination.Number;
        var sectorSize = plan.SectorSize;

        await source.ToIdentitySnapshot().VerifyCurrentAsync(wmi);
        // Before anything is written: a missing or changed wimlib stops the clone here, not half way.
        var wimlib = plan.Parts.Any(part => part.CopyMode == CloneCopyMode.Files) ? WimlibTool.Locate() : null;

        using var keepAwake = KeepAwakeScope.Begin($"cloning Disk {source.Number} onto Disk {destinationNumber}", log);
        var snapshots = new List<VssSnapshot>();
        var opened = new List<IDisposable>();
        try
        {
            var sourceDisk = PhysicalDisk.Open(source.Number, writable: false);
            opened.Add(sourceDisk);

            var copies = new List<(SmallerClonePart, SmallerCloneVolume)>();
            foreach (var part in plan.Parts.Where(part => part.CopyMode != CloneCopyMode.Files))
            {
                ct.ThrowIfCancellationRequested();
                var bytes = part.Placement.SourceSize;
                if (part.CopyMode == CloneCopyMode.UsedClusters)
                {
                    var snapshot = await VssSnapshotService.CreateSnapshotAsync(part.DriveLetter!.Value, shadowCopies, log, ct);
                    snapshots.Add(snapshot);
                    var shadow = PhysicalDisk.OpenShadowCopy(snapshot.ShadowCopyPath, bytes, sectorSize);
                    opened.Add(shadow);
                    copies.Add((part, ShadowCopyVolume(shadow, Math.Min(bytes, shadow.Length), part, log)));
                }
                else
                {
                    if (part.DriveLetter is { } letter)
                        opened.Add(VolumeLockService.RequireLock(letter, log));
                    copies.Add((part, SmallerCloneVolume.Whole(sourceDisk, part.Placement.SourceOffset, bytes)));
                }
            }

            var layout = DestinationLayout(plan.SourceLayout, plan.Parts, sectorSize, Guid.NewGuid);
            long copied = 0;
            string? bootFiles = null;
            var outcome = await DestructiveOperationService.RunAsync(
                new DestructiveOperationRequest(destinationNumber, plan.Destination.ToIdentitySnapshot(),
                    $"smaller-disk clone from Disk {source.Number}"),
                wmi, backup, log,
                async token =>
                {
                    status?.Invoke("Copying partitions...");
                    await Task.Run(() =>
                    {
                        using var destination = PhysicalDisk.Open(destinationNumber, writable: true);
                        copied = Copy(destination, layout, copies,
                            status is null ? null : (done, total) => Report(status, "Copying partitions", done, total), token);
                        destination.RefreshLayout();
                    }, token);

                    // The block copies are done with their snapshots; the file copies take their own.
                    foreach (var snapshot in snapshots)
                        await snapshot.DisposeAsync();
                    snapshots.Clear();

                    await using var cleanup = new OperationCleanupScope(log);
                    var letters = new Dictionary<int, char>();
                    foreach (var part in plan.Parts.Where(part => part.CopyMode == CloneCopyMode.Files || part.HoldsWindows))
                    {
                        var number = await WaitForPartitionAsync(wmi, destinationNumber, part.Placement.Offset, log, token);
                        if (part.CopyMode == CloneCopyMode.Files)
                        {
                            await runner.RunPowerShellAsync(
                                $"Format-Volume -Partition (Get-Partition -DiskNumber {destinationNumber} -PartitionNumber {number}) " +
                                $"-FileSystem NTFS -NewFileSystemLabel {ProcessRunner.EscapePowerShellString(part.Label)} " +
                                "-Confirm:$false -Force -ErrorAction Stop | Out-Null",
                                log, token);
                        }

                        var letter = await MountAsync(runner, wmi, destinationNumber, number, cleanup, log, token);
                        letters[part.EntryIndex] = letter;
                        if (part.CopyMode == CloneCopyMode.Files)
                        {
                            var used = part.UsedBytes;
                            // A pipable WIM needs every file's hash before its first byte, so wimlib reads the
                            // whole volume once with nothing to show for it; say so instead of sitting at 0%.
                            status?.Invoke($"Checking the files of {part.DriveLetter}: first. The copy shows no progress until wimlib has read every file once.");
                            copied += await WimlibTool.StreamVolumeAsync(wimlib!, part.DriveLetter!.Value, letter, log,
                                status is null ? null : done => Report(status, $"Copying the files of {part.DriveLetter}:", done, used),
                                token);
                        }
                    }

                    if (plan.Parts.FirstOrDefault(part => part.HoldsWindows) is { } windows
                        && plan.Parts.Any(part => part.IsEfiSystemPartition))
                    {
                        status?.Invoke("Writing the clone's boot files...");
                        var repair = await BootRepairService.RunAsync(runner, letters[windows.EntryIndex], null, cleanup, log, token);
                        bootFiles = repair.BcdbootArguments;
                        await RemapSystemDriveAsync(runner, OfflineSystemHiveReader.Default, letters[windows.EntryIndex],
                            windows.Entry.Unique, layout.Entries[windows.EntryIndex].Unique, log, token);
                    }
                },
                ct);

            log.Log($"Smaller-disk clone finished: {SizeUtil.Format(copied)} copied from Disk {source.Number} to Disk {destinationNumber}.");
            return new SmallerDiskCloneResult(copied, outcome.SnapshotPath, bootFiles);
        }
        finally
        {
            foreach (var item in opened.AsEnumerable().Reverse())
                item.Dispose();
            foreach (var snapshot in snapshots)
                await snapshot.DisposeAsync();
        }
    }

    /// <summary>
    /// The copy's MountedDevices still gives C: to the source's Windows partition, whose GUID the copy doesn't
    /// have, so Windows started from the copy would put its own volume on another letter. When the value names
    /// that partition it's rewritten for the copy's partition (what the boot audit's StaleSystemDriveMapping fix
    /// does); any other value is left alone. Returns whether it was rewritten.
    /// </summary>
    internal static async Task<bool> RemapSystemDriveAsync(IProcessRunner runner, IOfflineSystemHiveReader hiveReader,
        char copyWindows, Guid sourcePartition, Guid copyPartition, IActivityLog log, CancellationToken ct)
    {
        byte[] GptMapping(Guid partition) => [.. "DMIO:ID:"u8, .. partition.ToByteArray()];

        var mapping = hiveReader.Read(copyWindows, [], log).SystemDriveMapping;
        if (mapping is null || !mapping.AsSpan().SequenceEqual(GptMapping(sourcePartition)))
        {
            log.Log($"The copy's C: mapping doesn't name the source partition ({(mapping is null ? "none" : MountedDeviceValue.Describe(mapping, english: true))}); left as it is.");
            return false;
        }

        var hive = $@"{char.ToUpperInvariant(copyWindows)}:\Windows\System32\config\SYSTEM";
        var mount = @"HKLM\PP_CLONE_" + Guid.NewGuid().ToString("N")[..12];
        await runner.RunExeAsync("reg", $"load {mount} {hive}", log, false, ct);
        try
        {
            await runner.RunExeAsync("reg",
                $@"add {mount}\MountedDevices /v \DosDevices\C: /t REG_BINARY /d {Convert.ToHexString(GptMapping(copyPartition))} /f",
                log, false, ct);
        }
        finally
        {
            await runner.RunExeAsync("reg", $"unload {mount}", log, false, CancellationToken.None);
        }
        log.Log($"The copy's C: now maps to its own partition {copyPartition:B} instead of {sourcePartition:B}.");
        return true;
    }

    private static void Report(Action<string> status, string what, long done, long total) =>
        status(total > 0
            ? $"{what}: {SizeUtil.Format(done)} of about {SizeUtil.Format(total)} ({Math.Min(100, done * 100.0 / total):F0}%)"
            : $"{what}: {SizeUtil.Format(done)}");

    /// <summary>The destination partition at <paramref name="offset"/> once Windows lists it after the new table.</summary>
    private static async Task<int> WaitForPartitionAsync(
        IWmiDiskService wmi, int disk, long offset, IActivityLog log, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var partition = (await wmi.GetPartitionsAsync(disk)).FirstOrDefault(p => p.Offset == offset);
            if (partition is not null)
                return partition.PartitionNumber;
            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        log.Log($"No partition at offset {offset} on Disk {disk} after 30 seconds.");
        throw new InvalidOperationException(CoreStrings.Format("CloneSmallerNoPartition", SizeUtil.Format(offset), disk));
    }

    /// <summary>A temporary drive letter for a destination partition, removed again when <paramref name="cleanup"/> ends.</summary>
    private static async Task<char> MountAsync(
        IProcessRunner runner, IWmiDiskService wmi, int disk, int partition, OperationCleanupScope cleanup,
        IActivityLog log, CancellationToken ct)
    {
        var current = (await wmi.GetPartitionsAsync(disk)).FirstOrDefault(p => p.PartitionNumber == partition)?.DriveLetter;
        if (current is { } existing)
            return existing;

        var free = await wmi.GetAvailableLettersAsync();
        if (free.Count == 0)
            throw new InvalidOperationException(CoreStrings.Get("CloneSmallerNoLetter"));
        var letter = free.Max();
        await runner.RunDiskpartAsync($"select disk {disk}\nselect partition {partition}\nassign letter={letter}\n", log, ct);
        cleanup.Register(
            $"Remove temporary letter {letter}: from Disk {disk} partition {partition}",
            () => runner.RunDiskpartAsync($"select disk {disk}\nselect partition {partition}\nremove letter={letter}\n", log),
            string.Format(CultureInfo.InvariantCulture, "Run diskpart: select disk {0}, select partition {1}, remove letter={2}.", disk, partition, letter));
        return letter;
    }

    private static SmallerCloneVolume ShadowCopyVolume(PhysicalDisk shadow, long bytes, SmallerClonePart part, IActivityLog log)
    {
        var boot = new AlignedBuffer(Math.Max(shadow.SectorSize, 512));
        shadow.ReadAt(0, boot.Span);
        var clusterSize = NtfsClusterSize(boot.Span);
        if (clusterSize == 0 || clusterSize % shadow.SectorSize != 0)
        {
            log.Log($"The shadow copy of {part.Describe()} has no readable NTFS boot sector, so all of it is copied.");
            return SmallerCloneVolume.Whole(shadow, 0, bytes);
        }

        try
        {
            var bitmap = shadow.ReadVolumeBitmap(out var clusterCount);
            var runs = AllocatedClusterCopier.RunsFromBitmap(bitmap, clusterCount);
            var volume = new SmallerCloneVolume(shadow, 0, bytes, runs, clusterSize);
            log.Log($"{part.Describe()}: {SizeUtil.Format(volume.BytesToCopy)} in use of {SizeUtil.Format(bytes)}.");
            return volume;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            log.Log($"Couldn't read the cluster bitmap of {part.Describe()} ({ex.Message}), so all of it is copied.");
            return SmallerCloneVolume.Whole(shadow, 0, bytes);
        }
    }
}
