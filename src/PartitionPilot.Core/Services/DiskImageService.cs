using System.IO;

namespace PartitionPilot;

/// <summary>Steps of an image capture or restore, so a window or a console can say what is happening.</summary>
public enum ImageStage
{
    CheckingShadowCopy,
    CreatingShadowCopy,
    CapturingWim,
    CapturingVhdx,
    WritingManifest,
    Encrypting,
    SavingSnapshot,
    ClearingTarget,
    ApplyingWim,
    MountingVhdx
}

/// <param name="ImagePath">A .wim or .vhdx path that already passed the destination preflight.</param>
public sealed record ImageCaptureRequest(char SourceDrive, string ImagePath, VolumeInfo? SourceVolume, string AppVersion);

public sealed class ImageCaptureCallbacks
{
    public Action<ImageStage>? Stage { get; init; }

    /// <summary>Asked with the reason when no shadow copy could be made. True captures the live volume instead.</summary>
    public Func<string, bool> CaptureWithoutShadowCopy { get; init; } = _ => false;

    /// <summary>Asked once the image is written. A password encrypts it; null or empty leaves it as it is.</summary>
    public Func<string?>? EncryptionPassword { get; init; }
}

public sealed record ImageCaptureResult(string ImagePath, DiskImageManifest Manifest, bool FromShadowCopy);

public sealed record ImageRestoreResult(string SnapshotPath, char? WindowsDrive);

/// <summary>
/// Captures a volume to a WIM or VHDX image and writes an image back onto a disk. The window and the
/// command line both run these, so a restore from either one passes the same identity check and snapshot.
/// </summary>
public static class DiskImageService
{
    internal const string VhdxVolumeLabel = "PartitionPilot";

    // A GPT disk loses about 129 MB to its reserved partition and tables, so the image disk is made a
    // little bigger than the volume it holds.
    internal const long VhdxHeadroomMegabytes = 300;
    internal const long VhdxFallbackMegabytes = 50_000;

    public static async Task<ImageCaptureResult?> CaptureAsync(
        ImageCaptureRequest request,
        IProcessRunner runner,
        IShadowCopyProvider shadowCopies,
        IActivityLog log,
        ImageCaptureCallbacks? callbacks = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        callbacks ??= new ImageCaptureCallbacks();
        SimulationGuard.ThrowIfActive();

        var drive = char.ToUpperInvariant(request.SourceDrive);
        var imagePath = request.ImagePath;
        await using var cleanup = new OperationCleanupScope(log);
        using var awake = KeepAwakeScope.Begin($"capturing {drive}: to an image", log);

        var captureSource = $"{drive}:\\";
        VssSnapshot? snapshot = null;
        OperationCleanupScope.CleanupRegistration? snapshotCleanup = null;
        try
        {
            callbacks.Stage?.Invoke(ImageStage.CheckingShadowCopy);
            await VssSnapshotService.EnsureWritersHealthyAsync(runner, log, ct);

            callbacks.Stage?.Invoke(ImageStage.CreatingShadowCopy);
            var created = await VssSnapshotService.CreateSnapshotAsync(drive, shadowCopies, log, ct);
            snapshot = created;
            captureSource = created.ShadowCopyPath;
            snapshotCleanup = cleanup.Register(
                $"Delete VSS shadow copy {created.ShadowCopyId}",
                async () => await created.DisposeAsync(),
                $"Run vssadmin delete shadows /Shadow={created.ShadowCopyId} /Quiet");
            log.Log($"Using VSS snapshot {created.ShadowCopyId} for consistent capture.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.Log($"VSS snapshot unavailable: {ex.Message}");
            if (!callbacks.CaptureWithoutShadowCopy(ex.Message))
            {
                log.Log("Image creation cancelled: a live capture without a shadow copy was declined.");
                return null;
            }
        }

        if (Path.GetExtension(imagePath).Equals(".wim", StringComparison.OrdinalIgnoreCase))
        {
            callbacks.Stage?.Invoke(ImageStage.CapturingWim);
            log.Log($"Creating WIM image of {captureSource} to {imagePath}...");
            await runner.RunExeAsync("dism.exe", BuildWimCaptureArguments(imagePath, captureSource), log, ct: ct);
        }
        else
        {
            log.Log($"Creating VHDX image of {captureSource} to {imagePath}...");
            var sizeOutput = await runner.RunPowerShellAsync(
                $"(Get-Partition -DriveLetter '{drive}' | Select-Object -ExpandProperty Size)", log, ct);
            var sanitizedPath = ProcessRunner.ValidateNativePathArgument(imagePath);
            await runner.RunDiskpartAsync(BuildVhdxCreateScript(sanitizedPath, VhdxSizeMegabytes(sizeOutput)), log, ct);

            var detachScript = BuildVhdxDetachScript(sanitizedPath);
            var detachCleanup = cleanup.Register(
                $"Detach temporary VHDX target {imagePath}",
                () => runner.RunDiskpartAsync(detachScript, log),
                $"Run diskpart, select vdisk file=\"{sanitizedPath}\", then detach vdisk.");

            callbacks.Stage?.Invoke(ImageStage.CapturingVhdx);
            var safeFileName = ProcessRunner.EscapePowerShellString(Path.GetFileName(imagePath));
            var letterCommand = $"(Get-Disk | Where-Object {{ $_.Location -like ('*' + {safeFileName} + '*') }} | Get-Partition | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter";
            var mountedLetter = RequireDriveLetter(await runner.RunPowerShellAsync(letterCommand, log, ct), "mounted VHDX target");

            // Robocopy can't read a \\?\GLOBALROOT shadow copy path, so it copies from a folder link to it.
            var copySource = captureSource;
            OperationCleanupScope.CleanupRegistration? folderCleanup = null;
            if (snapshot is not null)
            {
                copySource = shadowCopies.ExposeAsFolder(snapshot.ShadowCopyPath);
                var folder = copySource;
                folderCleanup = cleanup.Register(
                    $"Remove the shadow copy folder link {folder}",
                    () => { shadowCopies.RemoveFolder(folder); return Task.CompletedTask; },
                    $"Delete the folder link {folder} (rmdir, not del /s).");
                log.Log($"Reading the shadow copy through {folder}");
            }

            await RobocopyAsync(runner, log, ct,
                privileged => CloneWorkflowService.BuildVhdxCaptureArguments(copySource, mountedLetter, privileged),
                "audit entries will not be captured.");
            ReparsePointCopier.CopyLinks(copySource, $"{mountedLetter}:\\", CloneWorkflowService.VhdxCaptureExcludedDirectories, log);

            if (folderCleanup is not null)
            {
                shadowCopies.RemoveFolder(copySource);
                folderCleanup.Complete();
            }

            await runner.RunDiskpartAsync(detachScript, log, ct);
            detachCleanup.Complete();
        }

        callbacks.Stage?.Invoke(ImageStage.WritingManifest);
        var manifest = await DiskImageManifestService.CreateManifestAsync(
            imagePath, drive, captureSource, request.SourceVolume, request.AppVersion, log, ct);

        if (snapshot is not null)
        {
            await snapshot.DisposeAsync();
            snapshotCleanup?.Complete();
            log.Log("VSS snapshot cleaned up after successful capture.");
        }

        if (callbacks.EncryptionPassword is { } askPassword)
        {
            callbacks.Stage?.Invoke(ImageStage.Encrypting);
            var password = askPassword();
            if (string.IsNullOrEmpty(password))
            {
                log.Log("Image encryption skipped: no password provided.");
            }
            else
            {
                var encryptedPath = imagePath + ".enc";
                await ImageEncryptionService.EncryptFileAsync(imagePath, encryptedPath, password, log, ct: ct);
                await DiskImageManifestService.RebindManifestToEncryptedImageAsync(manifest, encryptedPath, ct);
                TryDelete(DiskImageManifestService.GetManifestPath(imagePath));
                TryDelete(imagePath);
                imagePath = encryptedPath;
            }
        }

        log.Log($"Image created: {imagePath}");
        return new ImageCaptureResult(imagePath, manifest, snapshot is not null);
    }

    /// <summary>
    /// Replaces everything on <paramref name="target"/> with the image: one NTFS partition on a fresh GPT
    /// table, filled by DISM from a WIM or by robocopy from a VHDX mounted read-only. An encrypted image
    /// has to be decrypted first.
    /// </summary>
    public static async Task<ImageRestoreResult> RestoreAsync(
        DiskInfo target,
        string imagePath,
        IProcessRunner runner,
        IWmiDiskService wmi,
        PartitionTableBackup backup,
        IActivityLog log,
        Action<ImageStage>? stage = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        SimulationGuard.ThrowIfActive();
        var diskNumber = target.Number;
        if ((await wmi.GetPartitionsAsync(diskNumber)).Any(p => p.IsBoot || p.IsSystem))
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerDestinationWindows", diskNumber));

        using var awake = KeepAwakeScope.Begin($"restoring an image to Disk {diskNumber}", log);
        char? windowsDrive = null;
        stage?.Invoke(ImageStage.SavingSnapshot);

        // The clear takes the volumes down itself (lock, dismount, let go, then delete the partitions),
        // so the gate holds no locks that would stand in its way.
        var outcome = await DestructiveOperationService.RunAsync(
            new DestructiveOperationRequest(diskNumber, target.ToIdentitySnapshot(), "image restore", LockVolumes: false),
            wmi, backup, log,
            async token =>
            {
                await using var cleanup = new OperationCleanupScope(log);
                stage?.Invoke(ImageStage.ClearingTarget);
                await DiskWipeService.ClearPartitionTableAsync(target, wmi, runner, log, token);
                await runner.RunPowerShellAsync(
                    $"Initialize-Disk -Number {diskNumber} -PartitionStyle GPT -Confirm:$false", log, token);

                if (Path.GetExtension(imagePath).Equals(".wim", StringComparison.OrdinalIgnoreCase))
                {
                    stage?.Invoke(ImageStage.ApplyingWim);
                    var applyLetter = await CreateTargetVolumeAsync(diskNumber, runner, log, "target partition", token);
                    await runner.RunExeAsync("dism.exe", BuildWimApplyArguments(imagePath, applyLetter), log, ct: token);
                    windowsDrive = applyLetter;
                    return;
                }

                stage?.Invoke(ImageStage.MountingVhdx);
                await runner.RunPowerShellAsync(CloneWorkflowService.BuildMountImageCommand(imagePath), log, token);
                var unmountCommand = $"Dismount-DiskImage -ImagePath {ProcessRunner.EscapePowerShellString(imagePath)}";
                var mountCleanup = cleanup.Register(
                    $"Dismount restore source image {imagePath}",
                    () => runner.RunPowerShellAsync(unmountCommand, log),
                    $"Run Dismount-DiskImage for {imagePath} from an elevated PowerShell session.");

                var sourceLetterCommand = $"(Get-DiskImage -ImagePath {ProcessRunner.EscapePowerShellString(imagePath)} | Get-Disk | Get-Partition | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter";
                var sourceLetter = RequireDriveLetter(
                    await runner.RunPowerShellAsync(sourceLetterCommand, log, token), "mounted source image");
                var destinationLetter = await CreateTargetVolumeAsync(
                    diskNumber, runner, log, "restore destination partition", token);

                await RobocopyAsync(runner, log, token,
                    privileged => CloneWorkflowService.BuildVhdxRestoreArguments(sourceLetter, destinationLetter, privileged),
                    "audit entries will not be restored.");
                ReparsePointCopier.CopyLinks($"{sourceLetter}:\\", $"{destinationLetter}:\\", CloneWorkflowService.VhdxCaptureExcludedDirectories, log);
                windowsDrive = destinationLetter;

                await runner.RunPowerShellAsync(unmountCommand, log, token);
                mountCleanup.Complete();
            },
            ct);

        log.Log($"Image restored to Disk {diskNumber}.");
        return new ImageRestoreResult(outcome.SnapshotPath, windowsDrive);
    }

    /// <summary>Where an encrypted image's plaintext goes while it is restored: "backup.vhdx.enc" becomes %TEMP%\PartitionPilot\backup.vhdx.</summary>
    public static string DecryptedCopyPath(string encryptedImagePath)
    {
        var withoutEncryption = Path.GetFileNameWithoutExtension(encryptedImagePath);
        return Path.Combine(Path.GetTempPath(), "PartitionPilot",
            Path.GetFileNameWithoutExtension(withoutEncryption) + Path.GetExtension(withoutEncryption));
    }

    /// <summary>
    /// Compares a decrypted image with the plaintext hash its manifest recorded. Returns null when they
    /// match or there is nothing to compare, otherwise the hash the decrypted copy has.
    /// </summary>
    public static async Task<string?> DecryptedHashMismatchAsync(
        string decryptedPath, DiskImageManifest? manifest, IActivityLog log, CancellationToken ct = default)
    {
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.PlainImageSha256))
            return null;

        var actual = await DiskImageManifestService.ComputeSha256HexAsync(decryptedPath, ct);
        if (string.Equals(actual, manifest.PlainImageSha256, StringComparison.OrdinalIgnoreCase))
        {
            log.Log("Decrypted image hash matches manifest plain-image hash.");
            return null;
        }

        log.Log($"Decrypted image hash mismatch. Expected {manifest.PlainImageSha256}, got {actual}.");
        return actual;
    }

    public static char RequireDriveLetter(string? value, string context)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length != 1 || !char.IsLetter(trimmed[0]))
            throw new InvalidOperationException($"Could not resolve a drive letter for the {context}.");

        return char.ToUpperInvariant(trimmed[0]);
    }

    internal static string BuildWimCaptureArguments(string imagePath, string captureSource) =>
        $"/Capture-Image /ImageFile:\"{ProcessRunner.ValidateNativePathArgument(imagePath)}\" /CaptureDir:{captureSource} " +
        "/Name:\"PartitionPilot Capture\" /Compress:Fast /CheckIntegrity /Verify";

    internal static string BuildWimApplyArguments(string imagePath, char applyLetter) =>
        $"/Apply-Image /ImageFile:\"{ProcessRunner.ValidateNativePathArgument(imagePath)}\" /ApplyDir:{applyLetter}:\\ " +
        "/Index:1 /CheckIntegrity /Verify";

    /// <summary>
    /// A new virtual disk is attached blank, with no partition table, so it is given one NTFS volume and a
    /// drive letter before anything can be copied onto it.
    /// </summary>
    internal static string BuildVhdxCreateScript(string sanitizedPath, long sizeMegabytes) => $"""
        create vdisk file="{sanitizedPath}" maximum={sizeMegabytes} type=expandable
        select vdisk file="{sanitizedPath}"
        attach vdisk
        convert gpt
        create partition primary
        format fs=ntfs quick label="{VhdxVolumeLabel}"
        assign
        """;

    internal static string BuildVhdxDetachScript(string sanitizedPath) => $"""
        select vdisk file="{sanitizedPath}"
        detach vdisk
        """;

    internal static long VhdxSizeMegabytes(string partitionSizeOutput) =>
        long.TryParse(partitionSizeOutput.Trim(), out var bytes) && bytes > 0
            ? bytes / (1024 * 1024) + VhdxHeadroomMegabytes
            : VhdxFallbackMegabytes;

    private static async Task<char> CreateTargetVolumeAsync(
        int diskNumber, IProcessRunner runner, IActivityLog log, string context, CancellationToken ct)
    {
        await runner.RunPowerShellAsync(
            $"New-Partition -DiskNumber {diskNumber} -UseMaximumSize -AssignDriveLetter | Format-Volume -FileSystem NTFS -Confirm:$false",
            log, ct);
        var letter = await runner.RunPowerShellAsync(
            $"(Get-Partition -DiskNumber {diskNumber} | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter",
            log, ct);
        return RequireDriveLetter(letter, context);
    }

    private static async Task RobocopyAsync(
        IProcessRunner runner, IActivityLog log, CancellationToken ct, Func<bool, string> arguments, string loss)
    {
        try
        {
            await runner.RunExeAsync("robocopy", arguments(true), log, ignoreStderrOnSuccess: true, ct: ct);
        }
        catch (Exception ex) when (CloneWorkflowService.IsMissingPrivilegeFailure(ex.Message))
        {
            log.Log("Robocopy refused auditing or backup-mode copies because this session lacks the " +
                    $"required user rights. Retrying with ACLs and ownership only; {loss}");
            await runner.RunExeAsync("robocopy", arguments(false), log, ignoreStderrOnSuccess: true, ct: ct);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Deletes the decrypted copy of an encrypted image when the restore that made it ends. That copy is the
/// image without its encryption, so it goes on every way out: a declined hash check, a decrypt that failed
/// after writing part of it, a changed target, a failed or finished restore.
/// </summary>
public sealed class DecryptedImageCopy(IActivityLog log) : IDisposable
{
    public string? FilePath { get; set; }

    public void Dispose()
    {
        if (FilePath is null || !File.Exists(FilePath))
            return;
        try
        {
            File.Delete(FilePath);
            log.Log("Temporary decrypted image deleted.");
        }
        catch (Exception ex)
        {
            log.Log($"Could not delete the temporary decrypted image {FilePath}: {ex.Message}. It holds the image unencrypted, so delete it by hand.");
        }
    }
}
