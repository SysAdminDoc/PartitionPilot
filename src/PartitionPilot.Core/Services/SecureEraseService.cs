namespace PartitionPilot;

public static class SecureEraseService
{
    /// <summary>How often the drive's status log is read while a sanitize runs.</summary>
    private static readonly TimeSpan StatusPollInterval = TimeSpan.FromSeconds(2);

    public enum SanitizeMethod
    {
        BlockErase,
        CryptoErase
    }

    public static bool IsNvmeSanitizeSupported()
    {
        return Environment.OSVersion.Version.Build >= 22000;
    }

    public static bool CanSanitizeDisk(DiskInfo? disk, IEnumerable<PhysicalDiskInfo> physicalDisks, out string reason)
        => CanSanitizeDisk(disk, physicalDisks, IsNvmeSanitizeSupported(), out reason);

    public static bool CanSanitizeDisk(
        DiskInfo? disk,
        IEnumerable<PhysicalDiskInfo> physicalDisks,
        bool osSupportsNvmeSanitize,
        out string reason)
    {
        if (!osSupportsNvmeSanitize)
        {
            reason = CoreStrings.Get("SanitizeNeedsWindows11");
            return false;
        }

        if (disk is null)
        {
            reason = CoreStrings.Get("SanitizeSelectDisk");
            return false;
        }

        var physicalDisk = FindPhysicalDisk(disk, physicalDisks);
        if (physicalDisk is null)
        {
            reason = CoreStrings.Format("SanitizeCannotVerify", disk.Number);
            return false;
        }

        if (!physicalDisk.BusType.Equals("NVMe", StringComparison.OrdinalIgnoreCase))
        {
            reason = CoreStrings.Format("SanitizeNotNvme", disk.Number, physicalDisk.BusType);
            return false;
        }

        reason = CoreStrings.Format("SanitizeReady", disk.Number);
        return true;
    }

    private static PhysicalDiskInfo? FindPhysicalDisk(DiskInfo disk, IEnumerable<PhysicalDiskInfo> physicalDisks)
    {
        var diskNumber = disk.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return physicalDisks.FirstOrDefault(p => p.DeviceId == diskNumber)
               ?? physicalDisks.FirstOrDefault(p =>
                   p.Size == disk.Size &&
                   p.FriendlyName.Equals(disk.FriendlyName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Windows only sanitizes data disks; the disk it started from can be sanitized from WinPE.
    /// </summary>
    public static async Task ValidateTargetAsync(DiskInfo disk, IWmiDiskService wmiService, bool runningInWinPE)
    {
        if (runningInWinPE)
            return;

        var partitions = await wmiService.GetPartitionsAsync(disk.Number);
        if (partitions.Any(partition => partition.IsBoot || partition.IsSystem))
            throw new InvalidOperationException(CoreStrings.Format("SanitizeDiskRunsWindows", disk.Number));
    }

    public static bool IsRunningInWinPE() => EnvironmentDiagnostics.MiniNtRegistryExists();

    /// <summary>
    /// Locks and dismounts the disk's lettered volumes, sends the sanitize request and then reads the
    /// drive's sanitize status log until it stops reporting progress. Cancelling only stops the wait;
    /// the drive carries on with a sanitize it has accepted.
    /// </summary>
    public static async Task<SanitizeResult> SanitizeAsync(
        DiskInfo disk,
        SanitizeMethod method,
        IWmiDiskService wmiService,
        IActivityLog log,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        SimulationGuard.ThrowIfActive();
        await ValidateTargetAsync(disk, wmiService, IsRunningInWinPE());
        using var awake = KeepAwakeScope.Begin($"sanitizing Disk {disk.Number}", log);

        var letters = (await wmiService.GetPartitionsAsync(disk.Number))
            .Where(partition => partition.DriveLetter is not null)
            .Select(partition => partition.DriveLetter!.Value)
            .ToList();

        return await Task.Run(() => RunSanitize(
            disk.Number, letters, method,
            letter => VolumeLockService.RequireLock(letter, log, dismount: true),
            () => NvmeSanitizeDevice.Open(disk.Number, log),
            log, progress, StatusPollInterval, ct), CancellationToken.None);
    }

    internal static SanitizeResult RunSanitize(
        int diskNumber,
        IReadOnlyList<char> volumeLetters,
        SanitizeMethod method,
        Func<char, IDisposable> lockVolume,
        Func<INvmeSanitizeDevice> openDevice,
        IActivityLog? log,
        IProgress<double>? progress,
        TimeSpan pollInterval,
        CancellationToken ct)
    {
        var locks = new List<IDisposable>();
        try
        {
            // The driver sends the command without waiting for I/O in flight, so cached file system data
            // has to be flushed and the volumes taken down first. A volume that won't lock stops the run.
            foreach (var letter in volumeLetters)
                locks.Add(lockVolume(letter));

            using var device = openDevice();
            var before = device.ReadStatus();
            if (before is { State: SanitizeState.InProgress } running)
                throw new InvalidOperationException(CoreStrings.Format(
                    "SanitizeAlreadyRunning", diskNumber, Math.Floor(running.PercentComplete ?? 0)));

            var estimate = method == SanitizeMethod.CryptoErase ? before?.CryptoEraseSeconds : before?.BlockEraseSeconds;
            var request = StorageReinitializeMedia.For(method, TimeoutFor(estimate));
            log?.Log($"Sending IOCTL_STORAGE_REINITIALIZE_MEDIA to disk {diskNumber}: {method}, " +
                     $"timeout {request.TimeoutInSeconds} s (drive estimate: {(estimate is null ? "none" : $"{estimate} s")}).");
            device.Sanitize(request);

            var deadline = DateTime.UtcNow.AddSeconds(request.TimeoutInSeconds);
            var status = device.ReadStatus();
            while (status is { State: SanitizeState.InProgress } inProgress && DateTime.UtcNow < deadline)
            {
                progress?.Report(inProgress.PercentComplete ?? 0);
                if (ct.WaitHandle.WaitOne(pollInterval))
                    break;
                status = device.ReadStatus();
            }

            log?.Log(status is { } reported
                ? $"Disk {diskNumber} sanitize status: {reported.State}" +
                  (reported.PercentComplete is { } percent ? $" ({percent:F0}%)" : "") +
                  (reported.GlobalDataErased ? ", no user data written since" : "")
                : $"Disk {diskNumber} didn't return its sanitize status log.");

            if (status?.State == SanitizeState.Completed)
                device.RefreshLayout();

            return new SanitizeResult { Method = method, Status = status };
        }
        finally
        {
            for (var i = locks.Count - 1; i >= 0; i--)
                locks[i].Dispose();
        }
    }

    /// <summary>Twice the drive's own estimate, at least ten minutes; an hour when it gives none.</summary>
    internal static uint TimeoutFor(uint? estimateSeconds) =>
        estimateSeconds is { } seconds ? (uint)Math.Clamp(seconds * 2L, 600, 86_400) : 3_600;
}
