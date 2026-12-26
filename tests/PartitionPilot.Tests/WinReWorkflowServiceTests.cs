namespace PartitionPilot.Tests;

public class WinReWorkflowServiceTests
{
    private const long Mib = 1024 * 1024;
    private const long WindowsOffset = 128 * Mib;
    private const long WindowsSize = 100L * 1024 * Mib;
    private const long RecoverySize = 750 * Mib;
    private const string ReagentcEnabled = """
        Windows RE status:         Enabled
        Windows RE location:       \\?\GLOBALROOT\device\harddisk0\partition4\Recovery\WindowsRE
        Recovery image location:   \\?\GLOBALROOT\device\harddisk0\partition5\RecoveryImage
        REAGENTC.EXE: Operation Successful.
        """;

    [Fact]
    public async Task MakeRoom_RunsTheKbStepsInOrder_AndReportsTheNewRecoveryPartition()
    {
        var layout = Layout(isGpt: true);
        var shrunkWindowsEnd = WindowsOffset + WindowsSize - 250 * Mib;
        var runner = new ScriptedRunner(new()
        {
            [WinReWorkflowService.VolumeFreeQuery(0, 4)] = $"{80 * Mib}|{RecoverySize}",
            [WinReWorkflowService.SupportedSizeQuery(0, 3)] = $"{WindowsSize - 10L * 1024 * Mib}|{WindowsSize}",
            [WinReWorkflowService.FileExistsQuery(@"C:\Windows\System32\Recovery\Winre.wim")] = "true",
            [WinReWorkflowService.ExtentQuery(0, 3)] = $"{WindowsOffset}|{WindowsSize - 250 * Mib}",
            [WinReWorkflowService.ExtentQuery(0, 4)] = $"{shrunkWindowsEnd}|{RecoverySize + 250 * Mib}"
        });

        var result = await WinReWorkflowService.RunAsync(WinReAction.MakeRoom, layout, runner, new NullLog());

        Assert.Equal(
        [
            "reagentc /info",
            "ps " + WinReWorkflowService.VolumeFreeQuery(0, 4),
            "ps " + WinReWorkflowService.SupportedSizeQuery(0, 3),
            "reagentc /disable",
            "ps " + WinReWorkflowService.FileExistsQuery(@"C:\Windows\System32\Recovery\Winre.wim"),
            "diskpart select disk 0|select partition 3|shrink desired=250 minimum=250|select partition 4|delete partition override",
            "ps " + WinReWorkflowService.ExtentQuery(0, 3),
            $"diskpart select disk 0|create partition primary offset={shrunkWindowsEnd / 1024} id=de94bba4-06d1-4d40-a16a-bfd50179d6ac" +
                "|gpt attributes=0x8000000000000001|format quick fs=ntfs label=\"Windows RE tools\"",
            "reagentc /enable",
            "reagentc /info",
            "ps " + WinReWorkflowService.ExtentQuery(0, 4)
        ], runner.Calls);
        Assert.True(result.WinReOnRecoveryPartition);
        Assert.Equal(RecoverySize + 250 * Mib, result.RecoverySizeBytes);
    }

    [Fact]
    public async Task MoveToEnd_OnMbr_GivesWindowsTheSpaceBehindRecovery_AndRebuildsItAtTheEnd()
    {
        var layout = Layout(isGpt: false);
        const long freeBehind = 20L * 1024 * Mib;
        var grownWindowsEnd = WindowsOffset + WindowsSize + freeBehind;
        var runner = new ScriptedRunner(new()
        {
            [WinReWorkflowService.SupportedSizeQuery(0, 4)] = $"{RecoverySize}|{RecoverySize + freeBehind}",
            [WinReWorkflowService.FileExistsQuery(@"C:\Windows\System32\Recovery\Winre.wim")] = "true",
            [WinReWorkflowService.ExtentQuery(0, 3)] = $"{WindowsOffset}|{WindowsSize + freeBehind}",
            [WinReWorkflowService.ExtentQuery(0, 4)] = $"{grownWindowsEnd}|{RecoverySize}"
        });

        var result = await WinReWorkflowService.RunAsync(WinReAction.MoveToEnd, layout, runner, new NullLog());

        Assert.Equal(
        [
            "reagentc /info",
            "ps " + WinReWorkflowService.SupportedSizeQuery(0, 4),
            "reagentc /disable",
            "ps " + WinReWorkflowService.FileExistsQuery(@"C:\Windows\System32\Recovery\Winre.wim"),
            "diskpart select disk 0|select partition 4|delete partition override",
            "diskpart select disk 0|select partition 3|extend size=20480",
            "ps " + WinReWorkflowService.ExtentQuery(0, 3),
            $"diskpart select disk 0|create partition primary offset={grownWindowsEnd / 1024} id=27|format quick fs=ntfs label=\"Windows RE tools\"",
            "reagentc /enable",
            "reagentc /info",
            "ps " + WinReWorkflowService.ExtentQuery(0, 4)
        ], runner.Calls);
        Assert.Equal(freeBehind, result.WindowsGrowthBytes);
        Assert.Contains(SizeUtil.Format(freeBehind), result.Summary());
    }

    [Fact]
    public async Task AFailedPartitionStep_StillTurnsWindowsReBackOn()
    {
        var runner = new ScriptedRunner(new()
        {
            [WinReWorkflowService.VolumeFreeQuery(0, 4)] = $"{80 * Mib}|{RecoverySize}",
            [WinReWorkflowService.SupportedSizeQuery(0, 3)] = $"{WindowsSize - 10L * 1024 * Mib}|{WindowsSize}",
            [WinReWorkflowService.FileExistsQuery(@"C:\Windows\System32\Recovery\Winre.wim")] = "true"
        })
        { FailDiskpart = true };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WinReWorkflowService.RunAsync(WinReAction.MakeRoom, Layout(isGpt: true), runner, new NullLog()));

        Assert.Contains("shrink failed", ex.Message);
        Assert.Equal("reagentc /enable", runner.Calls[^1]);
    }

    [Fact]
    public async Task MakeRoom_LeavesARecoveryPartitionThatAlreadyHasRoomAlone()
    {
        var runner = new ScriptedRunner(new()
        {
            [WinReWorkflowService.VolumeFreeQuery(0, 4)] = $"{645 * Mib}|{RecoverySize}"
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WinReWorkflowService.RunAsync(WinReAction.MakeRoom, Layout(isGpt: true), runner, new NullLog()));

        Assert.Contains(SizeUtil.Format(645 * Mib), ex.Message);
        Assert.Equal(["reagentc /info", "ps " + WinReWorkflowService.VolumeFreeQuery(0, 4)], runner.Calls);
    }

    [Theory]
    [InlineData("bitlocker")]
    [InlineData("gap")]
    [InlineData("not-running")]
    [InlineData("between")]
    public void CheckLayout_RefusesWhatTheWorkflowCantSafelyChange(string problem)
    {
        var disk = new DiskInfo { Number = 0, PartitionStyle = "GPT" };
        var windows = Windows();
        var recovery = Recovery();
        var partitions = new List<PartitionInfo> { windows, recovery };
        var running = 'C';
        switch (problem)
        {
            case "bitlocker":
                windows.EncryptionStatus = "BitLocker: On";
                break;
            case "gap":
                recovery.Offset += 64 * Mib;
                break;
            case "not-running":
                running = 'X';
                break;
            case "between":
                recovery.Offset += 16 * Mib;
                partitions.Add(new PartitionInfo { DiskNumber = 0, PartitionNumber = 5, Offset = WindowsOffset + WindowsSize, Size = 16 * Mib });
                break;
        }

        var refusal = WinReWorkflowService.CheckLayout(disk, partitions, recovery, running, out var layout);

        Assert.NotNull(refusal);
        Assert.Null(layout);
    }

    [Fact]
    public void CheckLayout_AcceptsRecoveryRightAfterTheRunningWindows()
    {
        var disk = new DiskInfo { Number = 0, PartitionStyle = "GPT" };
        var recovery = Recovery();

        Assert.Null(WinReWorkflowService.CheckLayout(disk, [Windows(), recovery], recovery, 'c', out var layout));
        Assert.Equal(3, layout!.Windows.PartitionNumber);
    }

    private static PartitionInfo Windows() => new()
    {
        DiskNumber = 0, PartitionNumber = 3, DriveLetter = 'C', Type = "Basic", FileSystem = "NTFS", Offset = WindowsOffset, Size = WindowsSize
    };

    private static PartitionInfo Recovery() => new()
    {
        DiskNumber = 0, PartitionNumber = 4, Type = "Recovery", FileSystem = "NTFS", Offset = WindowsOffset + WindowsSize, Size = RecoverySize
    };

    private static WinReLayout Layout(bool isGpt) => new(0, isGpt, Windows(), Recovery());

    private sealed class NullLog : IActivityLog
    {
        public void Log(string message) { }
    }

    /// <summary>Records every call in order; diskpart scripts are flattened to one line joined by "|".</summary>
    private sealed class ScriptedRunner(Dictionary<string, string> powerShell) : IProcessRunner
    {
        public List<string> Calls { get; } = [];
        public bool FailDiskpart { get; init; }

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default)
        {
            Calls.Add("diskpart " + string.Join("|", script.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)));
            if (FailDiskpart)
                throw new InvalidOperationException("diskpart error: shrink failed");
            return Task.FromResult("DiskPart successfully completed the operation.");
        }

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default)
        {
            Calls.Add("ps " + command);
            Assert.True(powerShell.TryGetValue(command, out var answer), $"Unexpected PowerShell command: {command}");
            return Task.FromResult(answer!);
        }

        public Task<string> RunExeAsync(
            string fileName, string arguments, IActivityLog? log = null, bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
        {
            Assert.Equal("reagentc", fileName);
            Calls.Add($"reagentc {arguments}");
            return Task.FromResult(arguments == "/info" ? ReagentcEnabled : "REAGENTC.EXE: Operation Successful.");
        }
    }
}
