using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace PartitionPilot;

public class DiskCloningViewModel : ViewModelBase
{
    private readonly IProcessRunner _processRunner;
    private readonly IWmiDiskService _wmiService;
    private readonly ActivityLog _log;
    private readonly IDialogService _dialog;
    private readonly PartitionTableBackup _backup;
    private readonly IShadowCopyProvider _shadowCopyProvider = new WmiShadowCopyProvider();
    private readonly Dictionary<char, VolumeInfo> _volumeByLetter = new();
    private readonly Dictionary<char, string> _sourceBitLockerByLetter = new();

    /// <summary>Asks for an image password (message, title). Tests answer without a window.</summary>
    internal Func<string, string, string?> PromptForPassword { get; set; } = PromptForInput;

    public ObservableCollection<DiskInfo> AllDisks { get; } = new();
    public ObservableCollection<char> DriveLetters { get; } = new();

    // Create Image
    private char _selectedSourceDrive;
    public char SelectedSourceDrive
    {
        get => _selectedSourceDrive;
        set
        {
            if (SetProperty(ref _selectedSourceDrive, value))
            {
                UpdateImagePreflightSummary();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private string _imagePath = "";
    public string ImagePath
    {
        get => _imagePath;
        set
        {
            if (SetProperty(ref _imagePath, value))
            {
                UpdateImagePreflightSummary();
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private string _imagePreflightSummary = LocExtension.Get("ImagePreflightPrompt");
    public string ImagePreflightSummary
    {
        get => _imagePreflightSummary;
        set => SetProperty(ref _imagePreflightSummary, value);
    }

    private bool _encryptImage;
    public bool EncryptImage
    {
        get => _encryptImage;
        set => SetProperty(ref _encryptImage, value);
    }

    // Restore Image
    private string _restoreImagePath = "";
    public string RestoreImagePath
    {
        get => _restoreImagePath;
        set
        {
            if (SetProperty(ref _restoreImagePath, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private DiskInfo? _selectedTargetDisk;
    public DiskInfo? SelectedTargetDisk
    {
        get => _selectedTargetDisk;
        set
        {
            if (SetProperty(ref _selectedTargetDisk, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    // Sector Clone
    private bool _cloneRescueMode;
    public bool CloneRescueMode
    {
        get => _cloneRescueMode;
        set => SetProperty(ref _cloneRescueMode, value);
    }

    /// <summary>Where a rescue clone keeps its ddrescue map. Empty runs the rescue without one.</summary>
    private string _cloneMapPath = "";
    public string CloneMapPath
    {
        get => _cloneMapPath;
        set => SetProperty(ref _cloneMapPath, value ?? "");
    }

    private bool _cloneVerify = true;
    public bool CloneVerify
    {
        get => _cloneVerify;
        set => SetProperty(ref _cloneVerify, value);
    }

    private DiskInfo? _cloneSourceDisk;
    public DiskInfo? CloneSourceDisk
    {
        get => _cloneSourceDisk;
        set
        {
            if (SetProperty(ref _cloneSourceDisk, value))
            {
                OnPropertyChanged(nameof(CloneSizeSummary));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private DiskInfo? _cloneDestDisk;
    public DiskInfo? CloneDestDisk
    {
        get => _cloneDestDisk;
        set
        {
            if (SetProperty(ref _cloneDestDisk, value))
            {
                OnPropertyChanged(nameof(CloneSizeSummary));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private string _cloneProgressText = "";
    public string CloneProgressText
    {
        get => _cloneProgressText;
        set => SetProperty(ref _cloneProgressText, value);
    }

    private double _cloneProgressPercent;
    public double CloneProgressPercent
    {
        get => _cloneProgressPercent;
        set => SetProperty(ref _cloneProgressPercent, value);
    }

    public string CloneSizeSummary
    {
        get
        {
            if (CloneSourceDisk is null) return LocExtension.Get("CloneSelectSource");
            if (CloneDestDisk is null)
                return LocExtension.Format("CloneSelectDest", SizeUtil.Format(CloneSourceDisk.Size));

            return LocExtension.Format(
                CloneDestDisk.Size < CloneSourceDisk.Size ? "CloneDestTooSmall" : "CloneReady",
                SizeUtil.Format(CloneSourceDisk.Size), SizeUtil.Format(CloneDestDisk.Size));
        }
    }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (SetProperty(ref _isBusy, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _statusText = "";
    /// <summary>Busy-panel status. Setting it ends any progress reporting (<see cref="StatusPercent"/> goes back to NaN).</summary>
    public string StatusText
    {
        get => _statusText;
        set
        {
            StatusPercent = double.NaN;
            SetProperty(ref _statusText, value);
        }
    }

    private double _statusPercent = double.NaN;
    /// <summary>The percentage <see cref="StatusText"/> reports, or NaN; screen readers hear progress in 25 percent steps.</summary>
    public double StatusPercent
    {
        get => _statusPercent;
        private set => SetProperty(ref _statusPercent, value);
    }

    private void SetProgressStatus(string text, double percent)
    {
        SetProperty(ref _statusText, text, nameof(StatusText));
        StatusPercent = percent;
    }

    private CancellationTokenSource? _cts;

    public ICommand BrowseImageCommand { get; }
    public ICommand BrowseRestoreImageCommand { get; }
    public ICommand BrowseCloneMapCommand { get; }
    public ICommand CreateImageCommand { get; }
    public ICommand RestoreImageCommand { get; }
    public ICommand SectorCloneCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand RefreshCommand { get; }

    public DiskCloningViewModel(IProcessRunner processRunner, IWmiDiskService wmiService, ActivityLog log, IDialogService dialog)
    {
        _processRunner = processRunner;
        _wmiService = wmiService;
        _log = log;
        _dialog = dialog;
        _backup = new PartitionTableBackup(wmiService, log);

        BrowseImageCommand = new WpfRelayCommand(_ => BrowseImagePath());
        BrowseRestoreImageCommand = new WpfRelayCommand(_ => BrowseRestoreImagePath());
        BrowseCloneMapCommand = new WpfRelayCommand(_ => BrowseCloneMapPath());
        CreateImageCommand = new AsyncRelayCommand(_ => CreateImageAsync(),
            _ => SelectedSourceDrive != default && !string.IsNullOrWhiteSpace(ImagePath));
        RestoreImageCommand = new AsyncRelayCommand(_ => RestoreImageAsync(),
            _ => SelectedTargetDisk is not null && !string.IsNullOrWhiteSpace(RestoreImagePath));
        SectorCloneCommand = new AsyncRelayCommand(_ => SectorCloneAsync(),
            _ => CloneSourceDisk is not null && CloneDestDisk is not null);
        CancelCommand = new WpfRelayCommand(_ => _cts?.Cancel(), _ => IsBusy);
        RefreshCommand = new AsyncRelayCommand(_ => RefreshAsync());
    }

    public async Task RefreshAsync()
    {
        var disks = await _wmiService.GetDisksAsync();
        var volumes = await _wmiService.GetVolumesAsync();
        var bitlockerStatus = await _wmiService.GetBitLockerStatusAsync();
        var letters = volumes
            .Where(v => v.DriveLetter.HasValue)
            .Select(v => v.DriveLetter!.Value)
            .OrderBy(c => c)
            .ToList();

        Application.Current.Dispatcher.Invoke(() =>
        {
            // Clearing a list makes its ComboBox push null into the bound selection, so the choices are read
            // first and picked again from the new lists. Before, a refresh with this tab open dropped the
            // restore target and both clone disks.
            var sourceDrive = SelectedSourceDrive;
            var targetDisk = SelectedTargetDisk;
            var cloneSource = CloneSourceDisk;
            var cloneDest = CloneDestDisk;

            AllDisks.Clear();
            foreach (var d in disks) AllDisks.Add(d);

            _volumeByLetter.Clear();
            foreach (var v in volumes.Where(v => v.DriveLetter.HasValue))
            {
                if (bitlockerStatus.TryGetValue(v.DriveLetter!.Value, out var encryptionStatus))
                    v.EncryptionStatus = encryptionStatus;
                _volumeByLetter[char.ToUpperInvariant(v.DriveLetter!.Value)] = v;
            }

            _sourceBitLockerByLetter.Clear();
            foreach (var pair in bitlockerStatus)
                _sourceBitLockerByLetter[char.ToUpperInvariant(pair.Key)] = pair.Value;

            DriveLetters.Clear();
            foreach (var l in letters) DriveLetters.Add(l);

            SelectedTargetDisk = ToolsViewModel.PickDiskSelection(AllDisks, targetDisk, autoSelect: false);
            CloneSourceDisk = ToolsViewModel.PickDiskSelection(AllDisks, cloneSource, autoSelect: false);
            CloneDestDisk = ToolsViewModel.PickDiskSelection(AllDisks, cloneDest, autoSelect: false);
            SelectedSourceDrive = ToolsViewModel.PickDriveSelection(DriveLetters, sourceDrive, autoSelect: false);
            // The null couldn't become a char, so an unchanged letter raises nothing while its box went blank.
            OnPropertyChanged(nameof(SelectedSourceDrive));
            UpdateImagePreflightSummary();
        });
    }

    private void BrowseCloneMapPath()
    {
        // A save dialog, so a new file can be named and an existing map picked to resume from.
        var dlg = new SaveFileDialog
        {
            Title = LocExtension.Get("RescueMapDialogTitle"),
            Filter = LocExtension.Get("RescueMapDialogFilter"),
            DefaultExt = ".map",
            OverwritePrompt = false
        };
        if (dlg.ShowDialog() == true) CloneMapPath = dlg.FileName;
    }

    private void BrowseImagePath()
    {
        var dlg = new SaveFileDialog
        {
            Title = LocExtension.Get("SaveDiskImageTitle"),
            Filter = LocExtension.Get("SaveDiskImageFilter"),
            DefaultExt = ".vhdx"
        };
        if (dlg.ShowDialog() == true) ImagePath = dlg.FileName;
    }

    private void BrowseRestoreImagePath()
    {
        var dlg = new OpenFileDialog
        {
            Title = LocExtension.Get("SelectImageTitle"),
            Filter = LocExtension.Get("SelectImageFilter"),
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true) RestoreImagePath = dlg.FileName;
    }

    internal async Task CreateImageAsync()
    {
        if (SelectedSourceDrive == default || string.IsNullOrWhiteSpace(ImagePath)) return;

        ImageDestinationPreflight preflight;
        try
        {
            // Refused here rather than at the shadow copy, where the fallback would offer a live capture instead.
            SimulationGuard.ThrowIfActive();
            GuardSourceVolumeForImageCapture(SelectedSourceDrive);
            preflight = PreflightSelectedImageDestination();
        }
        catch (Exception ex)
        {
            _log.Log($"Image creation preflight failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("ImageCreationCannotStart", ex.Message),
                LocExtension.Get("CreateImagePreflightTitle"));
            return;
        }

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsBusy = true;
        StatusText = LocExtension.Format("StatusCreatingImage", SelectedSourceDrive);

        try
        {
            await using var cleanup = new OperationCleanupScope(_log);
            using var awake = KeepAwakeScope.Begin($"capturing {SelectedSourceDrive}: to an image", _log);
            ImagePath = preflight.FullPath;
            _log.Log(
                $"Image destination preflight passed: required {SizeUtil.Format(preflight.EstimatedRequiredBytes)}, destination free {SizeUtil.Format(preflight.DestinationFreeBytes)} on {preflight.DestinationRoot}.");

            var captureSource = $"{SelectedSourceDrive}:\\";
            VssSnapshot? vssSnapshot = null;
            OperationCleanupScope.CleanupRegistration? vssCleanup = null;
            try
            {
                StatusText = LocExtension.Get("StatusCheckingVss");
                await VssSnapshotService.EnsureWritersHealthyAsync(_processRunner, _log, ct);

                StatusText = LocExtension.Get("StatusCreatingVss");
                vssSnapshot = await VssSnapshotService.CreateSnapshotAsync(
                    SelectedSourceDrive, _shadowCopyProvider, _log, ct);
                captureSource = vssSnapshot.ShadowCopyPath;
                vssCleanup = cleanup.Register(
                    $"Delete VSS shadow copy {vssSnapshot.ShadowCopyId}",
                    async () => await vssSnapshot.DisposeAsync(),
                    $"Run vssadmin delete shadows /Shadow={vssSnapshot.ShadowCopyId} /Quiet");
                _log.Log($"Using VSS snapshot {vssSnapshot.ShadowCopyId} for consistent capture.");
            }
            catch (Exception vssEx)
            {
                _log.Log($"VSS snapshot unavailable: {vssEx.Message}");
                if (!_dialog.ConfirmWarning(
                    LocExtension.Format("VssUnavailableBody", vssEx.Message),
                    LocExtension.Get("VssUnavailableTitle")))
                {
                    _log.Log("Image creation cancelled — user declined live capture without VSS.");
                    return;
                }
            }

            var ext = Path.GetExtension(ImagePath).ToLowerInvariant();
            if (ext == ".wim")
            {
                _log.Log($"Creating WIM image of {captureSource} to {ImagePath}...");
                var escapedPath = ProcessRunner.ValidateNativePathArgument(ImagePath);
                await _processRunner.RunExeAsync("dism.exe",
                    $"/Capture-Image /ImageFile:\"{escapedPath}\" /CaptureDir:{captureSource} /Name:\"PartitionPilot Capture\" /Compress:Fast /CheckIntegrity /Verify",
                    _log, ct: ct);
            }
            else
            {
                _log.Log($"Creating VHDX image of {captureSource} to {ImagePath}...");
                var sizeCmd = $"(Get-Partition -DriveLetter '{SelectedSourceDrive}' | Select-Object -ExpandProperty Size)";
                var sizeResult = await _processRunner.RunPowerShellAsync(sizeCmd, _log, ct);
                var sizeMB = long.TryParse(sizeResult.Trim(), out var sizeBytes) ? sizeBytes / (1024 * 1024) + 100 : 50000;

                var sanitizedImagePath = ProcessRunner.ValidateNativePathArgument(ImagePath);
                var script = $"""
                    create vdisk file="{sanitizedImagePath}" maximum={sizeMB} type=expandable
                    select vdisk file="{sanitizedImagePath}"
                    attach vdisk
                    """;
                await _processRunner.RunDiskpartAsync(script, _log, ct);

                var detachScript = $"""
                    select vdisk file="{sanitizedImagePath}"
                    detach vdisk
                    """;
                var detachCleanup = cleanup.Register(
                    $"Detach temporary VHDX target {ImagePath}",
                    () => _processRunner.RunDiskpartAsync(detachScript, _log),
                    $"Run diskpart, select vdisk file=\"{sanitizedImagePath}\", then detach vdisk.");

                StatusText = LocExtension.Get("StatusVhdxCapturing");
                var safeFileName = ProcessRunner.EscapePowerShellString(Path.GetFileName(ImagePath));
                var letterCmd = $"(Get-Disk | Where-Object {{ $_.Location -like ('*' + {safeFileName} + '*') }} | Get-Partition | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter";
                var vhdLetter = (await _processRunner.RunPowerShellAsync(letterCmd, _log, ct)).Trim();
                var mountedLetter = RequireDriveLetter(vhdLetter, "mounted VHDX target");

                try
                {
                    await _processRunner.RunExeAsync("robocopy",
                        CloneWorkflowService.BuildVhdxCaptureArguments(captureSource, mountedLetter),
                        _log, ignoreStderrOnSuccess: true, ct: ct);
                }
                catch (Exception ex) when (CloneWorkflowService.IsMissingPrivilegeFailure(ex.Message))
                {
                    _log.Log("Robocopy refused auditing or backup-mode copies because this session lacks the " +
                             "required user rights. Retrying with ACLs and ownership only — audit entries will " +
                             "not be captured.");
                    await _processRunner.RunExeAsync("robocopy",
                        CloneWorkflowService.BuildVhdxCaptureArguments(captureSource, mountedLetter, privileged: false),
                        _log, ignoreStderrOnSuccess: true, ct: ct);
                }

                await _processRunner.RunDiskpartAsync(detachScript, _log, ct);
                detachCleanup.Complete();
            }

            StatusText = LocExtension.Get("StatusWritingManifest");
            var sourceVolume = _volumeByLetter.GetValueOrDefault(char.ToUpperInvariant(SelectedSourceDrive));
            var imageManifest = await DiskImageManifestService.CreateManifestAsync(
                ImagePath,
                SelectedSourceDrive,
                captureSource,
                sourceVolume,
                UpdateService.GetCurrentVersion(),
                _log,
                ct);

            if (vssSnapshot is not null)
            {
                await vssSnapshot.DisposeAsync();
                vssCleanup?.Complete();
                _log.Log("VSS snapshot cleaned up after successful capture.");
            }

            if (EncryptImage)
            {
                StatusText = LocExtension.Get("StatusEncryptingImage");
                var password = PromptForPassword(LocExtension.Get("EncryptPasswordPrompt"), LocExtension.Get("EncryptImageTitle"));
                if (string.IsNullOrEmpty(password))
                {
                    _log.Log("Image encryption skipped — no password provided.");
                }
                else
                {
                    var encPath = ImagePath + ".enc";
                    await ImageEncryptionService.EncryptFileAsync(ImagePath, encPath, password, _log, ct: ct);
                    await DiskImageManifestService.RebindManifestToEncryptedImageAsync(imageManifest, encPath, ct);
                    try { File.Delete(DiskImageManifestService.GetManifestPath(ImagePath)); } catch { }
                    try { File.Delete(ImagePath); } catch { }
                    ImagePath = encPath;
                }
            }

            _log.Log($"Image created: {ImagePath}");
            _dialog.ShowInfo(
                LocExtension.Format("ImageCreatedBody", ImagePath),
                LocExtension.Get("ImageCreatedTitle"));
        }
        catch (OperationCanceledException)
        {
            _log.Log("Image creation cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"Image creation failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("ImageCreationFailed", ex.Message),
                LocExtension.Get("CreateImageErrorTitle"));
        }
        finally
        {
            IsBusy = false;
            StatusText = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    internal async Task RestoreImageAsync()
    {
        if (SelectedTargetDisk is null || string.IsNullOrWhiteSpace(RestoreImagePath)) return;
        var targetIdentity = SelectedTargetDisk.ToIdentitySnapshot();

        var protectedTargets = await GetBitLockerProtectedTargetsAsync(SelectedTargetDisk.Number);
        if (protectedTargets.Count > 0 &&
            !_dialog.ConfirmDanger(
                BitLockerPreflight.BuildDestructiveConfirmation(
                    LocExtension.Format("OpRestoreImageToDisk", SelectedTargetDisk.Number),
                    protectedTargets),
                LocExtension.Get("BitLockerRestoreTitle")))
        {
            return;
        }

        if (!_dialog.ConfirmDanger(
            LocExtension.Format("RestoreDestroyWarning", targetIdentity.ConfirmationSummary),
            LocExtension.Get("ConfirmImageRestoreTitle"))) return;

        if (!_dialog.ConfirmDanger(
            LocExtension.Get("RestoreFinalConfirmation"),
            LocExtension.Get("ConfirmRestoreTitle"))) return;

        string restorePath = RestoreImagePath;
        string? tempDecrypted = null;
        var imageManifestValidation = await ValidateRestoreImageManifestOrConfirmAsync(restorePath, CancellationToken.None);
        if (imageManifestValidation is null)
            return;

        // The restore itself is refused further down in a simulated session. Stop here instead, before an
        // encrypted image is decrypted in full into the real temp folder.
        if (SimulationGuard.IsActive)
        {
            _log.Log("Image restore refused: simulated session.");
            _dialog.ShowError(
                LocExtension.Format("ImageRestoreFailed", CoreStrings.Get("SimulationRefused")),
                LocExtension.Get("RestoreErrorTitle"));
            return;
        }

        // The decrypted copy is the image without its encryption, so it goes on every way out of this
        // method: a declined hash prompt, a decrypt that fails after writing part of it, a changed target,
        // a failed or finished restore.
        using var decryptedCopy = new DecryptedImageCopy(_log);
        if (ImageEncryptionService.IsEncryptedImage(restorePath))
        {
            var password = PromptForPassword(LocExtension.Get("DecryptPasswordPrompt"), LocExtension.Get("DecryptImageTitle"));
            if (string.IsNullOrEmpty(password))
            {
                _dialog.ShowWarning(
                    LocExtension.Get("RestoreCancelledNoPassword"),
                    LocExtension.Get("EncryptedImageTitle"));
                return;
            }
            tempDecrypted = Path.Combine(Path.GetTempPath(), "PartitionPilot",
                Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(restorePath)) +
                Path.GetExtension(Path.GetFileNameWithoutExtension(restorePath)));
            decryptedCopy.FilePath = tempDecrypted;
            Directory.CreateDirectory(Path.GetDirectoryName(tempDecrypted)!);
            try
            {
                await ImageEncryptionService.DecryptFileAsync(restorePath, tempDecrypted, password, _log);
                if (!await ValidateDecryptedImageHashOrConfirmAsync(tempDecrypted, imageManifestValidation.Manifest, CancellationToken.None))
                    return;
                restorePath = tempDecrypted;
            }
            catch (Exception ex)
            {
                _dialog.ShowError(
                    LocExtension.Format("DecryptionFailed", ex.Message),
                    LocExtension.Get("DecryptErrorTitle"));
                return;
            }
        }

        if (!await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
                targetIdentity, LocExtension.Get("RestoreTargetChangedTitle"), _wmiService, _log, _dialog))
            return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsBusy = true;
        StatusText = LocExtension.Format("StatusRestoringImage", SelectedTargetDisk.Number);

        var targetLocks = new List<VolumeLock>();
        try
        {
            await using var cleanup = new OperationCleanupScope(_log);
            using var awake = KeepAwakeScope.Begin($"restoring an image to Disk {SelectedTargetDisk.Number}", _log);
            await targetIdentity.VerifyCurrentAsync(_wmiService);

            var ext = Path.GetExtension(restorePath).ToLowerInvariant();
            var diskNum = SelectedTargetDisk.Number;
            char? restoredWindowsDrive = null;

            StatusText = LocExtension.Get("StatusSavingTargetSnapshot");
            await _backup.SaveSnapshotForDestructiveOperationAsync(diskNum, "image restore", ct);

            // Best-effort lock volumes on target disk before clearing
            var targetPartitions = await _wmiService.GetPartitionsAsync(diskNum);
            targetLocks = targetPartitions
                .Where(p => p.DriveLetter.HasValue)
                .Select(p => VolumeLockService.RequireLock(p.DriveLetter!.Value, _log))
                .ToList();

            StatusText = LocExtension.Get("StatusClearingTarget");
            var clearCmd = $"Clear-Disk -Number {diskNum} -RemoveData -RemoveOEM -Confirm:$false";
            await _processRunner.RunPowerShellAsync(clearCmd, _log, ct);

            var initCmd = $"Initialize-Disk -Number {diskNum} -PartitionStyle GPT -Confirm:$false";
            await _processRunner.RunPowerShellAsync(initCmd, _log, ct);

            if (ext == ".wim")
            {
                StatusText = LocExtension.Get("StatusApplyingWim");
                var partCmd = $"New-Partition -DiskNumber {diskNum} -UseMaximumSize -AssignDriveLetter | Format-Volume -FileSystem NTFS -Confirm:$false";
                await _processRunner.RunPowerShellAsync(partCmd, _log, ct);

                var letterCmd = $"(Get-Partition -DiskNumber {diskNum} | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter";
                var targetLetter = (await _processRunner.RunPowerShellAsync(letterCmd, _log, ct)).Trim();
                var applyLetter = RequireDriveLetter(targetLetter, "target partition");

                var escapedRestorePath = ProcessRunner.ValidateNativePathArgument(restorePath);
                await _processRunner.RunExeAsync("dism.exe",
                    $"/Apply-Image /ImageFile:\"{escapedRestorePath}\" /ApplyDir:{applyLetter}:\\ /Index:1 /CheckIntegrity /Verify", _log, ct: ct);
                restoredWindowsDrive = applyLetter;
            }
            else
            {
                StatusText = LocExtension.Get("StatusMountingVhdx");
                await _processRunner.RunPowerShellAsync(
                    CloneWorkflowService.BuildMountImageCommand(restorePath), _log, ct);

                var unmountCmd = $"Dismount-DiskImage -ImagePath {ProcessRunner.EscapePowerShellString(restorePath)}";
                var mountCleanup = cleanup.Register(
                    $"Dismount restore source image {restorePath}",
                    () => _processRunner.RunPowerShellAsync(unmountCmd, _log),
                    $"Run Dismount-DiskImage for {restorePath} from an elevated PowerShell session.");

                var srcLetterCmd = $"(Get-DiskImage -ImagePath {ProcessRunner.EscapePowerShellString(restorePath)} | Get-Disk | Get-Partition | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter";
                var srcLetter = (await _processRunner.RunPowerShellAsync(srcLetterCmd, _log, ct)).Trim();
                var sourceLetter = RequireDriveLetter(srcLetter, "mounted source image");

                var partCmd = $"New-Partition -DiskNumber {diskNum} -UseMaximumSize -AssignDriveLetter | Format-Volume -FileSystem NTFS -Confirm:$false";
                await _processRunner.RunPowerShellAsync(partCmd, _log, ct);

                var destLetterCmd = $"(Get-Partition -DiskNumber {diskNum} | Where-Object {{ $_.DriveLetter }} | Select-Object -First 1).DriveLetter";
                var destLetter = (await _processRunner.RunPowerShellAsync(destLetterCmd, _log, ct)).Trim();
                var destinationLetter = RequireDriveLetter(destLetter, "restore destination partition");

                try
                {
                    await _processRunner.RunExeAsync("robocopy",
                        CloneWorkflowService.BuildVhdxRestoreArguments(sourceLetter, destinationLetter),
                        _log, ignoreStderrOnSuccess: true, ct: ct);
                }
                catch (Exception ex) when (CloneWorkflowService.IsMissingPrivilegeFailure(ex.Message))
                {
                    _log.Log("Robocopy refused auditing or backup-mode copies because this session lacks the " +
                             "required user rights. Retrying with ACLs and ownership only; audit entries will " +
                             "not be restored.");
                    await _processRunner.RunExeAsync("robocopy",
                        CloneWorkflowService.BuildVhdxRestoreArguments(sourceLetter, destinationLetter, privileged: false),
                        _log, ignoreStderrOnSuccess: true, ct: ct);
                }
                restoredWindowsDrive = destinationLetter;

                await _processRunner.RunPowerShellAsync(unmountCmd, _log, ct);
                mountCleanup.Complete();
            }

            StatusText = LocExtension.Get("StatusAuditingRestore");
            var bootAudit = await RunBootabilityAuditAsync(diskNum, restoredWindowsDrive, ct);
            var bootAuditReport = bootAudit.FormatReport();
            _log.Log($"Image restored to Disk {diskNum}.");
            _log.Log(bootAuditReport);

            var restoreSummary = CloneWorkflowService.WithSysprepNote(
                LocExtension.Format("RestoreCompleteBody", diskNum, bootAuditReport),
                bootAudit.WindowsDriveLetter is not null);
            if (bootAudit.Status == BootabilityAuditStatus.Pass)
                _dialog.ShowInfo(restoreSummary, LocExtension.Get("RestoreCompleteTitle"));
            else
                _dialog.ShowWarning(restoreSummary, LocExtension.Get("RestoreCompleteWarningsTitle"));
        }
        catch (OperationCanceledException)
        {
            _log.Log("Image restore cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"Image restore failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("ImageRestoreFailed", ex.Message),
                LocExtension.Get("RestoreErrorTitle"));
        }
        finally
        {
            foreach (var l in targetLocks) l?.Dispose();
            IsBusy = false;
            StatusText = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task SectorCloneAsync()
    {
        if (CloneSourceDisk is null || CloneDestDisk is null) return;
        var sourceIdentity = CloneSourceDisk.ToIdentitySnapshot();
        var destIdentity = CloneDestDisk.ToIdentitySnapshot();
        var mapPath = CloneRescueMode && !string.IsNullOrWhiteSpace(CloneMapPath) ? CloneMapPath.Trim() : null;
        RescueMapOptions? mapOptions = null;

        try
        {
            await SectorCloneService.ValidateCloneAsync(CloneSourceDisk, CloneDestDisk, _wmiService, mapPath);
            if (mapPath is not null)
            {
                mapOptions = RescueMapOptions.For(System.IO.Path.GetFullPath(mapPath), CloneSourceDisk, CloneDestDisk);
                var map = SectorCloneService.OpenRescueMap(mapOptions, CloneSourceDisk.Size, CloneSourceDisk.LogicalSectorSize);
                _log.Log(SectorCloneService.DescribeRescueMap(map, mapOptions.Path));
            }
        }
        catch (Exception ex)
        {
            _dialog.ShowError(ex.Message, LocExtension.Get("CloneValidationFailedTitle"));
            return;
        }

        var protectedTargets = await GetBitLockerProtectedTargetsAsync(CloneDestDisk.Number);
        if (protectedTargets.Count > 0 &&
            !_dialog.ConfirmDanger(
                BitLockerPreflight.BuildDestructiveConfirmation(
                    LocExtension.Format("OpSectorCloneToDisk", CloneDestDisk.Number), protectedTargets),
                LocExtension.Get("BitLockerCloneTitle")))
            return;

        if (!DestructiveWorkflowGuard.ConfirmPrompts(
                CloneWorkflowService.BuildSectorClonePrompts(sourceIdentity, destIdentity), _dialog))
            return;

        if (!await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
                sourceIdentity, LocExtension.Get("CloneSourceChangedTitle"), _wmiService, _log, _dialog))
            return;
        if (!await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
                destIdentity, LocExtension.Get("CloneDestinationChangedTitle"), _wmiService, _log, _dialog))
            return;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        IsBusy = true;
        StatusText = LocExtension.Format("StatusCloning", CloneSourceDisk.Number, CloneDestDisk.Number);
        CloneProgressText = LocExtension.Get("CloneStarting");
        CloneProgressPercent = 0;

        var volumeLocks = new List<VolumeLock>();
        try
        {
            await sourceIdentity.VerifyCurrentAsync(_wmiService);
            await destIdentity.VerifyCurrentAsync(_wmiService);

            StatusText = LocExtension.Get("StatusSavingDestSnapshot");
            await _backup.SaveSnapshotForDestructiveOperationAsync(CloneDestDisk.Number, "sector clone", ct);

            // Checked on the source before its volumes are locked: a clone whose disk ID collides comes up
            // offline with no drive letters, so the copy itself can't be looked at afterwards.
            var sourceHoldsWindows = await BootabilityAuditService.HoldsWindowsAsync(
                await _wmiService.GetPartitionsAsync(CloneSourceDisk.Number), _processRunner, _log, ct);

            // The source is only read, but its volumes are locked as well so it holds still through the
            // copy and the verification. Each lock goes into the list as it is taken, so one that fails
            // doesn't leave the earlier ones behind.
            var partitions = (await _wmiService.GetPartitionsAsync(CloneDestDisk.Number))
                .Concat(await _wmiService.GetPartitionsAsync(CloneSourceDisk.Number));
            foreach (var partition in partitions)
            {
                if (partition.DriveLetter is { } letter)
                    volumeLocks.Add(VolumeLockService.RequireLock(letter, _log));
            }

            var progress = new Progress<SectorCloneProgress>(p =>
            {
                CloneProgressText = LocExtension.Format("CloneProgressLine",
                    p.ProgressText, p.RateText, p.EstimatedRemaining.ToString(@"hh\:mm\:ss", CultureInfo.CurrentCulture));
                CloneProgressPercent = p.PercentComplete;
                SetProgressStatus(LocExtension.Format("StatusCloningPercent",
                    p.PercentComplete.ToString("F1", CultureInfo.CurrentCulture)), p.PercentComplete);
            });

            var cloneResult = await SectorCloneService.CloneAsync(
                CloneSourceDisk.Number, CloneDestDisk.Number, CloneSourceDisk.Size,
                CloneDestDisk.Size, CloneDestDisk.LogicalSectorSize,
                _log, progress, ct, rescue: CloneRescueMode, verify: CloneVerify, map: mapOptions);

            CloneProgressPercent = 100;
            StatusText = LocExtension.Get("StatusAuditingClone");
            var bootAudit = await RunBootabilityAuditAsync(CloneDestDisk.Number, null, ct);
            var bootAuditReport = bootAudit.FormatReport();
            _log.Log(bootAuditReport);
            CloneProgressText = $"{cloneResult.FormatReport()}\n\n{bootAuditReport}";

            var summary = CloneWorkflowService.BuildCompletionSummary(
                CloneSourceDisk.Number,
                CloneDestDisk.Number,
                cloneResult.FormatReport(),
                bootAuditReport,
                sourceHoldsWindows);
            if (cloneResult.HasBadSectors || !cloneResult.VerificationPassed || bootAudit.Status != BootabilityAuditStatus.Pass)
                _dialog.ShowWarning(summary, LocExtension.Get("CloneCompleteWarningsTitle"));
            else
                _dialog.ShowInfo(summary, LocExtension.Get("CloneCompleteTitle"));
        }
        catch (OperationCanceledException)
        {
            _log.Log("Sector clone cancelled.");
            CloneProgressText = WithMapCarryOn(LocExtension.Get("CloneCancelled"), mapOptions);
        }
        catch (Exception ex)
        {
            _log.Log($"Sector clone failed: {ex.Message}");
            _dialog.ShowError(
                WithMapCarryOn(LocExtension.Format("SectorCloneFailed", ex.Message), mapOptions),
                LocExtension.Get("CloneErrorTitle"));
            CloneProgressText = WithMapCarryOn(LocExtension.Format("CloneFailedShort", ex.Message), mapOptions);
        }
        finally
        {
            foreach (var l in volumeLocks) l.Dispose();
            IsBusy = false;
            StatusText = "";
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>A stopped rescue clone says where its map is, so the next start carries on instead of starting over.</summary>
    private static string WithMapCarryOn(string message, RescueMapOptions? map) =>
        map is not null && System.IO.File.Exists(map.Path)
            ? $"{message}\n\n{CoreStrings.Format("RescueMapCarryOn", map.Path)}"
            : message;

    public static char RequireDriveLetter(string? value, string context)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length != 1 || !char.IsLetter(trimmed[0]))
            throw new InvalidOperationException($"Could not resolve a drive letter for the {context}.");

        return char.ToUpperInvariant(trimmed[0]);
    }

    private void UpdateImagePreflightSummary()
    {
        if (SelectedSourceDrive == default)
        {
            ImagePreflightSummary = LocExtension.Get("PreflightChooseSource");
            return;
        }

        if (string.IsNullOrWhiteSpace(ImagePath))
        {
            ImagePreflightSummary = LocExtension.Get("PreflightChooseDestination");
            return;
        }

        try
        {
            var preflight = PreflightSelectedImageDestination();
            ImagePreflightSummary = LocExtension.Format("PreflightEstimate",
                SizeUtil.Format(preflight.EstimatedRequiredBytes),
                SizeUtil.Format(preflight.DestinationFreeBytes));
        }
        catch (Exception ex)
        {
            ImagePreflightSummary = LocExtension.Format("PreflightDestinationCheck", ex.Message);
        }
    }

    private ImageDestinationPreflight PreflightSelectedImageDestination()
    {
        var requiredBytes = EstimateSelectedImageBytes();
        return DiskImageWorkflowService.PreflightDestination(
            ImagePath,
            SelectedSourceDrive,
            requiredBytes,
            Directory.Exists,
            File.Exists,
            root => new DriveInfo(root).AvailableFreeSpace);
    }

    private long EstimateSelectedImageBytes()
    {
        return _volumeByLetter.TryGetValue(char.ToUpperInvariant(SelectedSourceDrive), out var volume)
            ? DiskImageWorkflowService.EstimateImageBytes(volume.Size, volume.SizeRemaining)
            : 0;
    }

    private void GuardSourceVolumeForImageCapture(char sourceDrive)
    {
        DiskImageWorkflowService.GuardSourceVolumeForCapture(sourceDrive, _sourceBitLockerByLetter);
    }

    private Task<List<string>> GetBitLockerProtectedTargetsAsync(int diskNumber) =>
        _wmiService.GetBitLockerProtectedTargetsAsync(diskNumber);

    private async Task<DiskImageManifestValidation?> ValidateRestoreImageManifestOrConfirmAsync(string imagePath, CancellationToken ct)
    {
        var validation = await DiskImageManifestService.ValidateManifestAsync(imagePath, ct);
        if (validation.IsValid)
        {
            _log.Log($"Image manifest validated for restore: {imagePath}");
            return validation;
        }

        _log.Log($"Image manifest validation failed/degraded: {validation.Status} - {validation.Detail}");
        return _dialog.ConfirmWarning(
            LocExtension.Format("ManifestDegradedBody", validation.Detail),
            LocExtension.Get("ManifestVerificationTitle"))
            ? validation
            : null;
    }

    private async Task<BootabilityAuditReport> RunBootabilityAuditAsync(int diskNumber, char? knownWindowsDrive, CancellationToken ct)
    {
        try
        {
            return await BootabilityAuditService.AuditAsync(
                diskNumber,
                _wmiService,
                _processRunner,
                _log,
                knownWindowsDrive,
                ct,
                OfflineSystemHiveReader.Default);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Log($"Bootability audit failed: {ex.Message}");
            return new BootabilityAuditReport
            {
                DiskNumber = diskNumber,
                Status = BootabilityAuditStatus.Warning,
                SuggestedBootRepairPlan = $"Run `pp boot-audit --disk {diskNumber}` after refreshing disk inventory.",
                Issues =
                {
                    new BootabilityAuditIssue
                    {
                        Severity = BootabilityAuditStatus.Warning,
                        Code = "BootAuditFailed",
                        Message = LocExtension.Format("BootAuditIncomplete", ex.Message),
                        Remediation = LocExtension.Get("BootAuditRemediation")
                    }
                }
            };
        }
    }

    private async Task<bool> ValidateDecryptedImageHashOrConfirmAsync(string decryptedPath, DiskImageManifest? manifest, CancellationToken ct)
    {
        if (manifest is null || string.IsNullOrWhiteSpace(manifest.PlainImageSha256))
            return true;

        var actual = await DiskImageManifestService.ComputeSha256HexAsync(decryptedPath, ct);
        if (string.Equals(actual, manifest.PlainImageSha256, StringComparison.OrdinalIgnoreCase))
        {
            _log.Log("Decrypted image hash matches manifest plain-image hash.");
            return true;
        }

        _log.Log($"Decrypted image hash mismatch. Expected {manifest.PlainImageSha256}, got {actual}.");
        return _dialog.ConfirmWarning(
            LocExtension.Format("DecryptedHashMismatchBody", manifest.PlainImageSha256, actual),
            LocExtension.Get("DecryptedImageVerificationTitle"));
    }

    private static string? PromptForInput(string message, string title)
    {
        var dialog = new Dialogs.PasswordPromptDialog(message, title)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        return dialog.ShowDialog() == true ? dialog.Password : null;
    }

    /// <summary>Deletes the decrypted copy of an encrypted image when the restore that made it ends.</summary>
    private sealed class DecryptedImageCopy(ActivityLog log) : IDisposable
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
}
