namespace PartitionPilot.Tests;

/// <summary>
/// MBR2GPT refusals get a plain cause and a next step: from the app's own partition list (two Active
/// partitions, four primaries, an extended partition) and from MBR2GPT's message when the list doesn't explain it.
/// </summary>
public class Mbr2GptPrecheckTests
{
    private const long MB = 1024 * 1024;

    private static PartitionInfo Part(int number, long offsetMb, long sizeMb, int mbrType = 0x07,
        bool active = false, bool system = false, bool boot = false) => new()
    {
        PartitionNumber = number,
        Offset = offsetMb * MB,
        Size = sizeMb * MB,
        MbrType = mbrType,
        Type = MbrPartitionTypes.Map(mbrType),
        IsActive = active,
        IsSystem = system,
        IsBoot = boot,
        DiskNumber = 0
    };

    [Fact]
    public void LayoutFindingsNameTheCauseAndOfferTheActiveFix()
    {
        var twoActive = new List<PartitionInfo>
        {
            Part(1, 1, 500, active: true, system: true),
            Part(2, 501, 20_000, active: true),
            Part(3, 20_501, 200_000, boot: true)
        };
        var active = Assert.Single(Mbr2GptPrecheck.Check(0, twoActive));
        Assert.Equal("MultipleActive", active.Code);
        Assert.Equal([2], active.ClearActivePartitions);
        Assert.Equal(CoreStrings.Format("Mbr2GptActiveFix", 1, "2"), active.NextStep);

        var fourPrimaries = new List<PartitionInfo>
        {
            Part(1, 1, 500, active: true, system: true),
            Part(2, 501, 100_000, boot: true),
            Part(3, 100_501, 50_000),
            Part(4, 150_501, 600, mbrType: MbrPartitionTypes.WindowsRecovery)
        };
        var tooMany = Assert.Single(Mbr2GptPrecheck.Check(0, fourPrimaries));
        Assert.Equal("TooManyPrimaries", tooMany.Code);
        Assert.Empty(tooMany.ClearActivePartitions);
        Assert.Equal("Recovery", fourPrimaries[3].Type);

        var withExtended = new List<PartitionInfo>
        {
            Part(1, 1, 500, active: true, system: true),
            Part(2, 1_024, 100_000, mbrType: MbrPartitionTypes.ExtendedLba),
            Part(5, 1_025, 99_000)
        };
        MbrPartitionTypes.MarkLogical(withExtended);
        Assert.True(withExtended[2].IsLogical);
        var extended = Assert.Single(Mbr2GptPrecheck.Check(0, withExtended));
        Assert.Equal("Extended", extended.Code);

        // A GPT disk's partitions carry no MBR type, so four of them and no Active flag mean nothing here.
        var gpt = fourPrimaries.Select(p => new PartitionInfo { PartitionNumber = p.PartitionNumber, Offset = p.Offset }).ToList();
        Assert.Empty(Mbr2GptPrecheck.Check(0, gpt));
    }

    [Fact]
    public async Task RefusedValidationShowsTheMappedReasonAndLogsTheRawOutput()
    {
        const string raw = "MBR2GPT: Attempting to validate disk 0\r\nMBR2GPT: Retrieving layout of disk\r\n" +
                           "ValidateLayout: Wrong boot partition count, expected 1 but found 2.\r\n" +
                           "MBR2GPT: Validation failed";
        var log = new ListLog();
        var cleanLayout = new List<PartitionInfo> { Part(1, 1, 500, active: true, system: true), Part(2, 501, 100_000, boot: true) };

        var validation = await Mbr2GptService.ValidateAsync(new RefusingRunner(raw), 0, cleanLayout, log);

        Assert.False(validation.Passed);
        var finding = Assert.Single(validation.Findings);
        Assert.Equal("MultipleActive", finding.Code);
        var shown = Mbr2GptPrecheck.Describe(0, validation);
        Assert.Contains(CoreStrings.Format("Mbr2GptOutputActiveCause", 0), shown);
        Assert.Contains(CoreStrings.Get("Mbr2GptActiveFixUnknown"), shown);
        Assert.Contains(log.Lines, line => line.Contains("ValidateLayout: Wrong boot partition count", StringComparison.Ordinal));
    }

    private sealed class ListLog : IActivityLog
    {
        public List<string> Lines { get; } = new();
        public void Log(string message) => Lines.Add(message);
    }

    private sealed class RefusingRunner(string output) : IProcessRunner
    {
        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
        {
            Assert.Equal("mbr2gpt", fileName);
            Assert.StartsWith("/validate /disk:0", arguments);
            throw new ProcessExitException(fileName, Mbr2GptService.LayoutRefusedExitCode, output);
        }

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("diskpart isn't expected here");

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("PowerShell isn't expected here");
    }
}
