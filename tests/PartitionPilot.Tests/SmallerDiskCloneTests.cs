namespace PartitionPilot.Tests;

public class SmallerDiskCloneTests
{
    private const long Mb = 1024L * 1024;
    private const long Gb = 1024L * Mb;

    [Fact]
    public void Planner_FitsAWindowsDiskOntoASmallerOneInProportion()
    {
        // A 500 GB Windows disk: EFI, MSR, C: (400 GB, 150 GB minimum), Recovery, D: (99 GB, 10 GB minimum).
        ClonePartitionSource[] source =
        [
            new(1, 1 * Mb, 100 * Mb, false, 0),
            new(2, 101 * Mb, 16 * Mb, false, 0),
            new(3, 117 * Mb, 400 * Gb, true, 150 * Gb),
            new(4, 117 * Mb + 400 * Gb, 750 * Mb, false, 0),
            new(5, 117 * Mb + 400 * Gb + 750 * Mb, 99 * Gb, true, 10 * Gb)
        ];
        const long destination = 256L * 1000 * 1000 * 1000;

        var plan = SmallerDiskClonePlanner.Plan(source, destination, 512);

        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, plan.Select(p => p.Number));
        Assert.All(plan, p => Assert.Equal(0, p.Offset % Mb));
        Assert.Equal(1 * Mb, plan[0].Offset);
        Assert.Equal(new[] { 100 * Mb, 16 * Mb, 750 * Mb }, new[] { plan[0].Size, plan[1].Size, plan[3].Size });
        for (var i = 1; i < plan.Count; i++)
            Assert.True(plan[i].Offset >= plan[i - 1].Offset + plan[i - 1].Size);
        Assert.True(plan[^1].Offset + plan[^1].Size <= destination - 128 * 128 - 512);

        // C: and D: share what's left about 4 to 1, as on the source, and both stay above their minimums.
        Assert.True(plan[2].Shrinks && plan[4].Shrinks);
        Assert.True(plan[2].Size >= 150 * Gb && plan[4].Size >= 10 * Gb);
        Assert.InRange((double)plan[2].Size / plan[4].Size, 3.9, 4.2);
        Assert.True(destination - (plan[^1].Offset + plan[^1].Size) < 3 * Mb);
    }

    [Fact]
    public void Planner_RefusesADestinationSmallerThanTheMinimums()
    {
        ClonePartitionSource[] source =
        [
            new(1, 1 * Mb, 100 * Mb, false, 0),
            new(2, 101 * Mb, 400 * Gb, true, 150 * Gb)
        ];

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            SmallerDiskClonePlanner.Plan(source, 128L * 1000 * 1000 * 1000, 512));
        Assert.Contains(SizeUtil.Format(128L * 1000 * 1000 * 1000), refusal.Message);
    }

    [Fact]
    public void Copier_CopiesTheUsedClustersAndTheBackupBootSectorOnly()
    {
        const int cluster = 4096;
        const long volumeOffset = 1 * Mb;
        const long volumeBytes = 64 * cluster;      // 64 clusters, the last one holding the backup boot sector
        var source = MemoryDisk.Patterned(4 * Mb);
        var destination = MemoryDisk.Filled(4 * Mb, 0);

        // Clusters 0-2 and 10-11 in use, bit order as FSCTL_GET_VOLUME_BITMAP returns it.
        var bitmap = new byte[8];
        bitmap[0] = 0b0000_0111;
        bitmap[1] = 0b0000_1100;
        var runs = AllocatedClusterCopier.RunsFromBitmap(bitmap, 63);
        Assert.Equal(new[] { new ClusterRun(0, 3), new ClusterRun(10, 2) }, runs);

        var copied = AllocatedClusterCopier.Copy(source, volumeOffset, destination, 2 * Mb, runs, cluster, volumeBytes);

        Assert.Equal(5 * cluster + 512, copied);
        byte[] At(MemoryDisk disk, long offset, long length) => disk.Data.AsSpan((int)offset, (int)length).ToArray();
        Assert.Equal(At(source, volumeOffset, 3 * cluster), At(destination, 2 * Mb, 3 * cluster));
        Assert.Equal(At(source, volumeOffset + 10 * cluster, 2 * cluster), At(destination, 2 * Mb + 10 * cluster, 2 * cluster));
        Assert.Equal(At(source, volumeOffset + volumeBytes - 512, 512), At(destination, 2 * Mb + volumeBytes - 512, 512));
        Assert.All(At(destination, 2 * Mb + 3 * cluster, 7 * cluster), b => Assert.Equal(0, b));
        Assert.All(At(destination, 2 * Mb + 12 * cluster, volumeBytes - 12 * cluster - 512), b => Assert.Equal(0, b));
    }

    [Fact]
    public void GptLayout_WritesATableThatReadsBackAndThatTheMoveServiceAccepts()
    {
        var disk = MemoryDisk.Filled(64 * Mb, 0);
        var layout = new GptDiskLayout(Guid.NewGuid(),
        [
            new GptPartitionEntry(new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B"), Guid.NewGuid(), 2048, 2048 + 204799 / 4, 0x8000000000000000, "EFI system partition"),
            new GptPartitionEntry(new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7"), Guid.NewGuid(), 65536, 98303, 0, "Basic data partition")
        ]);

        GptLayout.Write(disk, layout);

        var read = GptLayout.Read(disk);
        Assert.NotNull(read);
        Assert.Equal(layout.DiskGuid, read.DiskGuid);
        Assert.Equal(layout.Entries, read.Entries);
        // The table is valid where another reader looks too: the move service plans against it.
        var journal = PartitionMoveService.Plan(disk, 65536, 57344);
        Assert.Equal("GPT", journal.Table);
        Assert.Equal(1, journal.EntryIndex);
    }

    [Fact]
    public void Clone_CopiesEachPartitionToItsNewPlaceUnderNewGuids()
    {
        // Source: a 64 MB GPT disk with a 1 MB EFI partition and a 16 MB NTFS volume D:.
        var source = MemoryDisk.Patterned(64 * Mb);
        var sourceLayout = new GptDiskLayout(Guid.NewGuid(),
        [
            new GptPartitionEntry(new Guid("C12A7328-F81F-11D2-BA4B-00A0C93EC93B"), Guid.NewGuid(), 2048, 4095, 0x8000000000000000, "EFI system partition"),
            new GptPartitionEntry(new Guid("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7"), Guid.NewGuid(), 8192, 40959, 0, "Basic data partition")
        ]);
        GptLayout.Write(source, sourceLayout);
        ClonePartitionSource[] sources = [new(0, 1 * Mb, 1 * Mb, false, 0), new(1, 4 * Mb, 16 * Mb, true, 4 * Mb)];
        SmallerClonePart[] PartsFor(long destinationBytes)
        {
            var placements = SmallerDiskClonePlanner.Plan(sources, destinationBytes, 512);
            return
            [
                new(0, sourceLayout.Entries[0], 1, null, "FAT32", "", 0, false, placements[0]),
                new(1, sourceLayout.Entries[1], 2, 'D', "NTFS", "Data", 3 * Mb, false, placements[1])
            ];
        }

        // On a 12 MB disk D: has to shrink to 9 MB, so its files are copied; the EFI partition goes whole.
        var smaller = PartsFor(12 * Mb);
        Assert.Equal((CloneCopyMode.Whole, CloneCopyMode.Files), (smaller[0].CopyMode, smaller[1].CopyMode));
        Assert.Equal(9 * Mb, smaller[1].Placement.Size);

        // On a 20 MB disk D: fits at its size, so only the clusters its snapshot marks used are copied:
        // 0-3 and 100-107.
        var parts = PartsFor(20 * Mb);
        Assert.Equal(CloneCopyMode.UsedClusters, parts[1].CopyMode);
        var shadow = MemoryDisk.Patterned(16 * Mb);
        shadow.Data[0] ^= 0x5A;
        var volume = new SmallerCloneVolume(shadow, 0, 16 * Mb, [new ClusterRun(0, 4), new ClusterRun(100, 8)], 4096);
        var destination = MemoryDisk.Filled(20 * Mb, 0);
        var layout = SmallerDiskCloneService.DestinationLayout(sourceLayout, parts, 512, Guid.NewGuid);
        long lastDone = 0, lastTotal = 0;

        var copied = SmallerDiskCloneService.Copy(destination, layout,
            [(parts[0], SmallerCloneVolume.Whole(source, 1 * Mb, 1 * Mb)), (parts[1], volume)],
            (done, total) => (lastDone, lastTotal) = (done, total), CancellationToken.None);

        // Plus each volume's last sector, where NTFS keeps its backup boot sector.
        Assert.Equal(1 * Mb + 12 * 4096 + 2 * 512, copied);
        Assert.Equal((copied, copied), (lastDone, lastTotal));
        byte[] At(MemoryDisk disk, long offset, long length) => disk.Data.AsSpan((int)offset, (int)length).ToArray();
        Assert.Equal(At(shadow, 16 * Mb - 512, 512), At(destination, 2 * Mb + 16 * Mb - 512, 512));
        Assert.Equal(At(source, 1 * Mb, 1 * Mb), At(destination, 1 * Mb, 1 * Mb));
        Assert.Equal(At(shadow, 0, 4 * 4096), At(destination, 2 * Mb, 4 * 4096));
        Assert.Equal(At(shadow, 100 * 4096, 8 * 4096), At(destination, 2 * Mb + 100 * 4096, 8 * 4096));
        Assert.All(At(destination, 2 * Mb + 4 * 4096, 96 * 4096), b => Assert.Equal(0, b));

        // Same types and names at the new places, but a new disk GUID and new partition GUIDs, so Windows
        // doesn't take the copy offline as a duplicate of the source.
        var read = GptLayout.Read(destination);
        Assert.NotNull(read);
        Assert.Equal(sourceLayout.Entries.Select(e => (e.Type, e.Name)), read.Entries.Select(e => (e.Type, e.Name)));
        Assert.Equal(new[] { (2048L, 4095L), (4096L, 4096L + 16 * 2048 - 1) }, read.Entries.Select(e => (e.FirstLba, e.LastLba)));
        Guid[] before = [sourceLayout.DiskGuid, .. sourceLayout.Entries.Select(e => e.Unique)];
        Guid[] after = [read.DiskGuid, .. read.Entries.Select(e => e.Unique)];
        Assert.Empty(before.Intersect(after));
        Assert.Equal(after.Length, after.Distinct().Count());

        // A volume bigger than its place is refused before a byte is written.
        var untouched = MemoryDisk.Filled(20 * Mb, 0);
        Assert.Throws<InvalidOperationException>(() => SmallerDiskCloneService.Copy(untouched, layout,
            [(parts[1], volume with { Bytes = 17 * Mb })], null, CancellationToken.None));
        Assert.All(untouched.Data, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Wimlib_StartsOnlyTheShippedCopy()
    {
        // The build puts wimlib beside the app; both files match their pinned hashes.
        Assert.Equal(Path.Combine(WimlibTool.DefaultFolder, "wimlib-imagex.exe"), WimlibTool.Locate());

        var folder = Directory.CreateTempSubdirectory("pp-wimlib-").FullName;
        try
        {
            Assert.Contains("libwim-15.dll", Assert.Throws<InvalidOperationException>(() =>
            {
                File.Copy(Path.Combine(WimlibTool.DefaultFolder, "wimlib-imagex.exe"), Path.Combine(folder, "wimlib-imagex.exe"));
                WimlibTool.Locate(folder);
            }).Message);

            var dll = Path.Combine(folder, "libwim-15.dll");
            File.Copy(Path.Combine(WimlibTool.DefaultFolder, "libwim-15.dll"), dll);
            var bytes = File.ReadAllBytes(dll);
            bytes[^1] ^= 1;
            File.WriteAllBytes(dll, bytes);
            Assert.Equal(CoreStrings.Format("WimlibChanged", dll),
                Assert.Throws<InvalidOperationException>(() => WimlibTool.Locate(folder)).Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void FileCopy_IsSizedByWhatWimlibCopies()
    {
        // A 40 GB-used C: with 7.5 GB of shadow copy storage, a 1.5 GB page file, a 6 GB hibernation file and
        // a 16 MB swap file holds 25 GB less 16 MB of files, and the destination volume is planned from that.
        const long Gb = 1024L * 1024 * 1024;
        var copied = SmallerDiskCloneService.FileCopyBytes(40 * Gb, 15 * Gb / 2, [3 * Gb / 2, 6 * Gb, 16 * Mb]);

        Assert.Equal(25 * Gb - 16 * Mb, copied);
        Assert.Equal(copied + copied / 10 + 2 * Gb, SmallerDiskCloneService.FileCopyMinimum(copied));
        Assert.Equal(0, SmallerDiskCloneService.FileCopyBytes(Gb, 2 * Gb, []));
    }

    [Fact]
    public void FileCopy_KeepsACompactOsInstallCompressed()
    {
        // wimlib reads through System Compression, so a Compact OS C: copied without --compact came out about 6 GB
        // bigger than the source in the test VM. Most DLLs compressed means Compact OS; one compressed file doesn't.
        var folder = Directory.CreateTempSubdirectory("pp-compact-").FullName;
        try
        {
            var text = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("PartitionPilot compact test line. ", 4000)));
            for (var i = 0; i < 4; i++)
                File.WriteAllBytes(Path.Combine(folder, $"lib{i}.dll"), text);

            void Compress(string pattern)
            {
                using var compact = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("compact.exe", $"/c /exe:lzx \"{Path.Combine(folder, pattern)}\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                compact.StandardOutput.ReadToEnd();
                compact.WaitForExit();
            }

            Compress("lib0.dll");
            Assert.Null(WimlibTool.DetectSystemCompression(folder));

            Compress("*.dll");
            Assert.Equal("lzx", WimlibTool.DetectSystemCompression(folder));
            Assert.Equal(["apply", "-", "1", @"E:\", "--compact=lzx"], WimlibTool.ApplyArguments('e', "lzx"));
            Assert.Equal(["apply", "-", "1", @"E:\"], WimlibTool.ApplyArguments('e'));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task WimlibPump_KeepsDrainingTheCaptureSideAfterApplyExits()
    {
        // wimlib's apply exits once every file is written and leaves the trailing blob table unread; the pump
        // must keep reading the capture side to its end, or the capture blocks on a full pipe and the clone hangs.
        var source = new MemoryStream(new byte[5 * 1024 * 1024 + 123]);
        var target = new BreaksAfterStream(3 * 1024 * 1024);
        long lastProgress = 0;

        var copied = await WimlibTool.PumpAsync(source, target, done => lastProgress = done, TestContext.Current.CancellationToken);

        Assert.Equal(source.Length, source.Position);
        Assert.Equal(3 * 1024 * 1024, copied);
        Assert.Equal(copied, lastProgress);
    }

    /// <summary>A pipe whose reader leaves after <c>limit</c> bytes: every write past that fails like a broken pipe.</summary>
    private sealed class BreaksAfterStream(long limit) : Stream
    {
        private long _written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _written;
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (_written + count > limit)
                throw new IOException("The pipe is being closed.");
            _written += count;
        }
    }

    [Fact]
    public async Task RemapSystemDrive_PointsTheCopysCAtItsOwnPartitionOnly()
    {
        var source = Guid.Parse("{a1b2c3d4-0000-0000-0000-000000000001}");
        var copy = Guid.Parse("{11223344-5566-7788-99aa-bbccddeeff00}");
        byte[] sourceMapping = [.. "DMIO:ID:"u8, .. source.ToByteArray()];
        var log = new ListLog();

        var runner = new RecordingRunner();
        Assert.True(await SmallerDiskCloneService.RemapSystemDriveAsync(
            runner, new MappingReader(sourceMapping), 'w', source, copy, log, CancellationToken.None));
        Assert.Equal(3, runner.Calls.Count);
        Assert.Matches(@"^reg load HKLM\\PP_CLONE_[0-9a-f]{12} W:\\Windows\\System32\\config\\SYSTEM$", runner.Calls[0]);
        var mount = runner.Calls[0].Split(' ')[2];
        // "DMIO:ID:" then the GUID in its little-endian byte order, as Windows writes a GPT partition's entry.
        Assert.Equal($@"reg add {mount}\MountedDevices /v \DosDevices\C: /t REG_BINARY " +
                     "/d 444D494F3A49443A443322116655887799AABBCCDDEEFF00 /f", runner.Calls[1]);
        Assert.Equal($"reg unload {mount}", runner.Calls[2]);

        // A value naming any other partition, or no value, is left alone.
        var untouched = new RecordingRunner();
        byte[] otherMapping = [.. "DMIO:ID:"u8, .. copy.ToByteArray()];
        Assert.False(await SmallerDiskCloneService.RemapSystemDriveAsync(
            untouched, new MappingReader(otherMapping), 'W', source, copy, log, CancellationToken.None));
        Assert.False(await SmallerDiskCloneService.RemapSystemDriveAsync(
            untouched, new MappingReader(null), 'W', source, copy, log, CancellationToken.None));
        Assert.Empty(untouched.Calls);
    }

    [Fact]
    public async Task CloningTab_OntoASmallerDisk_SaysSoAndRefusesRescueModeBeforeAnyPrompt()
    {
        var service = new SimulatedDiskService();
        var disks = await service.GetDisksAsync();
        var dialog = new CountingDialog();
        var viewModel = new DiskCloningViewModel(new RecordingRunner(), service, new ActivityLog(), dialog)
        {
            CloneSourceDisk = disks.Single(d => d.Number == 1),
            CloneDestDisk = disks.Single(d => d.Number == 3),
            CloneRescueMode = true
        };

        Assert.Equal(LocExtension.Format("CloneDestSmaller", SizeUtil.Format(1_000_204_886_016), SizeUtil.Format(32_017_047_552)),
            viewModel.CloneSizeSummary);
        await viewModel.SectorCloneAsync();

        Assert.Equal(LocExtension.Get("CloneSmallerNoRescue"), Assert.Single(dialog.Errors));
        Assert.Equal(0, dialog.Confirmations);
    }

    private sealed class CountingDialog : IDialogService
    {
        public List<string> Errors { get; } = [];
        public int Confirmations { get; private set; }
        public void ShowInfo(string message, string title) { }
        public void ShowWarning(string message, string title) { }
        public void ShowError(string message, string title) => Errors.Add(message);
        public bool Confirm(string message, string title) { Confirmations++; return false; }
        public bool ConfirmWarning(string message, string title) { Confirmations++; return false; }
        public bool ConfirmDanger(string message, string title) { Confirmations++; return false; }
    }

    private sealed class ListLog : IActivityLog
    {
        public List<string> Messages { get; } = new();
        public void Log(string message) => Messages.Add(message);
    }

    private sealed class MappingReader(byte[]? mapping) : IOfflineSystemHiveReader
    {
        public OfflineSystemHiveFacts Read(char windowsDrive, IReadOnlyList<string> drivers, IActivityLog log) =>
            new("ControlSet001", [], mapping);
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        public List<string> Calls { get; } = new();

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("no diskpart here");

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("no PowerShell here");

        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
        {
            Calls.Add($"{fileName} {arguments}");
            return Task.FromResult("");
        }
    }
}
