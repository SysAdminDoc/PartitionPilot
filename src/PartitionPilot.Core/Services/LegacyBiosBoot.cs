namespace PartitionPilot;

/// <summary>
/// Microsoft's next Windows feature update installs only on PCs that start with UEFI firmware (KB5143468). A PC
/// that starts Windows from an MBR disk in legacy BIOS mode keeps working, but it needs MBR2GPT and a firmware
/// switch to take that update.
/// </summary>
public static class LegacyBiosBoot
{
    /// <summary>Prints "firmware|system drive", for example "Legacy|C:". Windows sets firmware_type to "UEFI" or "Legacy".</summary>
    public const string Query = "\"$env:firmware_type|$env:SystemDrive\"";

    public sealed record FirmwareState(bool IsLegacyBios, char? SystemDrive);

    /// <summary>Reads how this PC started and which drive the running Windows is on. Null when it couldn't be read.</summary>
    public static async Task<FirmwareState?> ReadAsync(IProcessRunner runner, IActivityLog? log, CancellationToken ct = default)
    {
        try
        {
            var parts = (await runner.RunPowerShellAsync(Query, log, ct)).Trim().Split('|');
            if (parts.Length != 2 || parts[0].Trim().Length == 0)
                return null;

            var drive = parts[1].Trim();
            return new FirmwareState(
                parts[0].Trim().Equals("Legacy", StringComparison.OrdinalIgnoreCase),
                drive.Length > 0 && char.IsAsciiLetter(drive[0]) ? char.ToUpperInvariant(drive[0]) : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Log($"Firmware type couldn't be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>True when this PC started in legacy BIOS mode and the running Windows is on <paramref name="windowsDrive"/>.</summary>
    public static bool StartsWindowsFrom(FirmwareState? state, char windowsDrive) =>
        state is { IsLegacyBios: true, SystemDrive: { } drive } && drive == char.ToUpperInvariant(windowsDrive);

    /// <summary>The MBR disk this PC starts Windows from in legacy BIOS mode, or null when there's none.</summary>
    public static async Task<int?> FindDiskAsync(
        IEnumerable<DiskInfo> disks, IWmiDiskService wmi, IProcessRunner runner, IActivityLog? log, CancellationToken ct = default)
    {
        // Simulated disks aren't this PC's, so there's no firmware to ask about.
        var mbrDisks = disks.Where(d => d.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mbrDisks.Count == 0 || SimulationGuard.IsActive)
            return null;

        var state = await ReadAsync(runner, log, ct);
        if (state is not { IsLegacyBios: true, SystemDrive: { } systemDrive })
            return null;

        foreach (var disk in mbrDisks)
        {
            var partitions = await wmi.GetPartitionsAsync(disk.Number);
            if (partitions.Any(p => p.DriveLetter is { } letter && char.ToUpperInvariant(letter) == systemDrive))
                return disk.Number;
        }

        return null;
    }

    /// <summary>The one-line reason, shown in the boot audit and in the MBR to GPT tool.</summary>
    public static string Reason(int diskNumber) => CoreStrings.Format("LegacyBiosBootReason", diskNumber);
}
