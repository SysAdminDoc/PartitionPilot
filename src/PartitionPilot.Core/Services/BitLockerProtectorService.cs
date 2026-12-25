namespace PartitionPilot;

public enum BitLockerRenewOutcome
{
    /// <summary>The volume isn't encrypted, so nothing was changed.</summary>
    NotEncrypted,

    /// <summary>The volume starts with a password or startup key and has no TPM protector to re-create.</summary>
    NothingToRecreate,

    /// <summary>The TPM protector was re-created and protection is on.</summary>
    Renewed
}

public sealed record BitLockerRenewResult(BitLockerRenewOutcome Outcome, string Message);

/// <summary>
/// Re-creates the TPM protector of a BitLocker volume and turns protection back on. This is the step
/// Microsoft asks for after MBR2GPT: a TPM protector made while Windows ran in legacy BIOS mode is tied to
/// the BIOS set of startup measurements, and the PC measures a different set once it starts in UEFI mode.
/// </summary>
public static class BitLockerProtectorService
{
    private static readonly string[] TpmWithSecretProtectors = ["TpmPin", "TpmStartupKey", "TpmPinStartupKey"];

    private sealed record VolumeState(string VolumeStatus, bool ProtectionOn, HashSet<string> Protectors);

    /// <summary>
    /// Runs only once Windows is in UEFI mode. A protector added before the firmware switch would be
    /// sealed to the BIOS measurements, and turning protection on with it sends the next start to the
    /// recovery key prompt. It also wants a recovery password on the volume first, as the way back in if
    /// the new protector doesn't unlock the drive.
    /// </summary>
    public static async Task<BitLockerRenewResult> RenewTpmProtectorAsync(
        IProcessRunner runner, char drive, IActivityLog? log = null, CancellationToken ct = default)
    {
        drive = ProcessRunner.ValidateDriveLetter(drive);
        var volume = $"{drive}:";

        var state = await ReadStateAsync(runner, drive, log, ct);
        log?.Log(
            $"BitLocker on {volume}: {state.VolumeStatus}, protection {(state.ProtectionOn ? "on" : "off")}, " +
            $"protectors: {(state.Protectors.Count == 0 ? "none" : string.Join(", ", state.Protectors.Order()))}");

        if (state.VolumeStatus.Equals("FullyDecrypted", StringComparison.OrdinalIgnoreCase))
            return new BitLockerRenewResult(BitLockerRenewOutcome.NotEncrypted, CoreStrings.Format("BitLockerRenewNotEncrypted", drive));

        var firmware = (await runner.RunPowerShellAsync("$env:firmware_type", log, ct)).Trim();
        if (!firmware.Equals("UEFI", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewNeedsUefi", drive));

        var withSecret = TpmWithSecretProtectors.Where(state.Protectors.Contains).ToList();
        if (withSecret.Count > 0)
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewNeedsPin", drive, string.Join(", ", withSecret)));

        var hasTpm = state.Protectors.Contains("Tpm");
        var startsWithoutTpm = state.Protectors.Contains("Password") || state.Protectors.Contains("ExternalKey");
        if (!hasTpm && startsWithoutTpm)
        {
            if (!state.ProtectionOn)
            {
                log?.Log($"{volume} has no TPM protector. Resuming BitLocker protection with its existing protectors...");
                await ResumeAsync(runner, drive, log, ct);
                if (!(await ReadStateAsync(runner, drive, log, ct)).ProtectionOn)
                    throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewNotOn", drive));
            }

            return new BitLockerRenewResult(BitLockerRenewOutcome.NothingToRecreate, CoreStrings.Format("BitLockerRenewNothingToRecreate", drive));
        }

        if (!state.Protectors.Contains("RecoveryPassword"))
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewNeedsRecoveryPassword", drive));

        // Reboot count 0 keeps protection off until it is resumed below. With the default count Windows
        // would turn it back on at the next start, even if adding the new protector had failed.
        log?.Log($"Suspending BitLocker protection on {volume} until the new protector is in place...");
        await runner.RunExeAsync("manage-bde", $"-protectors -disable {volume} -rebootcount 0", log, ct: ct);

        if (hasTpm)
        {
            log?.Log($"Deleting the old TPM protector on {volume}...");
            await runner.RunExeAsync("manage-bde", $"-protectors -delete {volume} -type tpm", log, ct: ct);
        }

        log?.Log($"Adding a new TPM protector on {volume}...");
        try
        {
            await runner.RunExeAsync("manage-bde", $"-protectors -add {volume} -tpm", log, ct: ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewAddFailed", drive, ex.Message), ex);
        }

        log?.Log($"Resuming BitLocker protection on {volume}...");
        await ResumeAsync(runner, drive, log, ct);

        var after = await ReadStateAsync(runner, drive, log, ct);
        if (!after.ProtectionOn || !after.Protectors.Contains("Tpm"))
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewNotOn", drive));

        log?.Log($"BitLocker protection is on for {volume} with a new TPM protector.");
        return new BitLockerRenewResult(BitLockerRenewOutcome.Renewed, CoreStrings.Format("BitLockerRenewDone", drive));
    }

    private static Task<string> ResumeAsync(IProcessRunner runner, char drive, IActivityLog? log, CancellationToken ct) =>
        runner.RunPowerShellAsync($"Resume-BitLocker -MountPoint '{drive}:' -ErrorAction Stop | Out-Null", log, ct);

    private static async Task<VolumeState> ReadStateAsync(
        IProcessRunner runner, char drive, IActivityLog? log, CancellationToken ct)
    {
        string text;
        try
        {
            text = (await runner.RunPowerShellAsync(
                $"$v = Get-BitLockerVolume -MountPoint '{drive}:' -ErrorAction Stop; " +
                "\"$($v.VolumeStatus)|$($v.ProtectionStatus)|$(@($v.KeyProtector | ForEach-Object { $_.KeyProtectorType }) -join ',')\"",
                log, ct)).Trim();
        }
        catch (InvalidOperationException ex)
        {
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewStateUnknown", drive), ex);
        }

        var parts = text.Split('|');
        if (parts.Length != 3 || parts[0].Length == 0)
            throw new InvalidOperationException(CoreStrings.Format("BitLockerRenewStateUnknown", drive));

        var protectors = parts[2]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new VolumeState(parts[0], parts[1].Equals("On", StringComparison.OrdinalIgnoreCase), protectors);
    }
}
