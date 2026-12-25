namespace PartitionPilot;

/// <param name="Output">What MBR2GPT printed.</param>
/// <param name="BootEntriesNotRestored">The disk is GPT now, but MBR2GPT couldn't put back every boot
/// entry (its return code 100).</param>
/// <param name="SuspendedBitLockerVolumes">Encrypted volumes on the disk whose protection was suspended for
/// the conversion. Their TPM protector has to be re-created once Windows runs in UEFI mode.</param>
public sealed record Mbr2GptResult(
    string Output, bool BootEntriesNotRestored, IReadOnlyList<char> SuspendedBitLockerVolumes);

/// <summary>
/// Runs Windows' MBR2GPT for one disk. The conversion rewrites the partition table and installs UEFI boot
/// files, both of which BitLocker measures, so it is refused while protection is on for any volume of the
/// disk. Microsoft's rule is that protection has to be suspended first and the protectors re-created
/// afterwards; <see cref="BitLockerProtectorService"/> does the second half.
/// </summary>
public static class Mbr2GptService
{
    /// <summary>MBR2GPT's return code for "one or more volumes on the disk is encrypted".</summary>
    public const int EncryptedVolumeExitCode = 6;

    /// <summary>MBR2GPT's return code for "converted, but some boot entries couldn't be restored".</summary>
    public const int BootEntriesNotRestoredExitCode = 100;

    /// <summary>
    /// The refusal text when any volume of the disk has BitLocker protection on, or null when the
    /// conversion may go ahead. <paramref name="protectedTargets"/> comes from
    /// <see cref="IWmiDiskService.GetBitLockerProtectedTargetsAsync"/>.
    /// </summary>
    public static string? GetBitLockerBlock(int diskNumber, IReadOnlyCollection<string> protectedTargets)
    {
        if (protectedTargets.Count == 0)
            return null;

        return BitLockerPreflight.BuildBootChangeBlockedMessage(
                   CoreStrings.Format("OpMbr2Gpt", diskNumber), protectedTargets)
               + "\n\n" + CoreStrings.Get("BitLockerConversionSuspendHint");
    }

    /// <summary>MBR2GPT's return code for "the disk's geometry and layout don't meet the requirements".</summary>
    public const int LayoutRefusedExitCode = 7;

    /// <summary>
    /// Runs <c>/validate</c>. A refusal comes back as a result, not an exception, with the reasons the
    /// <paramref name="partitions"/> layout and MBR2GPT's own messages give; its raw output goes to the log.
    /// </summary>
    public static async Task<Mbr2GptValidation> ValidateAsync(
        IProcessRunner runner, int diskNumber, IReadOnlyList<PartitionInfo> partitions,
        IActivityLog? log = null, CancellationToken ct = default)
    {
        log?.Log($"Validating MBR to GPT conversion for Disk {diskNumber}...");
        try
        {
            var output = (await runner.RunExeAsync("mbr2gpt", $"/validate /disk:{diskNumber} /allowFullOS", log, ct: ct)).Trim();
            return new Mbr2GptValidation(Passed: true, output, []);
        }
        catch (ProcessExitException ex) when (ex.ExitCode == EncryptedVolumeExitCode)
        {
            throw new InvalidOperationException(CoreStrings.Format("Mbr2GptEncryptedVolume", diskNumber), ex);
        }
        catch (ProcessExitException ex)
        {
            return Refused(diskNumber, partitions, ex, log);
        }
    }

    private static Mbr2GptValidation Refused(
        int diskNumber, IReadOnlyList<PartitionInfo> partitions, ProcessExitException ex, IActivityLog? log)
    {
        // The layout rules explain only a layout refusal (7). Not being elevated (3) or a geometry read
        // error (5) says nothing about the partitions.
        var findings = Mbr2GptPrecheck.Merge(
            ex.ExitCode == LayoutRefusedExitCode ? Mbr2GptPrecheck.Check(diskNumber, partitions) : [],
            Mbr2GptPrecheck.FromOutput(diskNumber, ex.Detail));
        log?.Log($"MBR2GPT refused Disk {diskNumber} (return code {ex.ExitCode}). Its output:\n{ex.Detail}");
        log?.Log(findings.Count == 0
            ? "No known cause matched MBR2GPT's output."
            : $"Causes found: {string.Join(", ", findings.Select(f => f.Code))}");
        return new Mbr2GptValidation(Passed: false, ex.Detail, findings);
    }

    /// <param name="partitions">The disk's partitions, used to explain a layout refusal (return code 7).</param>
    public static async Task<Mbr2GptResult> ConvertAsync(
        IProcessRunner runner, int diskNumber, IReadOnlyCollection<string> protectedTargets,
        IActivityLog? log = null, CancellationToken ct = default, IReadOnlyList<PartitionInfo>? partitions = null)
    {
        if (GetBitLockerBlock(diskNumber, protectedTargets) is { } block)
        {
            log?.Log($"MBR to GPT conversion of Disk {diskNumber} blocked by BitLocker state: {string.Join("; ", protectedTargets)}");
            throw new InvalidOperationException(block);
        }

        var suspended = await FindEncryptedVolumesAsync(runner, diskNumber, log, ct);
        if (suspended.Count > 0)
        {
            log?.Log(
                $"BitLocker is suspended on {string.Join(", ", suspended.Select(letter => $"{letter}:"))}. " +
                "The TPM protector has to be re-created once Windows runs in UEFI mode.");
        }

        log?.Log($"Converting Disk {diskNumber} from MBR to GPT...");
        try
        {
            var output = (await runner.RunExeAsync("mbr2gpt", $"/convert /disk:{diskNumber} /allowFullOS", log, ct: ct)).Trim();
            return new Mbr2GptResult(output, BootEntriesNotRestored: false, suspended);
        }
        catch (ProcessExitException ex) when (ex.ExitCode == BootEntriesNotRestoredExitCode)
        {
            log?.Log($"MBR2GPT converted Disk {diskNumber} but couldn't restore every boot entry (return code 100).");
            return new Mbr2GptResult(ex.Detail, BootEntriesNotRestored: true, suspended);
        }
        catch (ProcessExitException ex) when (ex.ExitCode == EncryptedVolumeExitCode)
        {
            throw new InvalidOperationException(CoreStrings.Format("Mbr2GptEncryptedVolume", diskNumber), ex);
        }
        catch (ProcessExitException ex) when (ex.ExitCode == LayoutRefusedExitCode)
        {
            var refused = Refused(diskNumber, partitions ?? [], ex, log);
            throw new InvalidOperationException(Mbr2GptPrecheck.Describe(diskNumber, refused), ex);
        }
    }

    /// <summary>
    /// Lettered volumes of the disk that are BitLocker-encrypted. Called after the preflight, so their
    /// protection is suspended. A PC without the BitLocker cmdlets has none.
    /// </summary>
    private static async Task<IReadOnlyList<char>> FindEncryptedVolumesAsync(
        IProcessRunner runner, int diskNumber, IActivityLog? log, CancellationToken ct)
    {
        string text;
        try
        {
            text = await runner.RunPowerShellAsync(
                $"Get-Partition -DiskNumber {diskNumber} | Where-Object {{ $_.DriveLetter -match '^[A-Za-z]$' }} | ForEach-Object {{ " +
                "$v = Get-BitLockerVolume -MountPoint \"$($_.DriveLetter):\" -ErrorAction SilentlyContinue; " +
                "if ($v -and $v.VolumeStatus -ne 'FullyDecrypted') { $_.DriveLetter } }",
                log, ct);
        }
        catch (InvalidOperationException ex)
        {
            log?.Log($"Couldn't read which volumes of Disk {diskNumber} are BitLocker-encrypted: {ex.Message}");
            return [];
        }

        return text
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length == 1 && char.IsAsciiLetter(line[0]))
            .Select(line => char.ToUpperInvariant(line[0]))
            .Distinct()
            .ToList();
    }
}
