using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace PartitionPilot;

public enum RecoveryScanMode
{
    Fast,
    Deep
}

public sealed class RecoveryScanOptions
{
    public RecoveryScanMode Mode { get; init; } = RecoveryScanMode.Fast;
    public string? ResumeStatePath { get; init; }
    public long CheckpointIntervalBytes { get; init; } = 1L * 1024 * 1024 * 1024;
}

public class CandidatePartition
{
    public long Offset { get; set; }
    public long EstimatedSize { get; set; }
    public string FileSystem { get; set; } = "Unknown";
    public string SignatureType { get; set; } = "";
    public string Details { get; set; } = "";
    public double Confidence { get; set; }

    public string OffsetText => SizeUtil.Format(Offset);
    public string SizeText => EstimatedSize > 0 ? SizeUtil.Format(EstimatedSize) : "Unknown";
    public string ConfidenceText => $"{Confidence:F0}%";
}

public class RecoveryScanResult
{
    public int DiskNumber { get; set; }
    public long DiskSize { get; set; }
    public string ScanMode { get; set; } = RecoveryScanMode.Fast.ToString();
    public long CheckedOffsetCount { get; set; }
    public long CoverageBytes { get; set; }
    public double CoveragePercent => DiskSize > 0 ? Math.Min(100, (double)CoverageBytes / DiskSize * 100) : 0;
    public long LastScannedOffset { get; set; }
    public bool IsComplete { get; set; } = true;
    public string? ResumeStatePath { get; set; }
    public int CandidateCount { get; set; }
    public List<CandidatePartition> Candidates { get; set; } = new();
    public DateTimeOffset ScannedAt { get; set; }
    public TimeSpan Duration { get; set; }
}

public static class PartitionRecoveryScanner
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x01;
    private const uint FILE_SHARE_WRITE = 0x02;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    private const int SECTOR_SIZE = 512;
    private const int BUFFER_SIZE = 4096;
    private const long MiB = 1024L * 1024;
    private const long GiB = 1024L * MiB;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle hFile, byte[] lpBuffer, int nNumberOfBytesToRead,
        out int lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(
        SafeFileHandle hFile, long liDistanceToMove, out long lpNewFilePointer, uint dwMoveMethod);

    private static readonly byte[] NtfsSignature = "NTFS    "u8.ToArray();
    private static readonly byte[] Fat32Signature = "FAT32   "u8.ToArray();
    private static readonly byte[] Fat16Signature = "FAT16   "u8.ToArray();
    private static readonly byte[] Fat12Signature = "FAT12   "u8.ToArray();
    private static readonly byte[] ExfatSignature = "EXFAT   "u8.ToArray();
    private static readonly byte[] RefsMagic = [0x52, 0x65, 0x46, 0x53];
    private static readonly byte[] Ext2Magic = [0x53, 0xEF];
    private static readonly byte[] XfsMagic = "XFSB"u8.ToArray();
    private static readonly byte[] BtrfsMagic = "_BHRfS_M"u8.ToArray();
    private static readonly byte[] HfsPlusMagic = [0x48, 0x2B];
    private static readonly byte[] HfsxMagic = [0x48, 0x58];
    private static readonly byte[] ApfsNxMagic = "NXSB"u8.ToArray();
    private static readonly byte[] SwapMagic = "SWAPSPACE2"u8.ToArray();
    private static readonly byte[] BitLockerSignature = "-FVE-FS-"u8.ToArray();
    private static readonly byte[] BitLockerToGoSignature = "MSWIN4.1"u8.ToArray();
    private static readonly byte[] BitLockerGuid = new Guid("4967d63b-2e29-4ad8-8399-f6a339e3d001").ToByteArray();
    private static readonly byte[] MftRecordMagic = "FILE"u8.ToArray();

    /// <summary>Reads up to <paramref name="length"/> bytes at a sector-aligned offset into the start of <paramref name="buffer"/>.</summary>
    internal delegate bool SectorReader(long offset, byte[] buffer, int length, out int bytesRead);

    public static Task<RecoveryScanResult> ScanAsync(int diskNumber, long diskSize,
        IActivityLog log, IProgress<double>? progress = null, CancellationToken ct = default) =>
        ScanAsync(diskNumber, diskSize, log, new RecoveryScanOptions(), progress, ct);

    public static async Task<RecoveryScanResult> ScanAsync(int diskNumber, long diskSize,
        IActivityLog log, RecoveryScanOptions? options, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        using var awake = KeepAwakeScope.Begin($"scanning Disk {diskNumber} for lost partitions", log);
        options ??= new RecoveryScanOptions();
        var statePath = options.Mode == RecoveryScanMode.Deep
            ? ResolveResumeStatePath(diskNumber, options.ResumeStatePath)
            : options.ResumeStatePath;

        log.Log($"Starting read-only {options.Mode.ToString().ToLowerInvariant()} partition recovery scan on disk {diskNumber} ({SizeUtil.Format(diskSize)})...");

        var result = new RecoveryScanResult
        {
            DiskNumber = diskNumber,
            DiskSize = diskSize,
            ScanMode = options.Mode.ToString(),
            ResumeStatePath = statePath,
            ScannedAt = DateTimeOffset.UtcNow
        };

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var work = await Task.Run(() => ScanDisk(diskNumber, diskSize, log, options, statePath, progress, ct), ct);

        sw.Stop();
        result.Duration = sw.Elapsed;
        result.Candidates = work.Candidates;
        result.CandidateCount = work.Candidates.Count;
        result.CheckedOffsetCount = work.CheckedOffsetCount;
        result.CoverageBytes = work.CoverageBytes;
        result.LastScannedOffset = work.LastScannedOffset;
        result.IsComplete = work.IsComplete;

        if (work.IsComplete && options.Mode == RecoveryScanMode.Deep && !string.IsNullOrWhiteSpace(statePath) && File.Exists(statePath))
        {
            File.Delete(statePath);
            log.Log($"Removed completed recovery scan resume state: {statePath}");
        }

        log.Log($"Recovery scan complete: found {result.CandidateCount} candidate(s), checked {result.CheckedOffsetCount:N0} offset(s), coverage {result.CoveragePercent:F2}% in {sw.Elapsed.TotalSeconds:F1}s.");
        return result;
    }

    public static string GetDefaultResumeStatePath(int diskNumber, string? exeDirectory = null) =>
        Path.Combine(AppDataPaths.Folder("recovery", exeDirectory), $"recovery-scan-disk{diskNumber}.json");

    /// <summary>
    /// Whether a deep scan of this disk would carry on from a saved state: one for a disk of the same size that
    /// stopped before the end. The start-of-disk check runs when the scan does.
    /// </summary>
    public static bool HasResumeState(int diskNumber, long diskSize, string? statePath = null)
    {
        var path = ResolveResumeStatePath(diskNumber, statePath);
        try
        {
            if (!File.Exists(path))
                return false;
            var state = JsonSerializer.Deserialize<RecoveryScanResumeState>(File.ReadAllText(path), JsonOpts);
            return state is not null && state.DiskNumber == diskNumber && state.DiskSize == diskSize &&
                   state.NextOffset > 0 && state.NextOffset < diskSize;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    public static IReadOnlyList<long> BuildFastProbeOffsets(long diskSize)
    {
        var offsets = new List<long>();
        var seen = new HashSet<long>();

        void Add(long offset)
        {
            offset = AlignDownToSector(offset);
            if (offset < 0 || offset >= diskSize)
                return;

            if (seen.Add(offset))
                offsets.Add(offset);
        }

        Add(0);
        Add(63L * SECTOR_SIZE);
        Add(128L * SECTOR_SIZE);
        Add(MiB);
        Add(16L * MiB);
        Add(32L * MiB);
        Add(64L * MiB);
        Add(128L * MiB);
        Add(256L * MiB);
        Add(512L * MiB);
        Add(GiB);

        for (long offset = MiB; offset > 0 && offset < diskSize; offset += MiB)
            Add(offset);

        offsets.Sort();
        return offsets;
    }

    public static List<CandidatePartition> CoalesceCandidates(IEnumerable<CandidatePartition> candidates) =>
        candidates
            .GroupBy(c => (c.Offset, FileSystem: c.FileSystem.ToUpperInvariant()))
            .Select(group => group
                .OrderByDescending(c => c.Confidence)
                .ThenByDescending(c => c.EstimatedSize)
                .First())
            .OrderBy(c => c.Offset)
            .ThenBy(c => c.FileSystem, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static CandidatePartition? DetectCandidate(byte[] buffer, long offset) => CheckSignatures(buffer, offset);

    private static ScanWorkResult ScanDisk(int diskNumber, long diskSize, IActivityLog log,
        RecoveryScanOptions options, string? statePath, IProgress<double>? progress, CancellationToken ct) =>
        ReadDisk(diskNumber, read => Scan(read, diskNumber, diskSize, log, options, statePath, progress, ct));

    /// <summary>Opens the disk read-only for the length of <paramref name="body"/>.</summary>
    internal static T ReadDisk<T>(int diskNumber, Func<SectorReader, T> body)
    {
        SimulationGuard.ThrowIfActive();
        var path = $"\\\\.\\PhysicalDrive{diskNumber}";
        using var handle = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_NO_BUFFERING, IntPtr.Zero);

        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), CoreStrings.Format("RecoveryCannotOpenDisk", diskNumber));

        bool Read(long offset, byte[] buffer, int length, out int bytesRead) => TryReadAt(handle, offset, buffer, length, out bytesRead);
        return body(Read);
    }

    /// <summary>
    /// Reads a disk image held in memory the way a disk is read: a read that runs past the last sector fails
    /// outright, as ReadFile does on a physical drive, rather than returning the bytes that are left.
    /// </summary>
    internal static SectorReader ImageReader(byte[] image) =>
        (long offset, byte[] buffer, int length, out int bytesRead) =>
        {
            Array.Clear(buffer);
            bytesRead = 0;
            if (offset < 0 || length <= 0 || offset + length > image.LongLength)
                return false;
            Array.Copy(image, offset, buffer, 0, length);
            bytesRead = length;
            return true;
        };

    /// <summary>
    /// Cuts every read off at the end of the disk. A physical drive fails a read that crosses its last sector, so
    /// without this the deep scan's final reads failed and every deep scan ended as a partial one.
    /// </summary>
    internal static SectorReader ClampToDisk(SectorReader read, long diskSize) =>
        (long offset, byte[] buffer, int length, out int bytesRead) =>
        {
            if (offset < 0 || offset >= diskSize)
            {
                Array.Clear(buffer);
                bytesRead = 0;
                return false;
            }
            return read(offset, buffer, (int)Math.Min(length, diskSize - offset), out bytesRead);
        };

    private static ScanWorkResult Scan(SectorReader read, int diskNumber, long diskSize, IActivityLog log,
        RecoveryScanOptions options, string? statePath, IProgress<double>? progress, CancellationToken ct)
    {
        var clamped = ClampToDisk(read, diskSize);
        return options.Mode == RecoveryScanMode.Deep
            ? ScanDeep(clamped, diskNumber, diskSize, log, options, statePath, progress, ct)
            : ScanFast(clamped, diskSize, log, progress, ct);
    }

    /// <summary>Scans a disk image held in memory, the same way a disk is scanned. No resume state is kept.</summary>
    internal static List<CandidatePartition> ScanImage(byte[] image, RecoveryScanMode mode, IActivityLog log) =>
        ScanImageWork(image, mode, log).Candidates;

    /// <summary>Scans a disk image held in memory; a deep scan keeps resume state only when <paramref name="statePath"/> is given.</summary>
    internal static ScanWorkResult ScanImageWork(byte[] image, RecoveryScanMode mode, IActivityLog log, string? statePath = null) =>
        Scan(ImageReader(image), 0, image.LongLength, log, new RecoveryScanOptions { Mode = mode }, statePath, null, CancellationToken.None);

    /// <summary>
    /// A hash of the disk's first 16 KB: the boot sector, the GPT header and the first partition entries. A saved deep
    /// scan is only resumed when these still match, so a disk that was wiped, repartitioned or swapped since starts over.
    /// </summary>
    internal static string DiskFingerprint(SectorReader read)
    {
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[BUFFER_SIZE];
        for (long offset = 0; offset < 4 * BUFFER_SIZE; offset += BUFFER_SIZE)
        {
            if (!read(offset, buffer, BUFFER_SIZE, out var bytesRead) || bytesRead <= 0)
                break;
            sha.AppendData(buffer, 0, bytesRead);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static ScanWorkResult ScanFast(SectorReader read, long diskSize,
        IActivityLog log, IProgress<double>? progress, CancellationToken ct)
    {
        var offsets = BuildFastProbeOffsets(diskSize);
        var candidates = new List<CandidatePartition>();
        var buffer = new byte[BUFFER_SIZE];
        // Volumes usually end on a 1 MiB boundary, and NTFS keeps a copy of its boot sector in the last sector.
        // Reading from 4 KB before each probe sees that sector in the same read.
        var wide = new byte[2 * BUFFER_SIZE];
        long checkedOffsets = 0;
        long lastScannedOffset = 0;

        for (int i = 0; i < offsets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = offsets[i];
            lastScannedOffset = offset;

            if (offset >= BUFFER_SIZE && offset % MiB == 0)
            {
                if (read(offset - BUFFER_SIZE, wide, wide.Length, out var wideRead) && wideRead >= BUFFER_SIZE + SECTOR_SIZE)
                {
                    checkedOffsets++;
                    if (DetectNtfsBackup(wide.AsSpan(BUFFER_SIZE - SECTOR_SIZE, SECTOR_SIZE), offset - SECTOR_SIZE) is { } backup)
                        AddCandidate(candidates, backup, log);
                    Array.Copy(wide, BUFFER_SIZE, buffer, 0, BUFFER_SIZE);
                    AddCandidateIfFound(candidates, buffer, offset, log);
                }
            }
            else if (read(offset, buffer, BUFFER_SIZE, out var bytesRead) && bytesRead >= SECTOR_SIZE)
            {
                checkedOffsets++;
                AddCandidateIfFound(candidates, buffer, offset, log);
            }

            if (i % 2048 == 0)
                progress?.Report(offsets.Count > 0 ? (double)(i + 1) / offsets.Count * 100 : 100);
        }

        progress?.Report(100);
        return new ScanWorkResult
        {
            Candidates = ResolveCandidates(candidates, read, diskSize, log),
            CheckedOffsetCount = checkedOffsets,
            CoverageBytes = Math.Min(diskSize, checkedOffsets * SECTOR_SIZE),
            LastScannedOffset = lastScannedOffset,
            IsComplete = true
        };
    }

    private static ScanWorkResult ScanDeep(SectorReader read, int diskNumber, long diskSize,
        IActivityLog log, RecoveryScanOptions options, string? statePath, IProgress<double>? progress, CancellationToken ct)
    {
        var fingerprint = string.IsNullOrWhiteSpace(statePath) ? null : DiskFingerprint(read);
        var state = LoadResumeState(statePath, diskNumber, diskSize, fingerprint, log);
        var candidates = state?.Candidates ?? new List<CandidatePartition>();
        var buffer = new byte[BUFFER_SIZE];
        var offset = Math.Max(0, state?.NextOffset ?? 0);
        var checkedOffsets = state?.CheckedOffsetCount ?? 0;
        var lastCheckpointOffset = offset;
        var checkpointInterval = Math.Max(SECTOR_SIZE, options.CheckpointIntervalBytes);
        long lastScannedOffset = offset;

        if (state is not null)
            log.Log($"Resuming deep recovery scan from {SizeUtil.Format(offset)} using {statePath}");

        try
        {
            while (offset < diskSize)
            {
                ct.ThrowIfCancellationRequested();
                lastScannedOffset = offset;

                if (!read(offset, buffer, BUFFER_SIZE, out var bytesRead) || bytesRead < SECTOR_SIZE)
                {
                    log.Log($"Read stopped at {SizeUtil.Format(offset)}; resume state saved for follow-up.");
                    SaveResumeState(statePath, diskNumber, diskSize, fingerprint, offset, checkedOffsets, candidates);
                    return new ScanWorkResult
                    {
                        Candidates = ResolveCandidates(candidates, read, diskSize, log),
                        CheckedOffsetCount = checkedOffsets,
                        CoverageBytes = Math.Min(diskSize, offset),
                        LastScannedOffset = lastScannedOffset,
                        IsComplete = false
                    };
                }

                checkedOffsets++;
                AddCandidateIfFound(candidates, buffer, offset, log);

                offset += SECTOR_SIZE;

                if (offset - lastCheckpointOffset >= checkpointInterval)
                {
                    progress?.Report((double)offset / diskSize * 100);
                    SaveResumeState(statePath, diskNumber, diskSize, fingerprint, offset, checkedOffsets, candidates);
                    lastCheckpointOffset = offset;
                }
            }
        }
        catch (OperationCanceledException)
        {
            SaveResumeState(statePath, diskNumber, diskSize, fingerprint, offset, checkedOffsets, candidates);
            throw;
        }

        progress?.Report(100);
        return new ScanWorkResult
        {
            Candidates = ResolveCandidates(candidates, read, diskSize, log),
            CheckedOffsetCount = checkedOffsets,
            CoverageBytes = diskSize,
            LastScannedOffset = Math.Max(0, diskSize - SECTOR_SIZE),
            IsComplete = true
        };
    }

    private static bool TryReadAt(SafeFileHandle handle, long offset, byte[] buffer, int length, out int bytesRead)
    {
        Array.Clear(buffer);
        bytesRead = 0;

        return SetFilePointerEx(handle, offset, out _, 0) &&
               ReadFile(handle, buffer, length, out bytesRead, IntPtr.Zero);
    }

    private static void AddCandidateIfFound(List<CandidatePartition> candidates, byte[] buffer, long offset, IActivityLog log)
    {
        if (CheckSignatures(buffer, offset) is { } candidate)
            AddCandidate(candidates, candidate, log);
    }

    private static void AddCandidate(List<CandidatePartition> candidates, CandidatePartition candidate, IActivityLog log)
    {
        candidates.Add(candidate);
        log.Log($"  Found {candidate.FileSystem} signature at offset {SizeUtil.Format(candidate.Offset)} ({candidate.Confidence:F0}% confidence)");
    }

    /// <summary>An NTFS boot sector in a sector checked only as a possible backup copy; other file systems are ignored there.</summary>
    private static CandidatePartition? DetectNtfsBackup(ReadOnlySpan<byte> sector, long offset)
    {
        var buffer = new byte[BUFFER_SIZE];
        sector.CopyTo(buffer);
        return CheckSignatures(buffer, offset) is { FileSystem: "NTFS" } candidate ? candidate : null;
    }

    /// <summary>
    /// The finishing pass over what the scan found, with reads it couldn't do while matching single sectors:
    /// a BitLocker volume's size from its metadata block, and NTFS boot sectors sorted into volumes and the
    /// backup copies NTFS keeps in each volume's last sector.
    /// </summary>
    internal static List<CandidatePartition> ResolveCandidates(List<CandidatePartition> candidates, SectorReader read,
        long diskSize, IActivityLog log)
    {
        var buffer = new byte[BUFFER_SIZE];

        byte[]? ReadSector(long offset)
        {
            if (offset < 0 || offset >= diskSize)
                return null;
            var aligned = AlignDownToSector(offset);
            if (!read(aligned, buffer, BUFFER_SIZE, out var bytesRead) || bytesRead < SECTOR_SIZE)
                return null;
            var start = (int)(offset - aligned);
            return buffer.AsSpan(start, Math.Min(SECTOR_SIZE, bytesRead - start)).ToArray();
        }

        var list = CoalesceCandidates(candidates);

        foreach (var candidate in list.Where(c => c.FileSystem.StartsWith("BitLocker", StringComparison.Ordinal) && c.EstimatedSize == 0))
        {
            if (ReadSector(candidate.Offset) is not { } header)
                continue;
            var metadataField = candidate.FileSystem == "BitLocker To Go" ? 440 : 176;
            var metadataOffset = BitConverter.ToInt64(header, metadataField);
            if (metadataOffset <= 0 || ReadSector(candidate.Offset + metadataOffset) is not { } metadata)
                continue;
            if (MatchesAt(metadata, 0, BitLockerSignature) && BitConverter.ToUInt16(metadata, 10) == 2)
            {
                var size = BitConverter.ToInt64(metadata, 16);
                if (size > 0 && size <= diskSize - candidate.Offset)
                {
                    candidate.EstimatedSize = size;
                    candidate.Details += $", {SizeUtil.Format(size)} from its BitLocker metadata";
                }
            }
        }

        var resolved = new List<CandidatePartition>();
        var vbrs = new Dictionary<CandidatePartition, NtfsBootSector>();
        foreach (var candidate in list)
        {
            if (candidate.FileSystem != "NTFS" || ReadSector(candidate.Offset) is not { } sector ||
                NtfsBootSector.Parse(sector) is not { } vbr)
            {
                resolved.Add(candidate);
                continue;
            }
            vbrs[candidate] = vbr;

            // NTFS keeps a copy of the boot sector in the partition's last sector. The boot sector's count is
            // the partition's length less one sector (mkntfs), or that rounded down to whole clusters (Windows),
            // so a copy found here belongs to a volume that started up to one cluster before "here - count".
            var bytes = vbr.BytesPerSector;
            var latestStart = candidate.Offset - vbr.TotalSectors * bytes;
            var earliestStart = Math.Max(0, latestStart - (vbr.SectorsPerCluster - 1) * bytes);

            var primary = latestStart < 0 ? null : resolved.FirstOrDefault(other =>
                other.Offset >= earliestStart && other.Offset <= latestStart &&
                vbrs.TryGetValue(other, out var otherVbr) && otherVbr.TotalSectors == vbr.TotalSectors && otherVbr.MftCluster == vbr.MftCluster);
            if (primary is not null)
            {
                // Both copies, at the start and in the last sector, give the partition's exact length.
                var mftMissing = primary.Confidence < 85;
                primary.EstimatedSize = candidate.Offset + bytes - primary.Offset;
                primary.Confidence = Math.Max(primary.Confidence, 85);
                primary.Details = $"NTFS VBR at sector {primary.Offset / SECTOR_SIZE}, {SizeUtil.Format(primary.EstimatedSize)}, backup boot sector at sector {candidate.Offset / SECTOR_SIZE}" +
                    (mftMissing ? "; no $MFT where it points" : "");
                log.Log($"  NTFS boot sector at offset {SizeUtil.Format(candidate.Offset)} is the backup copy of the volume at {SizeUtil.Format(primary.Offset)}");
                continue;
            }

            if (IsMftRecordZero(ReadSector(candidate.Offset + vbr.MftOffset)))
            {
                resolved.Add(candidate);
                continue;
            }

            if (latestStart >= 0 && vbr.SectorsPerCluster <= 256 &&
                FindMftRecordZero(read, earliestStart + vbr.MftOffset, latestStart + vbr.MftOffset, bytes, diskSize) is { } mftAt)
            {
                var start = mftAt - vbr.MftOffset;
                var size = candidate.Offset + bytes - start;
                log.Log($"  NTFS volume at offset {SizeUtil.Format(start)} found from its backup boot sector at {SizeUtil.Format(candidate.Offset)}");
                resolved.Add(new CandidatePartition
                {
                    Offset = start,
                    EstimatedSize = size,
                    FileSystem = "NTFS",
                    SignatureType = "Backup VBR (last sector of the volume)",
                    Confidence = 85,
                    Details = $"NTFS volume at sector {start / SECTOR_SIZE}, {SizeUtil.Format(size)}, from backup boot sector at sector {candidate.Offset / SECTOR_SIZE} (its first sector is damaged or overwritten)"
                });
                continue;
            }

            // Neither a volume start (no $MFT where it points) nor a copy whose volume could be placed.
            candidate.Confidence = 50;
            candidate.Details = $"NTFS boot sector at sector {candidate.Offset / SECTOR_SIZE} with no $MFT where it points: a stale or backup copy, or a volume whose $MFT is damaged";
            resolved.Add(candidate);
        }

        return CoalesceCandidates(resolved);
    }

    /// <summary>The NTFS boot sector fields the backup search needs.</summary>
    private sealed record NtfsBootSector(int BytesPerSector, long SectorsPerCluster, long TotalSectors, long MftCluster)
    {
        public long MftOffset => MftCluster * SectorsPerCluster * BytesPerSector;

        public static NtfsBootSector? Parse(byte[] sector)
        {
            if (sector.Length < SECTOR_SIZE || !MatchesAt(sector, 3, NtfsSignature))
                return null;
            int bytesPerSector = BitConverter.ToUInt16(sector, 0x0B);
            // Clusters of 128 KB and up store the sectors per cluster as a negative power of two.
            long sectorsPerCluster = sector[0x0D] <= 0x80 ? sector[0x0D] : 1L << (256 - sector[0x0D]);
            var totalSectors = BitConverter.ToInt64(sector, 0x28);
            var mftCluster = BitConverter.ToInt64(sector, 0x30);
            if (bytesPerSector is not (512 or 1024 or 2048 or 4096) || sectorsPerCluster <= 0 || totalSectors <= 0 ||
                mftCluster < 0 || mftCluster > totalSectors)
                return null;
            return new NtfsBootSector(bytesPerSector, sectorsPerCluster, totalSectors, mftCluster);
        }
    }

    /// <summary>The first record of $MFT: a FILE record whose own record number (offset 0x2C) is 0.</summary>
    private static bool IsMftRecordZero(byte[]? sector) =>
        sector is { Length: >= 0x30 } && MatchesAt(sector, 0, MftRecordMagic) && BitConverter.ToUInt32(sector, 0x2C) == 0;

    /// <summary>The offset of the sector between <paramref name="from"/> and <paramref name="to"/> that holds $MFT record 0, if one does.</summary>
    private static long? FindMftRecordZero(SectorReader read, long from, long to, int bytesPerSector, long diskSize)
    {
        if (from < 0 || to + bytesPerSector > diskSize)
            return null;
        var buffer = new byte[BUFFER_SIZE];
        var sector = new byte[bytesPerSector];
        for (var at = from; at <= to; at += bytesPerSector)
        {
            var aligned = AlignDownToSector(at);
            if (!read(aligned, buffer, BUFFER_SIZE, out var bytesRead) || bytesRead < at - aligned + bytesPerSector)
                continue;
            Array.Copy(buffer, at - aligned, sector, 0, bytesPerSector);
            if (IsMftRecordZero(sector))
                return at;
        }
        return null;
    }

    private static RecoveryScanResumeState? LoadResumeState(string? path, int diskNumber, long diskSize, string? fingerprint, IActivityLog log)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var state = JsonSerializer.Deserialize<RecoveryScanResumeState>(File.ReadAllText(path), JsonOpts);
            if (state is null ||
                state.DiskNumber != diskNumber ||
                state.DiskSize != diskSize ||
                state.NextOffset < 0 ||
                !string.Equals(state.ScanMode, RecoveryScanMode.Deep.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                log.Log($"Ignoring incompatible recovery resume state: {path}");
                return null;
            }

            // A state at the end of the disk is a scan that finished but was stopped before it could clear its state.
            // Carrying on from it would read nothing and hand back that old scan's results as new ones.
            if (state.NextOffset >= diskSize)
            {
                log.Log($"Starting a new scan: the one saved in {path} had already reached the end of the disk.");
                return null;
            }

            if (!string.Equals(state.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
            {
                log.Log($"Starting a new scan: the start of the disk has changed since the scan saved in {path}.");
                return null;
            }

            state.Candidates = CoalesceCandidates(state.Candidates);
            return state;
        }
        catch (Exception ex)
        {
            log.Log($"Ignoring unreadable recovery resume state {path}: {ex.Message}");
            return null;
        }
    }

    private static void SaveResumeState(string? path, int diskNumber, long diskSize, string? fingerprint, long nextOffset,
        long checkedOffsetCount, List<CandidatePartition> candidates)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var state = new RecoveryScanResumeState
        {
            DiskNumber = diskNumber,
            DiskSize = diskSize,
            Fingerprint = fingerprint,
            ScanMode = RecoveryScanMode.Deep.ToString(),
            NextOffset = nextOffset,
            CheckedOffsetCount = checkedOffsetCount,
            UpdatedAt = DateTimeOffset.UtcNow,
            Candidates = CoalesceCandidates(candidates)
        };
        File.WriteAllText(path, JsonSerializer.Serialize(state, JsonOpts));
    }

    private static string ResolveResumeStatePath(int diskNumber, string? statePath) =>
        string.IsNullOrWhiteSpace(statePath) ? GetDefaultResumeStatePath(diskNumber) : statePath;

    private static long AlignDownToSector(long offset) => offset - offset % SECTOR_SIZE;

    private static CandidatePartition? CheckSignatures(byte[] buffer, long offset)
    {
        if (buffer[510] == 0x55 && buffer[511] == 0xAA)
        {
            if (MatchesAt(buffer, 3, NtfsSignature))
            {
                // The sector count leaves out the volume's last sector, which holds the backup boot sector, so
                // the partition is one sector longer than the count says.
                long totalSectors = BitConverter.ToInt64(buffer, 0x28);
                long bytesPerSector = BitConverter.ToInt16(buffer, 0x0B);
                long estimatedSize = totalSectors > 0 && bytesPerSector > 0 ? (totalSectors + 1) * bytesPerSector : 0;

                return new CandidatePartition
                {
                    Offset = offset,
                    FileSystem = "NTFS",
                    SignatureType = "VBR (Volume Boot Record)",
                    EstimatedSize = estimatedSize,
                    Confidence = 95,
                    Details = $"NTFS VBR at sector {offset / SECTOR_SIZE}, {(estimatedSize > 0 ? SizeUtil.Format(estimatedSize) : "size unknown")}"
                };
            }

            // Checked before FAT32: the Windows 7 and later BitLocker header carries "FAT32   " at offset 82 too.
            if (MatchesAt(buffer, 3, BitLockerSignature))
            {
                // Vista's header keeps the NTFS sector count (jump EB 52 90); later ones leave the size to the
                // metadata block, read after the scan.
                long estimatedSize = 0;
                if (buffer[0] == 0xEB && buffer[1] == 0x52)
                {
                    long totalSectors = BitConverter.ToInt64(buffer, 0x28);
                    long bytesPerSector = BitConverter.ToInt16(buffer, 0x0B);
                    estimatedSize = totalSectors > 0 && bytesPerSector > 0 ? (totalSectors + 1) * bytesPerSector : 0;
                }

                return new CandidatePartition
                {
                    Offset = offset,
                    FileSystem = "BitLocker",
                    SignatureType = "VBR (BitLocker)",
                    EstimatedSize = estimatedSize,
                    Confidence = 90,
                    Details = $"BitLocker volume (locked) at sector {offset / SECTOR_SIZE}"
                };
            }

            if (MatchesAt(buffer, 3, BitLockerToGoSignature) && MatchesAt(buffer, 424, BitLockerGuid))
            {
                return new CandidatePartition
                {
                    Offset = offset,
                    FileSystem = "BitLocker To Go",
                    SignatureType = "VBR (BitLocker To Go)",
                    Confidence = 85,
                    Details = $"BitLocker To Go volume (locked) at sector {offset / SECTOR_SIZE}"
                };
            }

            if (MatchesAt(buffer, 82, Fat32Signature))
            {
                long totalSectors32 = BitConverter.ToUInt32(buffer, 0x20);
                int bytesPerSector = BitConverter.ToInt16(buffer, 0x0B);
                long estimatedSize = totalSectors32 > 0 && bytesPerSector > 0 ? totalSectors32 * bytesPerSector : 0;

                return new CandidatePartition
                {
                    Offset = offset,
                    FileSystem = "FAT32",
                    SignatureType = "VBR (Volume Boot Record)",
                    EstimatedSize = estimatedSize,
                    Confidence = 90,
                    Details = $"FAT32 VBR at sector {offset / SECTOR_SIZE}"
                };
            }

            if (MatchesAt(buffer, 54, Fat16Signature) || MatchesAt(buffer, 54, Fat12Signature))
            {
                var fsType = MatchesAt(buffer, 54, Fat16Signature) ? "FAT16" : "FAT12";
                long totalSectors16 = BitConverter.ToUInt16(buffer, 0x13);
                if (totalSectors16 == 0) totalSectors16 = BitConverter.ToUInt32(buffer, 0x20);
                int bytesPerSector = BitConverter.ToInt16(buffer, 0x0B);
                long estimatedSize = totalSectors16 > 0 && bytesPerSector > 0 ? totalSectors16 * bytesPerSector : 0;

                return new CandidatePartition
                {
                    Offset = offset,
                    FileSystem = fsType,
                    SignatureType = "VBR (Volume Boot Record)",
                    EstimatedSize = estimatedSize,
                    Confidence = 85,
                    Details = $"{fsType} VBR at sector {offset / SECTOR_SIZE}"
                };
            }
        }

        if (MatchesAt(buffer, 3, ExfatSignature))
        {
            ulong volumeLength = BitConverter.ToUInt64(buffer, 0x48);
            int bytesPerSectorShift = buffer[0x6C];
            long estimatedSize = EstimateExfatSize(volumeLength, bytesPerSectorShift);

            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = "exFAT",
                SignatureType = "VBR (Volume Boot Record)",
                EstimatedSize = estimatedSize,
                Confidence = 90,
                Details = $"exFAT VBR at sector {offset / SECTOR_SIZE}"
            };
        }

        if (buffer.Length >= 8 && MatchesAt(buffer, 0, RefsMagic))
        {
            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = "ReFS",
                SignatureType = "Superblock",
                Confidence = 70,
                Details = $"ReFS signature at sector {offset / SECTOR_SIZE}"
            };
        }

        if (buffer.Length >= 4 && MatchesAt(buffer, 0, XfsMagic))
        {
            long blockSize = buffer.Length >= 8 ? (long)buffer[4] << 24 | (long)buffer[5] << 16 | (long)buffer[6] << 8 | buffer[7] : 0;
            long totalBlocks = buffer.Length >= 16 ?
                (long)buffer[8] << 56 | (long)buffer[9] << 48 | (long)buffer[10] << 40 | (long)buffer[11] << 32 |
                (long)buffer[12] << 24 | (long)buffer[13] << 16 | (long)buffer[14] << 8 | buffer[15] : 0;
            long estimatedSize = blockSize > 0 && totalBlocks > 0 ? blockSize * totalBlocks : 0;

            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = "XFS",
                SignatureType = "Superblock",
                EstimatedSize = estimatedSize,
                Confidence = 85,
                Details = $"XFS superblock at sector {offset / SECTOR_SIZE}"
            };
        }

        if (buffer.Length >= 4 && MatchesAt(buffer, 0, ApfsNxMagic))
        {
            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = "APFS",
                SignatureType = "Container Superblock",
                Confidence = 80,
                Details = $"APFS container superblock at sector {offset / SECTOR_SIZE}"
            };
        }

        if (ParseExtSuperblock(buffer) is { } ext)
        {
            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = ext.FileSystem,
                SignatureType = "Superblock",
                EstimatedSize = ext.Size,
                Confidence = 90,
                Details = $"{ext.FileSystem} superblock at offset {offset + 1024}"
            };
        }

        if (ParseHfsPlusHeader(buffer) is { } hfs)
        {
            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = hfs.FileSystem,
                SignatureType = "Volume Header",
                EstimatedSize = hfs.Size,
                Confidence = 80,
                Details = $"{hfs.FileSystem} volume header at offset {offset + 1024}"
            };
        }

        if (buffer.Length >= 72 && MatchesAt(buffer, 64, BtrfsMagic))
        {
            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = "btrfs",
                SignatureType = "Superblock",
                Confidence = 85,
                Details = $"btrfs superblock at offset {offset + 64}"
            };
        }

        if (buffer.Length >= 4096 && MatchesAt(buffer, 4086, SwapMagic))
        {
            return new CandidatePartition
            {
                Offset = offset,
                FileSystem = "Linux Swap",
                SignatureType = "Swap Header",
                Confidence = 80,
                Details = $"Linux swap signature at sector {offset / SECTOR_SIZE}"
            };
        }

        return null;
    }

    /// <summary>
    /// An ext2/3/4 superblock at 1024 whose geometry adds up. The two-byte magic alone matches random data about
    /// once in 65,536 sectors, so a quick scan of a used disk turned up dozens of "ext" volumes with sizes in the
    /// petabytes; a real superblock also has a block size of 1 to 64 KB, the first data block that size implies,
    /// groups no bigger than one bitmap block can map, and a valid state, error policy and revision.
    /// </summary>
    private static (string FileSystem, long Size)? ParseExtSuperblock(byte[] buffer)
    {
        const int sb = 1024;
        if (buffer.Length < sb + 0x154 || !MatchesAt(buffer, sb + 56, Ext2Magic))
            return null;
        var inodes = BitConverter.ToUInt32(buffer, sb);
        long blocks = BitConverter.ToUInt32(buffer, sb + 4);
        var firstDataBlock = BitConverter.ToUInt32(buffer, sb + 20);
        var logBlockSize = BitConverter.ToUInt32(buffer, sb + 24);
        var blocksPerGroup = BitConverter.ToUInt32(buffer, sb + 32);
        var inodesPerGroup = BitConverter.ToUInt32(buffer, sb + 40);
        var state = BitConverter.ToUInt16(buffer, sb + 58);
        var errors = BitConverter.ToUInt16(buffer, sb + 60);
        var revision = BitConverter.ToUInt32(buffer, sb + 76);
        var compat = BitConverter.ToUInt32(buffer, sb + 92);
        var incompat = BitConverter.ToUInt32(buffer, sb + 96);
        if (logBlockSize > 6)
            return null;
        var blockSize = 1024L << (int)logBlockSize;
        if (inodes == 0 || blocks == 0 || firstDataBlock != (blockSize == 1024 ? 1u : 0u) ||
            blocksPerGroup == 0 || blocksPerGroup % 8 != 0 || inodesPerGroup == 0 || inodesPerGroup > 8 * blockSize ||
            state is 0 or > 7 || errors is 0 or > 3 || revision > 1)
            return null;
        if ((incompat & 0x80) != 0)                               // 64bit: the high half of the block count
            blocks |= (long)BitConverter.ToUInt32(buffer, sb + 0x150) << 32;
        var fileSystem = (incompat & 0x40) != 0 ? "ext4"          // extents
            : (compat & 0x04) != 0 ? "ext3"                       // has_journal
            : "ext2";
        return (fileSystem, blocks <= long.MaxValue / blockSize ? blocks * blockSize : 0);
    }

    /// <summary>
    /// An HFS+ or HFSX volume header at 1024: the signature with its matching version (4 or 5), a power-of-two
    /// block size, and a free count no bigger than the total. The size is block size times total blocks.
    /// </summary>
    private static (string FileSystem, long Size)? ParseHfsPlusHeader(byte[] buffer)
    {
        if (buffer.Length < 1024 + 52)
            return null;
        var isHfsx = MatchesAt(buffer, 1024, HfsxMagic);
        if (!isHfsx && !MatchesAt(buffer, 1024, HfsPlusMagic))
            return null;
        var version = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(1026));
        var blockSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(1024 + 40));
        var totalBlocks = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(1024 + 44));
        var freeBlocks = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(1024 + 48));
        if (version != (isHfsx ? 5 : 4) || blockSize < 512 || blockSize > (1u << 28) || (blockSize & (blockSize - 1)) != 0 ||
            totalBlocks == 0 || freeBlocks > totalBlocks)
            return null;
        return (isHfsx ? "HFSX" : "HFS+", (long)blockSize * totalBlocks);
    }

    private static long EstimateExfatSize(ulong volumeLength, int bytesPerSectorShift)
    {
        if (volumeLength == 0 || bytesPerSectorShift is < 9 or > 12)
            return 0;

        var bytesPerSector = 1UL << bytesPerSectorShift;
        return volumeLength <= (ulong)long.MaxValue / bytesPerSector
            ? (long)(volumeLength * bytesPerSector)
            : 0;
    }

    private static bool MatchesAt(byte[] buffer, int offset, byte[] pattern)
    {
        if (offset + pattern.Length > buffer.Length) return false;
        for (int i = 0; i < pattern.Length; i++)
        {
            if (buffer[offset + i] != pattern[i]) return false;
        }
        return true;
    }

    public static string FormatReport(RecoveryScanResult result)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Partition Recovery Scan - Disk {result.DiskNumber} ({SizeUtil.Format(result.DiskSize)})");
        sb.AppendLine($"Scanned at: {result.ScannedAt:yyyy-MM-dd HH:mm:ss} in {result.Duration.TotalSeconds:F1}s");
        sb.AppendLine($"Mode: {result.ScanMode}");
        sb.AppendLine($"Coverage: {SizeUtil.Format(result.CoverageBytes)} of {SizeUtil.Format(result.DiskSize)} ({result.CoveragePercent:F2}%) across {result.CheckedOffsetCount:N0} checked offset(s)");
        sb.AppendLine($"Status: {(result.IsComplete ? "Complete" : "Partial - resume state saved")}");
        if (!string.IsNullOrWhiteSpace(result.ResumeStatePath))
            sb.AppendLine($"Resume state: {result.ResumeStatePath}");
        sb.AppendLine($"Found {result.CandidateCount} candidate partition(s)");
        sb.AppendLine();

        if (result.Candidates.Count == 0)
        {
            sb.AppendLine("No filesystem signatures found in the scanned sectors.");
            return sb.ToString();
        }

        sb.AppendLine($"{"#",-4} {"FS",-8} {"Offset",-16} {"Size",-14} {"Confidence",-12} Details");
        sb.AppendLine(new string('-', 80));

        for (int i = 0; i < result.Candidates.Count; i++)
        {
            var c = result.Candidates[i];
            sb.AppendLine($"{i + 1,-4} {c.FileSystem,-8} {c.OffsetText,-16} {c.SizeText,-14} {c.ConfidenceText,-12} {c.Details}");
        }

        sb.AppendLine();
        sb.AppendLine("NOTE: This is a read-only scan. No partition table changes have been made.");
        sb.AppendLine("Export this report as evidence for manual recovery planning.");

        return sb.ToString();
    }

    public static string FormatJson(RecoveryScanResult result) =>
        JsonSerializer.Serialize(result, JsonOpts);

    private sealed class RecoveryScanResumeState
    {
        public int DiskNumber { get; set; }
        public long DiskSize { get; set; }
        public string? Fingerprint { get; set; }
        public string ScanMode { get; set; } = RecoveryScanMode.Deep.ToString();
        public long NextOffset { get; set; }
        public long CheckedOffsetCount { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public List<CandidatePartition> Candidates { get; set; } = new();
    }

    internal sealed class ScanWorkResult
    {
        public List<CandidatePartition> Candidates { get; init; } = new();
        public long CheckedOffsetCount { get; init; }
        public long CoverageBytes { get; init; }
        public long LastScannedOffset { get; init; }
        public bool IsComplete { get; init; }
    }
}
