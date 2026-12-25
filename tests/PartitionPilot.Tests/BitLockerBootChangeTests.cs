namespace PartitionPilot.Tests;

[Collection(LocalizationCollection.Name)]
public sealed class BitLockerBootChangeTests
{
    [Fact]
    public async Task Mbr2Gpt_WithProtectionOn_RefusesByVolumeNameBeforeStartingTheTool()
    {
        var runner = new ScriptedRunner();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Mbr2GptService.ConvertAsync(
                runner, 0, ["C: BitLocker: On (XTS-AES-128, Unlocked)"], ct: TestContext.Current.CancellationToken));

        Assert.Contains(CoreStrings.Format("OpMbr2Gpt", 0), error.Message);
        Assert.Contains("C: BitLocker: On (XTS-AES-128, Unlocked)", error.Message);
        Assert.Contains("Suspend-BitLocker -MountPoint \"C:\" -RebootCount 0", error.Message);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Mbr2Gpt_SuspendedVolume_ConvertsAndNamesItForTheProtectorRenewal()
    {
        var runner = new ScriptedRunner { EncryptedLetters = "C\r\n" };

        var result = await Mbr2GptService.ConvertAsync(runner, 0, [], ct: TestContext.Current.CancellationToken);

        Assert.Equal(['C'], result.SuspendedBitLockerVolumes);
        Assert.False(result.BootEntriesNotRestored);
        Assert.Equal("mbr2gpt /convert /disk:0 /allowFullOS", runner.Calls[^1]);
    }

    [Fact]
    public async Task Mbr2Gpt_ReturnCodeSix_IsReportedInWords()
    {
        var runner = new ScriptedRunner { Mbr2GptExitCode = Mbr2GptService.EncryptedVolumeExitCode };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Mbr2GptService.ConvertAsync(runner, 2, [], ct: TestContext.Current.CancellationToken));

        Assert.Equal(CoreStrings.Format("Mbr2GptEncryptedVolume", 2), error.Message);
    }

    [Fact]
    public async Task Renew_InUefiMode_SuspendsDeletesAddsThenResumes_AndLogsEachStep()
    {
        var runner = new ScriptedRunner
        {
            Firmware = "UEFI",
            States = new Queue<string>(["FullyEncrypted|Off|Tpm,RecoveryPassword", "FullyEncrypted|On|Tpm,RecoveryPassword"])
        };
        var log = new Lines();

        var result = await BitLockerProtectorService.RenewTpmProtectorAsync(
            runner, 'c', log, TestContext.Current.CancellationToken);

        Assert.Equal(BitLockerRenewOutcome.Renewed, result.Outcome);
        Assert.Equal(
            [
                "manage-bde -protectors -disable C: -rebootcount 0",
                "manage-bde -protectors -delete C: -type tpm",
                "manage-bde -protectors -add C: -tpm",
                "Resume-BitLocker -MountPoint 'C:' -ErrorAction Stop | Out-Null"
            ],
            runner.Calls.Where(call => call.StartsWith("manage-bde", StringComparison.Ordinal) ||
                                       call.StartsWith("Resume-BitLocker", StringComparison.Ordinal)));
        Assert.Contains(log.Messages, line => line.StartsWith("Suspending BitLocker protection on C:", StringComparison.Ordinal));
        Assert.Contains(log.Messages, line => line.StartsWith("Deleting the old TPM protector on C:", StringComparison.Ordinal));
        Assert.Contains(log.Messages, line => line.StartsWith("Adding a new TPM protector on C:", StringComparison.Ordinal));
        Assert.Contains(log.Messages, line => line.StartsWith("Resuming BitLocker protection on C:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Renew_WhileStillInBiosMode_ChangesNothing()
    {
        var runner = new ScriptedRunner
        {
            Firmware = "Legacy",
            States = new Queue<string>(["FullyEncrypted|Off|Tpm,RecoveryPassword"])
        };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BitLockerProtectorService.RenewTpmProtectorAsync(runner, 'C', ct: TestContext.Current.CancellationToken));

        Assert.Equal(CoreStrings.Format("BitLockerRenewNeedsUefi", 'C'), error.Message);
        Assert.DoesNotContain(runner.Calls, call => call.StartsWith("manage-bde", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.Calls, call => call.StartsWith("Resume-BitLocker", StringComparison.Ordinal));
    }

    /// <summary>
    /// Answers the BitLocker state query from <see cref="States"/> in order, and records every command
    /// as one line: the PowerShell text, or "program arguments".
    /// </summary>
    private sealed class ScriptedRunner : IProcessRunner
    {
        public List<string> Calls { get; } = new();
        public string Firmware { get; init; } = "Legacy";
        public string EncryptedLetters { get; init; } = "";
        public int Mbr2GptExitCode { get; init; }
        public Queue<string> States { get; init; } = new();

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default)
        {
            Calls.Add(command);
            if (command == "$env:firmware_type")
                return Task.FromResult(Firmware + "\r\n");
            if (command.StartsWith("$v = Get-BitLockerVolume -MountPoint 'C:' -ErrorAction Stop;", StringComparison.Ordinal))
                return Task.FromResult(States.Dequeue() + "\r\n");
            if (command.StartsWith("Get-Partition -DiskNumber ", StringComparison.Ordinal) &&
                command.Contains("Get-BitLockerVolume", StringComparison.Ordinal))
                return Task.FromResult(EncryptedLetters);
            if (command.StartsWith("Resume-BitLocker ", StringComparison.Ordinal))
                return Task.FromResult("");

            throw new InvalidOperationException($"Unexpected PowerShell command: {command}");
        }

        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
        {
            Calls.Add($"{fileName} {arguments}");
            if (fileName == "mbr2gpt" && Mbr2GptExitCode != 0)
                throw new ProcessExitException(fileName, Mbr2GptExitCode, "MBR2GPT: Conversion failed");
            return Task.FromResult("done\r\n");
        }

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("Neither action runs diskpart.");
    }

    private sealed class Lines : IActivityLog
    {
        public List<string> Messages { get; } = new();
        public void Log(string message) => Messages.Add(message);
    }
}
