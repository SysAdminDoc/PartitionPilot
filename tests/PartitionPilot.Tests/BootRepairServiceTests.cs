namespace PartitionPilot.Tests;

[Collection(LocalizationCollection.Name)]
public sealed class BootRepairServiceTests
{
    private const string EspFilter = "$_.GptType -eq '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'";

    [Fact]
    public async Task Uefi_UsesTheEspOnTheWindowsVolumesOwnDisk()
    {
        // Disk 0 carries another Windows install whose ESP is already mounted at Z:. D: is on disk 1.
        var runner = new TwoDiskRunner(espOnDisk1: true);
        var log = new Lines();

        BootRepairResult result;
        await using (var cleanup = new OperationCleanupScope(log))
            result = await BootRepairService.RunAsync(runner, 'd', "BitLocker: Off", cleanup, log, TestContext.Current.CancellationToken);

        Assert.Equal(@"D:\Windows /s S: /f UEFI", result.BcdbootArguments);
        Assert.Equal(("bcdboot", @"D:\Windows /s S: /f UEFI"), Assert.Single(runner.Started));
        Assert.All(runner.Scripts.Where(script => script.Contains("PartitionAccessPath")),
            script => Assert.Contains("-DiskNumber 1 -PartitionNumber 2", script));
        Assert.Equal(
            @"Remove-PartitionAccessPath -DiskNumber 1 -PartitionNumber 2 -AccessPath 'S:\'",
            runner.Scripts[^1]);
    }

    [Fact]
    public async Task Uefi_WithNoEspOnThatDisk_StopsBeforeChangingAnything()
    {
        var runner = new TwoDiskRunner(espOnDisk1: false);
        var log = new Lines();

        await using var cleanup = new OperationCleanupScope(log);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BootRepairService.RunAsync(runner, 'D', null, cleanup, log, TestContext.Current.CancellationToken));

        Assert.Equal(CoreStrings.Format("BootRepairNoEsp", 1, 'D'), error.Message);
        Assert.Empty(runner.Started);
        Assert.DoesNotContain(runner.Scripts, script => script.Contains("Add-PartitionAccessPath"));
    }

    [Fact]
    public async Task BitLockerProtectionOn_RefusesByVolumeNameBeforeRunningAnything()
    {
        var runner = new TwoDiskRunner(espOnDisk1: true);
        var log = new Lines();

        await using var cleanup = new OperationCleanupScope(log);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => BootRepairService.RunAsync(
                runner, 'D', "BitLocker: On (XTS-AES-128, Unlocked)", cleanup, log, TestContext.Current.CancellationToken));

        Assert.Contains("D: BitLocker: On (XTS-AES-128, Unlocked)", error.Message);
        Assert.Contains(CoreStrings.Format("OpBootRepair", 'D'), error.Message);
        Assert.Empty(runner.Scripts);
        Assert.Empty(runner.Started);
    }

    [Fact]
    public async Task Uefi_WithThe2023CertificateInDb_InstallsTheBootExFiles_AndLogsTheChoice()
    {
        var runner = new TwoDiskRunner(espOnDisk1: true) { SecureBootAnswer = "True|True|False|Updated\r\n" };
        var log = new Lines();

        BootRepairResult result;
        await using (var cleanup = new OperationCleanupScope(log))
            result = await BootRepairService.RunAsync(runner, 'D', null, cleanup, log, TestContext.Current.CancellationToken);

        Assert.Equal(@"D:\Windows /s S: /f UEFI /bootex", result.BcdbootArguments);
        Assert.Equal(("bcdboot", @"D:\Windows /s S: /f UEFI /bootex"), Assert.Single(runner.Started));
        Assert.Contains(log.Messages, line => line.StartsWith("Using the bootex boot files", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Uefi_WithoutThe2023CertificateInDb_KeepsTheStandardFiles()
    {
        var runner = new TwoDiskRunner(espOnDisk1: true) { SecureBootAnswer = "True|False|False|NotStarted\r\n" };
        var log = new Lines();

        BootRepairResult result;
        await using (var cleanup = new OperationCleanupScope(log))
            result = await BootRepairService.RunAsync(runner, 'D', null, cleanup, log, TestContext.Current.CancellationToken);

        Assert.Equal(@"D:\Windows /s S: /f UEFI", result.BcdbootArguments);
        Assert.Contains(log.Messages, line => line.StartsWith("Using the standard boot files", StringComparison.Ordinal));
    }

    /// <summary>
    /// Disk 0 has an ESP mounted at Z: (partition 1). Disk 1 holds D: and, when asked for, an ESP with no
    /// letter as partition 2. A query that isn't limited to one disk sees disk 0's ESP first.
    /// </summary>
    private sealed class TwoDiskRunner(bool espOnDisk1) : IProcessRunner
    {
        public List<string> Scripts { get; } = new();
        public List<(string File, string Arguments)> Started { get; } = new();

        /// <summary>The answer to the Secure Boot query. Left null, the query fails as it does on a BIOS PC.</summary>
        public string? SecureBootAnswer { get; init; }

        public Task<string> RunPowerShellAsync(string command, IActivityLog? log = null, CancellationToken ct = default)
        {
            Scripts.Add(command);
            if (command == SecureBootService.Query && SecureBootAnswer is not null)
                return Task.FromResult(SecureBootAnswer);
            if (command == "$env:firmware_type")
                return Task.FromResult("UEFI\r\n");
            if (command == "(Get-Partition -DriveLetter 'D').DiskNumber")
                return Task.FromResult("1\r\n");
            if (command.StartsWith("Add-PartitionAccessPath -DiskNumber 1 -PartitionNumber 2 ", StringComparison.Ordinal))
                return Task.FromResult("S\r\n");
            if (command.StartsWith("Remove-PartitionAccessPath ", StringComparison.Ordinal))
                return Task.FromResult("");
            if (command.Contains(EspFilter, StringComparison.Ordinal))
            {
                if (command.Contains("Get-Partition -DiskNumber 1 |", StringComparison.Ordinal))
                    return Task.FromResult(espOnDisk1 ? "2|\r\n" : "\r\n");
                return Task.FromResult(command.Contains("\"$($esp.PartitionNumber)|", StringComparison.Ordinal) ? "1|Z\r\n" : "Z\r\n");
            }

            throw new InvalidOperationException($"Unexpected PowerShell command: {command}");
        }

        public Task<string> RunExeAsync(string fileName, string arguments, IActivityLog? log = null,
            bool ignoreStderrOnSuccess = false, CancellationToken ct = default)
        {
            // The real bcdboot prints its help and exits with code 87.
            if (arguments == "/?")
                throw new ProcessExitException(fileName, 87, "  /bootex    Use the bootex binaries for servicing if necessary conditions are met.");

            Started.Add((fileName, arguments));
            return Task.FromResult("Boot files successfully created.\r\n");
        }

        public Task<string> RunDiskpartAsync(string script, IActivityLog? log = null, CancellationToken ct = default) =>
            throw new InvalidOperationException("Boot repair doesn't run diskpart.");
    }

    private sealed class Lines : IActivityLog
    {
        public List<string> Messages { get; } = new();
        public void Log(string message) => Messages.Add(message);
    }
}
