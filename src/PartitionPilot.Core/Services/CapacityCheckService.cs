using System.Buffers.Binary;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;

namespace PartitionPilot;

public enum CapacityCheckStep
{
    Saving,
    Writing,
    Reading,
    Restoring
}

public sealed class CapacityCheckProgress
{
    public int Pass { get; init; }
    public CapacityCheckStep Step { get; init; }
    public int Done { get; init; }
    public int Total { get; init; }

    public double PercentComplete => Total > 0 ? Done * 100.0 / Total : 0;
}

/// <summary>What a capacity check found: the size the disk reports and how much of it really keeps data.</summary>
public sealed class CapacityCheckResult
{
    public long ReportedBytes { get; init; }

    /// <summary>The end of the highest tested block, below the first failure, that kept its marker.</summary>
    public long RealBytes { get; init; }

    /// <summary>The lowest tested offset that didn't keep its own data, or null when every block did.</summary>
    public long? FirstBadOffset { get; init; }

    public int BlocksTested { get; init; }
    public int Passes { get; init; }

    public bool Genuine => FirstBadOffset is null;

    public string Summary(int diskNumber) => Genuine
        ? CoreStrings.Format("CapacityCheckGenuine", diskNumber, SizeUtil.Format(ReportedBytes), BlocksTested)
        : CoreStrings.Format("CapacityCheckFake", diskNumber, SizeUtil.Format(ReportedBytes),
            SizeUtil.Format(RealBytes), BlocksTested);
}

/// <summary>The saved blocks couldn't all be put back. The recovery file still holds them.</summary>
public sealed class CapacityCheckRestoreException(string message, string? recoveryPath, Exception? inner = null)
    : IOException(message, inner)
{
    public string? RecoveryPath { get; } = recoveryPath;
}

/// <summary>
/// Finds out whether a USB stick or memory card really stores what it reports.
/// <para>
/// Fake-capacity flash reports a size it can't hold: writes past the real capacity are dropped, come back
/// as garbage, or land on top of earlier data because the controller ignores the high address bits. Filling
/// the drive would take hours, so this tests 576 evenly spaced 4 KB blocks (the approach ValiDrive uses),
/// plus one at every power-of-two offset, which is where a wrapping controller lands back on block 0.
/// </para>
/// <para>
/// Each pass saves the blocks' current contents (in memory and in a recovery file on this PC), writes a
/// marker unique to the run, the pass and the block into each one from the top of the disk down, reads
/// them all back in random order once every write is done (a fake drive's cache can't serve them that
/// way), and puts the saved contents back. Writing from the top down means that when two addresses share
/// one place in flash, the lower, real address is written last and keeps its marker while the higher one
/// loses it. Later passes narrow the gap between the last good block and the first bad one.
/// </para>
/// </summary>
public static class CapacityCheckService
{
    public const int BlockSize = 4096;
    public const int BlocksPerPass = 576;

    /// <summary>Refinement stops once the real capacity is known to within this many bytes.</summary>
    public const long RefineGapBytes = 1024 * 1024;

    public const int MaxPasses = 4;

    private const int ErrorAccessDenied = 5;
    private static readonly byte[] MarkerMagic = "PPCAPCHK"u8.ToArray();
    private static readonly byte[] RecoveryMagic = "PPCAPBAK"u8.ToArray();
    private const int RecoveryVersion = 1;

    /// <summary>
    /// The reason this disk can't be checked, or null when it can. Only USB disks and SD or MMC cards are
    /// checked: the test writes to the disk for a few seconds, and an internal disk has no business being
    /// a fake.
    /// </summary>
    public static string? GetRefusal(DiskInfo disk, IReadOnlyList<PartitionInfo> partitions)
    {
        ArgumentNullException.ThrowIfNull(disk);
        if (!FilesystemCapabilityService.IsRemovableBus(disk.BusType))
            return CoreStrings.Format("CapacityCheckNotRemovable", disk.Number,
                string.IsNullOrWhiteSpace(disk.BusType) ? "?" : disk.BusType);
        if (partitions.Any(p => p.IsBoot || p.IsSystem))
            return CoreStrings.Format("CapacityCheckRunsWindows", disk.Number);
        if (disk.Size < BlockSize)
            return CoreStrings.Format("CapacityCheckNoSize", disk.Number);
        return null;
    }

    /// <summary>
    /// Checks a disk through the destructive-operation gate (identity re-check, partition snapshot, volumes
    /// locked and dismounted), because the markers are written straight to the disk for a moment.
    /// </summary>
    public static async Task<CapacityCheckResult> CheckDiskAsync(
        DiskInfo disk, IWmiDiskService wmiService, PartitionTableBackup backup, IActivityLog log,
        IProgress<CapacityCheckProgress>? progress = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        if (GetRefusal(disk, await wmiService.GetPartitionsAsync(disk.Number)) is { } refusal)
            throw new InvalidOperationException(refusal);

        using var awake = KeepAwakeScope.Begin($"checking the capacity of Disk {disk.Number}", log);
        CapacityCheckResult? result = null;
        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(disk.Number, disk.ToIdentitySnapshot(), "capacity check"),
            wmiService, backup, log,
            token => Task.Run(() =>
            {
                using var device = PhysicalDisk.Open(disk.Number, writable: true);
                result = Check(device, log, progress, token, GetRecoveryPath(disk), disk.ToIdentitySnapshot());
                device.RefreshLayout();
            }, token),
            ct);
        return result!;
    }

    /// <summary>Writes the blocks saved in a recovery file back to the disk they came from.</summary>
    public static async Task<int> RestoreFromFileAsync(
        string path, DiskInfo disk, IWmiDiskService wmiService, PartitionTableBackup backup, IActivityLog log,
        CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        var (identity, blocks) = ReadRecoveryFile(path);
        if (identity is not null && !identity.Matches(disk, out var mismatch))
            throw new InvalidOperationException(CoreStrings.Format("CapacityRestoreWrongDisk", disk.Number, mismatch));

        await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(disk.Number, disk.ToIdentitySnapshot(), "capacity check restore"),
            wmiService, backup, log,
            token => Task.Run(() =>
            {
                using var device = PhysicalDisk.Open(disk.Number, writable: true);
                RestoreBlocks(device, blocks, log);
                device.RefreshLayout();
            }, token),
            ct);
        File.Delete(path);
        log.Log($"Capacity check: put {blocks.Count} saved block(s) back on Disk {disk.Number} from {path}.");
        return blocks.Count;
    }

    /// <summary>
    /// A new recovery file path in a folder only Administrators and SYSTEM can open, since the saved blocks
    /// are pieces of whatever files the stick holds.
    /// </summary>
    public static string GetRecoveryPath(DiskInfo disk)
    {
        // ProgramData even in portable mode: the folder needs NTFS permissions, which a portable copy on a
        // FAT32 or exFAT stick can't set.
        var folder = AdminOnlyDirectory.Ensure(Path.Combine(AppDataPaths.MachineRoot, "capacity-check"));
        return Path.Combine(folder, $"disk{disk.Number}-{DateTime.Now:yyyyMMdd-HHmmss}.bin");
    }

    /// <summary>
    /// Runs the check on an open device. <paramref name="recoveryPath"/>, when given, receives each pass's
    /// saved blocks before the first marker is written and is deleted once they're back.
    /// </summary>
    public static CapacityCheckResult Check(
        IRawDisk device, IActivityLog log, IProgress<CapacityCheckProgress>? progress, CancellationToken ct,
        string? recoveryPath = null, DiskIdentitySnapshot? identity = null, int? seed = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.SectorSize <= 0 || BlockSize % device.SectorSize != 0)
            throw new NotSupportedException(CoreStrings.Format("CapacityCheckSectorSize", device.SectorSize));

        var size = device.Length / BlockSize * BlockSize;
        var runId = RandomNumberGenerator.GetBytes(16);
        var random = seed is { } s ? new Random(s) : new Random();
        long? firstBad = null;
        long highestGoodEnd = 0;
        long rangeStart = 0, rangeEnd = size;
        var tested = 0;
        var pass = 0;

        while (true)
        {
            pass++;
            var offsets = PlanOffsets(rangeStart, rangeEnd, includePowersOfTwo: pass == 1);
            if (offsets.Count == 0)
                break;

            var good = RunPass(device, offsets, runId, pass, log, progress, ct, recoveryPath, identity, random);
            tested += offsets.Count;

            for (var i = 0; i < offsets.Count; i++)
            {
                if (!good[i] && (firstBad is null || offsets[i] < firstBad))
                {
                    firstBad = offsets[i];
                    break;
                }
            }

            var limit = firstBad ?? long.MaxValue;
            for (var i = 0; i < offsets.Count; i++)
            {
                if (good[i] && offsets[i] < limit)
                    highestGoodEnd = Math.Max(highestGoodEnd, offsets[i] + BlockSize);
            }

            log.Log($"Capacity check pass {pass}: {offsets.Count} block(s) between {SizeUtil.Format(rangeStart)} and " +
                    $"{SizeUtil.Format(rangeEnd)}, {good.Count(g => !g)} didn't keep their marker.");

            if (firstBad is not { } bad || bad - highestGoodEnd <= RefineGapBytes || pass >= MaxPasses)
                break;
            rangeStart = highestGoodEnd;
            rangeEnd = bad;
        }

        var result = new CapacityCheckResult
        {
            ReportedBytes = device.Length,
            RealBytes = firstBad is null ? device.Length : highestGoodEnd,
            FirstBadOffset = firstBad,
            BlocksTested = tested,
            Passes = pass
        };
        log.Log(firstBad is null
            ? $"Capacity check: all {tested} block(s) kept their data across {SizeUtil.Format(device.Length)}."
            : $"Capacity check: data is kept up to {SizeUtil.Format(result.RealBytes)} of the {SizeUtil.Format(device.Length)} reported; " +
              $"the first block that lost it is at byte {firstBad}.");
        return result;
    }

    /// <summary>
    /// Up to <see cref="BlocksPerPass"/> block offsets spread evenly from the first block of the range to its
    /// last, plus, on the first pass, every power-of-two offset inside it.
    /// </summary>
    internal static List<long> PlanOffsets(long start, long end, bool includePowersOfTwo)
    {
        var count = (end - start) / BlockSize;
        var offsets = new SortedSet<long>();
        if (count <= 0)
            return [];

        var n = (int)Math.Min(BlocksPerPass, count);
        for (var k = 0; k < n; k++)
        {
            var block = n == 1 ? 0 : (long)((Int128)(count - 1) * k / (n - 1));
            offsets.Add(start + block * BlockSize);
        }

        if (includePowersOfTwo)
        {
            for (long p = BlockSize; p > 0 && p < end; p <<= 1)
            {
                if (p >= start && p + BlockSize <= end)
                    offsets.Add(p);
            }
        }

        return [.. offsets];
    }

    private static bool[] RunPass(
        IRawDisk device, List<long> offsets, byte[] runId, int pass, IActivityLog log,
        IProgress<CapacityCheckProgress>? progress, CancellationToken ct,
        string? recoveryPath, DiskIdentitySnapshot? identity, Random random)
    {
        var n = offsets.Count;
        var total = n * 4;
        var done = 0;
        void Report(CapacityCheckStep step) =>
            progress?.Report(new CapacityCheckProgress { Pass = pass, Step = step, Done = ++done, Total = total });

        var buffer = new AlignedBuffer(BlockSize);
        var saved = new byte[n][];
        for (var i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                device.ReadAt(offsets[i], buffer.Span);
                saved[i] = buffer.Span.ToArray();
            }
            catch (Exception ex) when (ex is IOException or Win32Exception)
            {
                // A block that can't be read can't be put back either, so nothing is written to it.
                log.Log($"Capacity check: block at byte {offsets[i]} can't be read ({ex.Message}).");
            }
            Report(CapacityCheckStep.Saving);
        }

        var savedBlocks = Enumerable.Range(0, n)
            .Where(i => saved[i] is not null)
            .Select(i => new KeyValuePair<long, byte[]>(offsets[i], saved[i]))
            .ToList();
        if (recoveryPath is not null)
            WriteRecoveryFile(recoveryPath, identity, savedBlocks);

        var written = new bool[n];
        var writeFailed = new bool[n];
        var readAs = Enumerable.Repeat(-1, n).ToArray();
        var good = new bool[n];
        var completed = false;
        try
        {
            for (var i = n - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                if (saved[i] is null)
                {
                    Report(CapacityCheckStep.Writing);
                    continue;
                }

                FillMarker(buffer.Span, runId, pass, i, offsets[i]);
                written[i] = true;
                try
                {
                    device.WriteAt(offsets[i], buffer.Span);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorAccessDenied)
                {
                    // Windows refuses raw writes into a volume that is still mounted, which is what an
                    // unlettered partition is. Nothing about the flash can be learned from that.
                    throw new IOException(CoreStrings.Format("CapacityCheckWriteRefused", offsets[i]), ex);
                }
                catch (Exception ex) when (ex is IOException or Win32Exception)
                {
                    writeFailed[i] = true;
                    log.Log($"Capacity check: writing the block at byte {offsets[i]} failed ({ex.Message}).");
                }
                Report(CapacityCheckStep.Writing);
            }

            var order = Enumerable.Range(0, n).ToArray();
            random.Shuffle(order);
            foreach (var i in order)
            {
                ct.ThrowIfCancellationRequested();
                if (written[i])
                {
                    try
                    {
                        device.ReadAt(offsets[i], buffer.Span);
                        readAs[i] = IdentifyMarker(buffer.Span, runId, pass, offsets);
                    }
                    catch (Exception ex) when (ex is IOException or Win32Exception)
                    {
                        log.Log($"Capacity check: reading the block at byte {offsets[i]} back failed ({ex.Message}).");
                    }
                }
                Report(CapacityCheckStep.Reading);
            }

            completed = true;
        }
        finally
        {
            // Runs on cancellation and errors too: whatever was written is put back before anything else.
            // A block is good when it reads back its own marker; when two addresses share one place, the
            // higher one reads the lower one's marker, since the lower one was written last.
            for (var i = 0; i < n; i++)
                good[i] = readAs[i] == i && !writeFailed[i];
            PutBack(device, offsets, saved, written, good, completed, recoveryPath, log, () => Report(CapacityCheckStep.Restoring));
        }

        return good;
    }

    private static void PutBack(
        IRawDisk device, List<long> offsets, byte[][] saved, bool[] written, bool[] good, bool verify,
        string? recoveryPath, IActivityLog log, Action report)
    {
        var buffer = new AlignedBuffer(BlockSize);
        Exception? failure = null;
        long failedAt = 0;
        for (var i = 0; i < offsets.Count; i++)
        {
            if (written[i])
            {
                try
                {
                    saved[i].CopyTo(buffer.Span);
                    device.WriteAt(offsets[i], buffer.Span);
                }
                catch (Exception ex) when (ex is IOException or Win32Exception)
                {
                    if (failure is null) { failure = ex; failedAt = offsets[i]; }
                }
            }
            report();
        }

        // Every block that kept its marker is real storage, so it must read back exactly as it was. A block
        // that didn't may be one that returns garbage, which no write can change.
        if (failure is null && verify)
        {
            for (var i = 0; i < offsets.Count && failure is null; i++)
            {
                if (!written[i] || !good[i])
                    continue;
                try
                {
                    device.ReadAt(offsets[i], buffer.Span);
                    if (!buffer.Span.SequenceEqual(saved[i]))
                    {
                        failure = new IOException(CoreStrings.Format("CapacityCheckRestoreMismatch", offsets[i]));
                        failedAt = offsets[i];
                    }
                }
                catch (Exception ex) when (ex is IOException or Win32Exception)
                {
                    failure = ex;
                    failedAt = offsets[i];
                }
            }
        }

        if (failure is not null)
        {
            log.Log($"Capacity check: putting the saved blocks back failed at byte {failedAt}: {failure.Message}");
            throw new CapacityCheckRestoreException(
                CoreStrings.Format("CapacityCheckRestoreFailed", failedAt, failure.Message, recoveryPath ?? "-"),
                recoveryPath, failure);
        }

        if (recoveryPath is not null)
            File.Delete(recoveryPath);
    }

    private static void RestoreBlocks(IRawDisk device, IReadOnlyList<KeyValuePair<long, byte[]>> blocks, IActivityLog log)
    {
        var buffer = new AlignedBuffer(BlockSize);
        foreach (var (offset, data) in blocks)
        {
            data.CopyTo(buffer.Span);
            device.WriteAt(offset, buffer.Span);
        }
        foreach (var (offset, data) in blocks)
        {
            device.ReadAt(offset, buffer.Span);
            if (!buffer.Span.SequenceEqual(data))
                log.Log($"Capacity check restore: the block at byte {offset} reads back differently (a block past the real capacity can do that).");
        }
    }

    /// <summary>
    /// Header (magic, run, pass, block index, offset) followed by bytes from a generator seeded by all of
    /// them, so a drive that returns zeros, a fixed pattern or another block's data never matches.
    /// </summary>
    internal static void FillMarker(Span<byte> block, byte[] runId, int pass, int index, long offset)
    {
        MarkerMagic.CopyTo(block);
        runId.CopyTo(block[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(block[24..], pass);
        BinaryPrimitives.WriteInt32LittleEndian(block[28..], index);
        BinaryPrimitives.WriteInt64LittleEndian(block[32..], offset);

        var state = BinaryPrimitives.ReadUInt64LittleEndian(runId) ^ BinaryPrimitives.ReadUInt64LittleEndian(runId.AsSpan(8))
                    ^ ((ulong)offset * 0x9E3779B97F4A7C15UL) ^ ((ulong)pass << 48) ^ (uint)index;
        if (state == 0)
            state = 0x2545F4914F6CDD1DUL;
        for (var at = 40; at + 8 <= block.Length; at += 8)
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            BinaryPrimitives.WriteUInt64LittleEndian(block[at..], state);
        }
    }

    /// <summary>The index of the block whose marker this is, or -1 for anything else.</summary>
    private static int IdentifyMarker(ReadOnlySpan<byte> block, byte[] runId, int pass, List<long> offsets)
    {
        if (!block[..8].SequenceEqual(MarkerMagic) || !block.Slice(8, 16).SequenceEqual(runId) ||
            BinaryPrimitives.ReadInt32LittleEndian(block[24..]) != pass)
            return -1;

        var index = BinaryPrimitives.ReadInt32LittleEndian(block[28..]);
        if (index < 0 || index >= offsets.Count)
            return -1;

        Span<byte> expected = stackalloc byte[BlockSize];
        FillMarker(expected, runId, pass, index, offsets[index]);
        return block.SequenceEqual(expected) ? index : -1;
    }

    private static void WriteRecoveryFile(string path, DiskIdentitySnapshot? identity, List<KeyValuePair<long, byte[]>> blocks)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        using var writer = new BinaryWriter(stream);
        writer.Write(RecoveryMagic);
        writer.Write(RecoveryVersion);
        var json = identity is null ? [] : JsonSerializer.SerializeToUtf8Bytes(identity);
        writer.Write(json.Length);
        writer.Write(json);
        writer.Write(blocks.Count);
        foreach (var (offset, data) in blocks)
        {
            writer.Write(offset);
            writer.Write(data);
        }
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    internal static (DiskIdentitySnapshot? Identity, List<KeyValuePair<long, byte[]>> Blocks) ReadRecoveryFile(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (!reader.ReadBytes(RecoveryMagic.Length).AsSpan().SequenceEqual(RecoveryMagic) || reader.ReadInt32() != RecoveryVersion)
            throw new InvalidDataException(CoreStrings.Format("CapacityRestoreNotAFile", path));

        var jsonLength = reader.ReadInt32();
        var identity = jsonLength > 0
            ? JsonSerializer.Deserialize<DiskIdentitySnapshot>(reader.ReadBytes(jsonLength))
            : null;
        var count = reader.ReadInt32();
        if (count < 0 || count > BlocksPerPass * 2)
            throw new InvalidDataException(CoreStrings.Format("CapacityRestoreNotAFile", path));

        var blocks = new List<KeyValuePair<long, byte[]>>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = reader.ReadInt64();
            var data = reader.ReadBytes(BlockSize);
            if (offset < 0 || offset % BlockSize != 0 || data.Length != BlockSize)
                throw new InvalidDataException(CoreStrings.Format("CapacityRestoreNotAFile", path));
            blocks.Add(new(offset, data));
        }
        return (identity, blocks);
    }
}
