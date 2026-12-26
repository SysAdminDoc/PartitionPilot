using System.Buffers.Binary;
using System.Text.Json;

namespace PartitionPilot.Tests;

public class PartitionRecoveryScannerTests
{
    [Fact]
    public void BuildFastProbeOffsets_IncludesLegacyAndOneMibBoundaries()
    {
        var offsets = PartitionRecoveryScanner.BuildFastProbeOffsets(5L * 1024 * 1024);

        Assert.Contains(0, offsets);
        Assert.Contains(63L * 512, offsets);
        Assert.Contains(1024L * 1024, offsets);
        Assert.Contains(4L * 1024 * 1024, offsets);
        Assert.DoesNotContain(5L * 1024 * 1024, offsets);
        Assert.Equal(offsets.Distinct().Count(), offsets.Count);
    }

    [Fact]
    public void DetectCandidate_DetectsNtfsVolumeBootRecord()
    {
        var buffer = new byte[4096];
        "NTFS    "u8.CopyTo(buffer.AsSpan(3));
        BitConverter.GetBytes((short)512).CopyTo(buffer, 0x0B);
        BitConverter.GetBytes(2048L).CopyTo(buffer, 0x28);
        buffer[510] = 0x55;
        buffer[511] = 0xAA;

        var candidate = PartitionRecoveryScanner.DetectCandidate(buffer, 1024L * 1024);

        Assert.NotNull(candidate);
        Assert.Equal("NTFS", candidate.FileSystem);
        Assert.Equal(1024L * 1024, candidate.Offset);
        // The boot sector's count leaves out the last sector, where NTFS keeps the backup boot sector.
        Assert.Equal((2048L + 1) * 512, candidate.EstimatedSize);
    }

    [Fact]
    public void BitLockerHeader_IsFoundAsBitLocker_NotFat32_WithItsSizeFromTheMetadata()
    {
        const long mib = 1024L * 1024;
        var image = new byte[8 * mib];
        var volume = 2 * mib;
        // Windows 7 and later header: jump EB 58 90, "-FVE-FS-", and "FAT32   " at 82 like the real one.
        var header = image.AsSpan((int)volume, 512);
        header[0] = 0xEB; header[1] = 0x58; header[2] = 0x90;
        "-FVE-FS-"u8.CopyTo(header[3..]);
        BitConverter.GetBytes((short)512).CopyTo(header[0x0B..]);
        "FAT32   "u8.CopyTo(header[82..]);
        BitConverter.GetBytes(mib).CopyTo(header[176..]);
        header[510] = 0x55; header[511] = 0xAA;
        // Metadata block 1, 1 MiB into the volume: signature, version 2, volume size 3 MiB.
        var metadata = image.AsSpan((int)(volume + mib), 64);
        "-FVE-FS-"u8.CopyTo(metadata);
        BitConverter.GetBytes((ushort)2).CopyTo(metadata[10..]);
        BitConverter.GetBytes(3 * mib).CopyTo(metadata[16..]);

        var single = PartitionRecoveryScanner.DetectCandidate(image.AsSpan((int)volume, 4096).ToArray(), volume);
        Assert.NotNull(single);
        Assert.Equal("BitLocker", single.FileSystem);
        Assert.Contains("BitLocker volume (locked)", single.Details);

        foreach (var mode in new[] { RecoveryScanMode.Fast, RecoveryScanMode.Deep })
        {
            var found = Assert.Single(PartitionRecoveryScanner.ScanImage(image, mode, new NullLog()));
            Assert.Equal("BitLocker", found.FileSystem);
            Assert.Equal(volume, found.Offset);
            Assert.Equal(3 * mib, found.EstimatedSize);
        }
    }

    [Fact]
    public void NtfsVolumeWithItsFirstSectorZeroed_IsFoundFromTheBackupBootSector()
    {
        const long mib = 1024L * 1024;
        var image = new byte[8 * mib];
        var volume = 1 * mib;
        // A 4 MiB partition formatted the way Windows does it: the count is the length less one sector, rounded
        // down to whole 4 KB clusters (8184 of 8192 sectors), and the backup sits in the partition's last sector.
        const long partitionSectors = 4 * mib / 512;
        const long totalSectors = (partitionSectors - 1) / 8 * 8;
        var vbr = new byte[512];
        vbr[0] = 0xEB; vbr[1] = 0x52; vbr[2] = 0x90;
        "NTFS    "u8.CopyTo(vbr.AsSpan(3));
        BitConverter.GetBytes((short)512).CopyTo(vbr, 0x0B);
        vbr[0x0D] = 8;                                   // 4 KB clusters
        BitConverter.GetBytes(totalSectors).CopyTo(vbr, 0x28);
        BitConverter.GetBytes(16L).CopyTo(vbr, 0x30);    // $MFT at cluster 16
        vbr[510] = 0x55; vbr[511] = 0xAA;

        // The backup in the volume's last sector, an MFT record where cluster 16 is, and the first sector left zeroed.
        vbr.CopyTo(image, volume + (partitionSectors - 1) * 512);
        "FILE0"u8.CopyTo(image.AsSpan((int)(volume + 16 * 8 * 512)));

        foreach (var mode in new[] { RecoveryScanMode.Fast, RecoveryScanMode.Deep })
        {
            var found = Assert.Single(PartitionRecoveryScanner.ScanImage(image, mode, new NullLog()));
            Assert.Equal("NTFS", found.FileSystem);
            Assert.Equal(volume, found.Offset);
            Assert.Equal(4 * mib, found.EstimatedSize);
            Assert.Contains("backup boot sector", found.Details);
        }

        // With the first sector intact, the backup is recognized as a copy and only the volume is listed, now with
        // its exact length rather than the boot sector's rounded count.
        vbr.CopyTo(image, volume);
        var intact = Assert.Single(PartitionRecoveryScanner.ScanImage(image, RecoveryScanMode.Deep, new NullLog()));
        Assert.Equal(volume, intact.Offset);
        Assert.Equal("VBR (Volume Boot Record)", intact.SignatureType);
        Assert.Equal(4 * mib, intact.EstimatedSize);
        Assert.Equal(95, intact.Confidence);
    }

    [Fact]
    public void DeepScan_ReadsToTheLastSectorAndFinishes()
    {
        // A disk fails any read that crosses its last sector, and so does ImageReader. The deep scan reads 4 KB at
        // every sector, so its last few reads cross the end; it used to stop there and call every deep scan partial.
        const long mib = 1024L * 1024;
        var image = new byte[2 * mib];

        var work = PartitionRecoveryScanner.ScanImageWork(image, RecoveryScanMode.Deep, new NullLog());

        Assert.True(work.IsComplete);
        Assert.Equal(image.LongLength, work.CoverageBytes);
        Assert.Equal(image.LongLength / 512, work.CheckedOffsetCount);
    }

    [Fact]
    public void DeepScan_CarriesOnOnlyFromAStateThatStillFitsTheDisk()
    {
        // A finished scan that was stopped before it cleared its state left one at the end of the disk, and the next
        // deep scan "resumed" from there: it read nothing, took 0 seconds and reported the old scan's partitions.
        const long mib = 1024L * 1024;
        var image = new byte[2 * mib];
        image[0] = 0x33;
        var fingerprint = PartitionRecoveryScanner.DiskFingerprint(PartitionRecoveryScanner.ImageReader(image));
        var statePath = Path.Combine(Path.GetTempPath(), $"pp-resume-{Guid.NewGuid():N}.json");

        (PartitionRecoveryScanner.ScanWorkResult Work, string Log) Run(long nextOffset, string savedFingerprint)
        {
            File.WriteAllText(statePath, JsonSerializer.Serialize(new
            {
                DiskNumber = 0,
                DiskSize = image.LongLength,
                Fingerprint = savedFingerprint,
                ScanMode = "Deep",
                NextOffset = nextOffset,
                CheckedOffsetCount = nextOffset / 512,
                Candidates = new[] { new { Offset = 1536 * 1024L, EstimatedSize = 256 * 1024L, FileSystem = "FAT32", SignatureType = "old", Confidence = 60.0 } }
            }));
            var log = new ListLog();
            var work = PartitionRecoveryScanner.ScanImageWork(image, RecoveryScanMode.Deep, log, statePath);
            return (work, string.Join("\n", log.Lines));
        }

        try
        {
            var resumed = Run(mib, fingerprint);
            Assert.Contains("Resuming deep recovery scan from 1", resumed.Log);
            Assert.Single(resumed.Work.Candidates);
            Assert.True(PartitionRecoveryScanner.HasResumeState(0, image.LongLength, statePath));

            var finished = Run(image.LongLength, fingerprint);
            Assert.DoesNotContain("Resuming", finished.Log);
            Assert.Contains("already reached the end of the disk", finished.Log);
            Assert.Empty(finished.Work.Candidates);
            Assert.False(PartitionRecoveryScanner.HasResumeState(0, image.LongLength, statePath));

            var rewritten = Run(mib, "00");
            Assert.DoesNotContain("Resuming", rewritten.Log);
            Assert.Contains("start of the disk has changed", rewritten.Log);
            Assert.Empty(rewritten.Work.Candidates);
            Assert.True(rewritten.Work.IsComplete);
        }
        finally
        {
            File.Delete(statePath);
        }
    }

    private sealed class ListLog : IActivityLog
    {
        public List<string> Lines { get; } = new();
        public void Log(string message) => Lines.Add(message);
    }

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }

    [Fact]
    public void DetectCandidate_UsesExfatBytesPerSectorShift()
    {
        var buffer = new byte[4096];
        "EXFAT   "u8.CopyTo(buffer.AsSpan(3));
        BitConverter.GetBytes(2048UL).CopyTo(buffer, 0x48);
        buffer[0x6C] = 12;

        var candidate = PartitionRecoveryScanner.DetectCandidate(buffer, 1024L * 1024);

        Assert.NotNull(candidate);
        Assert.Equal("exFAT", candidate.FileSystem);
        Assert.Equal(2048L * 4096, candidate.EstimatedSize);
    }

    [Fact]
    public void DetectCandidate_ReportsUnknownSizeForInvalidExfatSectorShift()
    {
        var buffer = new byte[4096];
        "EXFAT   "u8.CopyTo(buffer.AsSpan(3));
        BitConverter.GetBytes(2048UL).CopyTo(buffer, 0x48);
        buffer[0x6C] = 63;

        var candidate = PartitionRecoveryScanner.DetectCandidate(buffer, 0);

        Assert.NotNull(candidate);
        Assert.Equal(0, candidate.EstimatedSize);
    }

    [Theory]
    [InlineData(0x04u, 0x00u, "ext3")]
    [InlineData(0x04u, 0x40u, "ext4")]
    [InlineData(0x00u, 0x00u, "ext2")]
    public void DetectCandidate_NeedsAWholeExtSuperblockAndReadsItsSize(uint compat, uint incompat, string expected)
    {
        var buffer = new byte[4096];
        var sb = buffer.AsSpan(1024);
        BinaryPrimitives.WriteUInt32LittleEndian(sb, 65536);           // inodes
        BinaryPrimitives.WriteUInt32LittleEndian(sb[4..], 262144);     // blocks
        BinaryPrimitives.WriteUInt32LittleEndian(sb[24..], 2);         // 4 KB blocks
        BinaryPrimitives.WriteUInt32LittleEndian(sb[32..], 32768);     // blocks per group
        BinaryPrimitives.WriteUInt32LittleEndian(sb[40..], 8192);      // inodes per group
        sb[56] = 0x53;
        sb[57] = 0xEF;
        // The magic alone is what random data matches; it isn't a superblock.
        Assert.Null(PartitionRecoveryScanner.DetectCandidate(buffer, 0));

        BinaryPrimitives.WriteUInt16LittleEndian(sb[58..], 1);         // clean
        BinaryPrimitives.WriteUInt16LittleEndian(sb[60..], 1);         // continue on errors
        BinaryPrimitives.WriteUInt32LittleEndian(sb[76..], 1);         // dynamic revision
        BinaryPrimitives.WriteUInt32LittleEndian(sb[92..], compat);
        BinaryPrimitives.WriteUInt32LittleEndian(sb[96..], incompat);

        var candidate = PartitionRecoveryScanner.DetectCandidate(buffer, 0);

        Assert.NotNull(candidate);
        Assert.Equal(expected, candidate.FileSystem);
        Assert.Equal(262144L * 4096, candidate.EstimatedSize);
    }

    [Fact]
    public void DetectCandidate_NeedsAWholeHfsPlusHeaderAndReadsItsSize()
    {
        var buffer = new byte[4096];
        var header = buffer.AsSpan(1024);
        "H+"u8.CopyTo(header);
        Assert.Null(PartitionRecoveryScanner.DetectCandidate(buffer, 0));

        BinaryPrimitives.WriteUInt16BigEndian(header[2..], 4);
        BinaryPrimitives.WriteUInt32BigEndian(header[40..], 4096);
        BinaryPrimitives.WriteUInt32BigEndian(header[44..], 1_000_000);
        BinaryPrimitives.WriteUInt32BigEndian(header[48..], 250_000);

        var candidate = PartitionRecoveryScanner.DetectCandidate(buffer, 0);

        Assert.NotNull(candidate);
        Assert.Equal("HFS+", candidate.FileSystem);
        Assert.Equal(4096L * 1_000_000, candidate.EstimatedSize);
    }

    [Fact]
    public void CoalesceCandidates_KeepsHighestConfidencePerFilesystemAndOffset()
    {
        var candidates = PartitionRecoveryScanner.CoalesceCandidates(
        [
            new CandidatePartition { Offset = 1024, FileSystem = "NTFS", Confidence = 70, Details = "low" },
            new CandidatePartition { Offset = 1024, FileSystem = "ntfs", Confidence = 95, Details = "high" },
            new CandidatePartition { Offset = 2048, FileSystem = "FAT32", Confidence = 80, Details = "other" }
        ]);

        Assert.Equal(2, candidates.Count);
        Assert.Equal("high", candidates[0].Details);
        Assert.Equal(2048, candidates[1].Offset);
    }

    [Fact]
    public void FormatReport_IncludesModeCoverageCompletionAndResumeState()
    {
        var result = new RecoveryScanResult
        {
            DiskNumber = 2,
            DiskSize = 1024 * 1024,
            ScanMode = RecoveryScanMode.Deep.ToString(),
            CoverageBytes = 512 * 1024,
            CheckedOffsetCount = 1024,
            IsComplete = false,
            ResumeStatePath = @"C:\ProgramData\PartitionPilot\recovery\scan.json",
            ScannedAt = DateTimeOffset.Parse("2026-06-30T12:00:00Z"),
            Duration = TimeSpan.FromSeconds(3)
        };

        var report = PartitionRecoveryScanner.FormatReport(result);

        Assert.Contains("Mode: Deep", report);
        Assert.Contains("Coverage:", report);
        Assert.Contains("50.00%", report);
        Assert.Contains("Partial - resume state saved", report);
        Assert.Contains("Resume state:", report);
    }

    [Fact]
    public void FormatJson_IncludesModeCoverageAndCompletionState()
    {
        var result = new RecoveryScanResult
        {
            DiskNumber = 1,
            DiskSize = 4096,
            ScanMode = RecoveryScanMode.Fast.ToString(),
            CheckedOffsetCount = 4,
            CoverageBytes = 2048,
            IsComplete = true,
            ScannedAt = DateTimeOffset.Parse("2026-06-30T12:00:00Z")
        };

        using var doc = JsonDocument.Parse(PartitionRecoveryScanner.FormatJson(result));
        var root = doc.RootElement;

        Assert.Equal("Fast", root.GetProperty("ScanMode").GetString());
        Assert.Equal(2048, root.GetProperty("CoverageBytes").GetInt64());
        Assert.Equal(50, root.GetProperty("CoveragePercent").GetDouble());
        Assert.True(root.GetProperty("IsComplete").GetBoolean());
    }
}
