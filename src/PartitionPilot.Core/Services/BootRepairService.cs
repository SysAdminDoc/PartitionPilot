using System.Globalization;

namespace PartitionPilot;

public sealed record BootRepairResult(string BcdbootArguments, string Output);

/// <summary>
/// Rebuilds the boot files of one Windows installation with bcdboot. On UEFI the files go to the EFI
/// System Partition on the same disk as that Windows volume, never to one found on another disk: with two
/// Windows disks, or a clone still attached, the first ESP Windows lists can belong to the other install.
/// </summary>
public static class BootRepairService
{
    public const string EfiSystemPartitionGptType = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";

    /// <summary>
    /// The refusal text when BitLocker protection is on (or can't be read) for the Windows volume, or null
    /// when boot repair may go ahead. New boot files change what BitLocker measures at startup, so with
    /// protection on the next restart would stop at the recovery key prompt.
    /// </summary>
    public static string? GetBitLockerBlock(char windowsDrive, string? encryptionStatus)
    {
        if (!BitLockerPreflight.RequiresSuspensionForMutation(encryptionStatus))
            return null;

        windowsDrive = ProcessRunner.ValidateDriveLetter(windowsDrive);
        return BitLockerPreflight.BuildBootChangeBlockedMessage(
            CoreStrings.Format("OpBootRepair", windowsDrive),
            new[] { $"{windowsDrive}: {BitLockerPreflight.Describe(encryptionStatus)}" });
    }

    /// <param name="encryptionStatus">The BitLocker state of <paramref name="windowsDrive"/> as
    /// <see cref="IWmiDiskService.GetBitLockerStatusAsync"/> reports it, or null when it reports none.</param>
    public static async Task<BootRepairResult> RunAsync(
        IProcessRunner runner, char windowsDrive, string? encryptionStatus, OperationCleanupScope cleanup,
        IActivityLog? log = null, CancellationToken ct = default)
    {
        windowsDrive = ProcessRunner.ValidateDriveLetter(windowsDrive);
        if (GetBitLockerBlock(windowsDrive, encryptionStatus) is { } block)
        {
            log?.Log($"Boot repair for {windowsDrive}: blocked by BitLocker state: {BitLockerPreflight.Describe(encryptionStatus)}");
            throw new InvalidOperationException(block);
        }

        log?.Log($"Running boot repair for {windowsDrive}:...");

        var firmware = (await runner.RunPowerShellAsync("$env:firmware_type", log, ct)).Trim();
        log?.Log($"Firmware type: {firmware}");

        string arguments;
        if (firmware.Equals("UEFI", StringComparison.OrdinalIgnoreCase))
        {
            var efiLetter = await MountEfiSystemPartitionAsync(runner, windowsDrive, cleanup, log, ct);
            log?.Log($"EFI System Partition at {efiLetter}:");
            var bootEx = await ShouldUseBootExAsync(runner, log, ct);
            arguments = $"{windowsDrive}:\\Windows /s {efiLetter}: /f UEFI{(bootEx ? " /bootex" : "")}";
        }
        else
        {
            log?.Log("Detected BIOS firmware, using legacy boot repair.");
            arguments = $"{windowsDrive}:\\Windows /s {windowsDrive}: /f BIOS";
        }

        var output = (await runner.RunExeAsync("bcdboot", arguments, log, ct: ct)).Trim();
        log?.Log($"Boot repair result: {output}");
        return new BootRepairResult(arguments, output);
    }

    /// <summary>
    /// Whether bcdboot gets /bootex, which installs the boot files signed with Windows UEFI CA 2023
    /// instead of the 2011-signed ones. That needs the certificate in this PC's Secure Boot DB, or the
    /// firmware would refuse the new boot manager, and a bcdboot new enough to know the switch.
    /// </summary>
    private static async Task<bool> ShouldUseBootExAsync(IProcessRunner runner, IActivityLog? log, CancellationToken ct)
    {
        var secureBoot = await SecureBootService.ReadAsync(runner, log, ct);
        if (secureBoot.WindowsUefiCa2023InDb != true)
        {
            log?.Log(secureBoot.WindowsUefiCa2023InDb == false
                ? "Using the standard boot files: the firmware's Secure Boot DB doesn't list Windows UEFI CA 2023."
                : "Using the standard boot files: the firmware's Secure Boot DB couldn't be read.");
            return false;
        }

        // bcdboot prints its help and exits with a non-zero code, so the text may arrive either way.
        string help;
        try
        {
            help = await runner.RunExeAsync("bcdboot", "/?", ct: ct);
        }
        catch (ProcessExitException ex)
        {
            help = ex.Detail;
        }

        if (!help.Contains("/bootex", StringComparison.OrdinalIgnoreCase))
        {
            log?.Log("Using the standard boot files: this Windows' bcdboot has no /bootex switch.");
            return false;
        }

        log?.Log("Using the bootex boot files, signed with Windows UEFI CA 2023: the firmware's Secure Boot DB lists that certificate.");
        return true;
    }

    /// <summary>
    /// The drive letter of the ESP on the disk that holds <paramref name="windowsDrive"/>. An ESP without
    /// a letter gets a temporary one, which <paramref name="cleanup"/> removes again.
    /// </summary>
    private static async Task<char> MountEfiSystemPartitionAsync(
        IProcessRunner runner, char windowsDrive, OperationCleanupScope cleanup,
        IActivityLog? log, CancellationToken ct)
    {
        var diskText = (await runner.RunPowerShellAsync(
            $"(Get-Partition -DriveLetter '{windowsDrive}').DiskNumber", log, ct)).Trim();
        if (!int.TryParse(diskText, NumberStyles.None, CultureInfo.InvariantCulture, out var disk))
            throw new InvalidOperationException(CoreStrings.Format("BootRepairDiskNotFound", windowsDrive));

        log?.Log($"{windowsDrive}: is on disk {disk}. Locating that disk's EFI System Partition...");
        var espText = (await runner.RunPowerShellAsync(
            $"$esp = Get-Partition -DiskNumber {disk} | Where-Object {{ $_.GptType -eq '{EfiSystemPartitionGptType}' }} | Select-Object -First 1; " +
            "if ($esp) { \"$($esp.PartitionNumber)|$(if ($esp.DriveLetter -match '^[A-Za-z]$') { $esp.DriveLetter })\" }",
            log, ct)).Trim();

        var parts = espText.Split('|');
        if (parts.Length != 2 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var partition))
        {
            throw new InvalidOperationException(CoreStrings.Format("BootRepairNoEsp", disk, windowsDrive));
        }

        if (TryParseLetter(parts[1], out var letter))
            return letter;

        log?.Log("EFI partition has no drive letter, assigning a temporary letter...");
        var assigned = (await runner.RunPowerShellAsync(
            $"Add-PartitionAccessPath -DiskNumber {disk} -PartitionNumber {partition} -AssignDriveLetter; " +
            $"(Get-Partition -DiskNumber {disk} -PartitionNumber {partition}).DriveLetter",
            log, ct)).Trim();
        if (!TryParseLetter(assigned, out letter))
            throw new InvalidOperationException(CoreStrings.Format("BootRepairEspNotMounted", disk));

        var accessPath = $"{letter}:\\";
        var remove =
            $"Remove-PartitionAccessPath -DiskNumber {disk} -PartitionNumber {partition} " +
            $"-AccessPath {ProcessRunner.EscapePowerShellString(accessPath)}";
        cleanup.Register(
            $"Remove temporary EFI access path {accessPath}",
            () => runner.RunPowerShellAsync(remove, log),
            $"Run Remove-PartitionAccessPath for {accessPath} from an elevated PowerShell session.");
        return letter;
    }

    private static bool TryParseLetter(string text, out char letter)
    {
        letter = text.Length == 1 ? char.ToUpperInvariant(text[0]) : default;
        return letter is >= 'A' and <= 'Z';
    }
}
