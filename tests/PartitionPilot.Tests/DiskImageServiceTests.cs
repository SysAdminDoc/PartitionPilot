namespace PartitionPilot.Tests;

// Capture and restore run every step through the process runner, so a recording runner shows the exact
// commands in order without touching a disk. The restore target is the stub's disk 1, whose partitions
// carry no drive letters, so the clear never locks a real volume. Both refuse in a simulated session,
// so they share the guard's collection.
[Collection(SimulationGuardCollection.Name)]
public sealed class DiskImageServiceTests : IDisposable
{
    private const string ShadowDevice = @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy9";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pp_image_{Guid.NewGuid():N}");

    public DiskImageServiceTests()
    {
        Directory.CreateDirectory(_dir);
        SimulationGuard.IsActive = false;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    [Fact]
    public async Task Capture_GivesTheNewVhdxAVolumeAndCopiesFromTheShadowCopy()
    {
        var image = Path.Combine(_dir, "backup.vhdx");
        await File.WriteAllBytesAsync(image, new byte[4096], TestContext.Current.CancellationToken);
        var runner = new RecordingRunner(command =>
            command.StartsWith("exe vssadmin", StringComparison.Ordinal) ? HealthyWriters
            : command.Contains("ExpandProperty Size", StringComparison.Ordinal) ? "10737418240"
            : command.Contains("Get-Disk | Where-Object", StringComparison.Ordinal) ? "v"
            : "");
        var shadows = new FakeShadowCopies();
        var log = new ListLog();

        var result = await DiskImageService.CaptureAsync(
            new ImageCaptureRequest('d', image, null, "1.0.0"), runner, shadows, log, ct: TestContext.Current.CancellationToken);

        Assert.NotNull(result);
        Assert.True(result.FromShadowCopy);
        Assert.Equal(image, result.ImagePath);
        Assert.Equal(['D'], shadows.Created);
        Assert.Equal(["{shadow-9}"], shadows.Deleted);

        var steps = runner.Calls;
        Assert.Equal(6, steps.Count);
        Assert.Equal("exe vssadmin list writers", steps[0]);
        Assert.Equal("ps (Get-Partition -DriveLetter 'D' | Select-Object -ExpandProperty Size)", steps[1]);
        // 10 GiB of volume plus 300 MB for the GPT reserved partition and tables. Attached on its own a
        // new virtual disk is blank, so it gets a partition table, an NTFS volume and a letter first.
        Assert.Equal(
            $"diskpart create vdisk file=\"{image}\" maximum=10540 type=expandable\n" +
            $"select vdisk file=\"{image}\"\nattach vdisk\nconvert gpt\ncreate partition primary\n" +
            "format fs=ntfs quick label=\"PartitionPilot\"\nassign",
            steps[2].Replace("\r\n", "\n"));
        Assert.StartsWith("ps (Get-Disk | Where-Object { $_.Location -like ('*' + 'backup.vhdx' + '*') }", steps[3]);
        // Robocopy can't open the \\?\GLOBALROOT path itself (ERROR 53), so it reads a folder link to the shadow
        // copy, which is removed once the copy is done.
        Assert.Equal([ShadowDevice + "\\"], shadows.Exposed);
        Assert.StartsWith($"exe robocopy \"{FakeShadowCopies.Folder.TrimEnd('\\')}\" \"V:\\\\\" /MIR", steps[4]);
        Assert.DoesNotContain("GLOBALROOT", steps[4], StringComparison.Ordinal);
        Assert.Equal([FakeShadowCopies.Folder], shadows.Removed);
        Assert.Equal($"diskpart select vdisk file=\"{image}\"\ndetach vdisk", steps[5].Replace("\r\n", "\n"));
        Assert.True(File.Exists(DiskImageManifestService.GetManifestPath(image)));
    }

    [Fact]
    public async Task Restore_ClearsTheDiskThenAppliesTheWimToOneNewVolume()
    {
        var wmi = new StubWmiService();
        var target = (await wmi.GetDisksAsync()).Single();
        var image = Path.Combine(_dir, "backup.wim");
        var runner = new RecordingRunner(command =>
            command.StartsWith("ps (Get-Partition -DiskNumber 1 |", StringComparison.Ordinal) ? "F\r\n" : "");
        var log = new ListLog();
        var stages = new List<ImageStage>();

        var result = await DiskImageService.RestoreAsync(
            target, image, runner, wmi, new PartitionTableBackup(wmi, log, Path.Combine(_dir, "snapshots")), log,
            stages.Add, TestContext.Current.CancellationToken);

        Assert.Equal(
        [
            "ps Clear-Disk -Number 1 -RemoveData -RemoveOEM -Confirm:$false",
            "ps Initialize-Disk -Number 1 -PartitionStyle GPT -Confirm:$false",
            "ps New-Partition -DiskNumber 1 -UseMaximumSize -AssignDriveLetter | Format-Volume -FileSystem NTFS -Confirm:$false",
            "ps (Get-Partition -DiskNumber 1 | Where-Object { $_.DriveLetter } | Select-Object -First 1).DriveLetter",
            $"exe dism.exe /Apply-Image /ImageFile:\"{image}\" /ApplyDir:F:\\ /Index:1 /CheckIntegrity /Verify"
        ], runner.Calls);
        Assert.Equal('F', result.WindowsDrive);
        Assert.True(File.Exists(result.SnapshotPath));
        Assert.Equal([ImageStage.SavingSnapshot, ImageStage.ClearingTarget, ImageStage.ApplyingWim], stages);
    }

    private const string HealthyWriters = """
        Writer name: 'System Writer'
           Writer Id: {e8132975-6f93-4464-a53e-1050253ae220}
           Writer Instance Id: {7848396d-00b1-47cd-8ba9-769b7ce402d2}
           State: [1] Stable
           Last error: No error
        """;

    // The window's ActivityLog wants its dispatcher thread, which these tests don't have.
    private sealed class ListLog : IActivityLog
    {
        public List<string> Messages { get; } = new();
        public void Log(string message) => Messages.Add(message);
    }

    private sealed class RecordingRunner(Func<string, string> answer) : IProcessRunner
    {
        public List<string> Calls { get; } = new();

        private Task<string> Record(string call)
        {
            Calls.Add(call);
            return Task.FromResult(answer(call));
        }

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            Record("diskpart " + script);

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default) =>
            Record("ps " + command);

        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default) =>
            Record($"exe {fileName} {arguments}");
    }

    private sealed class FakeShadowCopies : IShadowCopyProvider
    {
        public const string Folder = @"C:\Temp\PartitionPilot-shadow-test\";
        public List<char> Created { get; } = new();
        public List<string> Deleted { get; } = new();
        public List<string> Exposed { get; } = new();
        public List<string> Removed { get; } = new();

        public string ExposeAsFolder(string deviceObject)
        {
            Exposed.Add(deviceObject);
            return Folder;
        }

        public void RemoveFolder(string folder) => Removed.Add(folder);

        public Task<ShadowCopyCreateResult> CreateAsync(char volumeLetter, CancellationToken ct = default)
        {
            Created.Add(volumeLetter);
            return Task.FromResult(new ShadowCopyCreateResult("{shadow-9}", ShadowDevice));
        }

        public Task DeleteAsync(string shadowCopyId, CancellationToken ct = default)
        {
            Deleted.Add(shadowCopyId);
            return Task.CompletedTask;
        }
    }
}
