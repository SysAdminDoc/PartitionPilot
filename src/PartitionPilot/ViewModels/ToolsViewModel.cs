using System.Collections.ObjectModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace PartitionPilot;

public class ToolsViewModel : ViewModelBase
{
    private readonly IWmiDiskService _wmiService;
    private readonly ProcessRunner _processRunner;
    private readonly ActivityLog _log;
    private readonly IDialogService _dialog;
    private readonly PartitionTableBackup _backup;
    private List<PhysicalDiskInfo> _physicalDisks = new();

    // ──────────────────────── MBR → GPT ────────────────────────

    public ObservableCollection<DiskInfo> MbrDisks { get; } = new();

    private DiskInfo? _selectedMbrDisk;
    public DiskInfo? SelectedMbrDisk
    {
        get => _selectedMbrDisk;
        set
        {
            if (SetProperty(ref _selectedMbrDisk, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _legacyBootReason = "";
    /// <summary>Why this PC's system disk should be converted, when it starts Windows in legacy BIOS mode; empty otherwise.</summary>
    public string LegacyBootReason
    {
        get => _legacyBootReason;
        private set
        {
            if (SetProperty(ref _legacyBootReason, value))
                OnPropertyChanged(nameof(HasLegacyBootReason));
        }
    }

    public bool HasLegacyBootReason => LegacyBootReason.Length > 0;

    // ──────────────────────── FAT32 → NTFS ────────────────────────

    public ObservableCollection<char> Fat32Volumes { get; } = new();

    private char _selectedFat32Volume;
    public char SelectedFat32Volume
    {
        get => _selectedFat32Volume;
        set
        {
            if (SetProperty(ref _selectedFat32Volume, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    // ──────────────────────── Check / Optimize ────────────────────────

    public ObservableCollection<char> DriveLetters { get; } = new();

    public ObservableCollection<char> CheckVolumes => DriveLetters;

    private char _selectedCheckVolume;
    public char SelectedCheckVolume
    {
        get => _selectedCheckVolume;
        set
        {
            if (SetProperty(ref _selectedCheckVolume, value))
                SelectedCheckDrive = value;
        }
    }

    private char _selectedCheckDrive;
    public char SelectedCheckDrive
    {
        get => _selectedCheckDrive;
        set
        {
            if (SetProperty(ref _selectedCheckDrive, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _checkMode = "Scan";
    public string CheckMode
    {
        get => _checkMode;
        set
        {
            if (SetProperty(ref _checkMode, value))
            {
                OnPropertyChanged(nameof(CheckIsScan));
                OnPropertyChanged(nameof(CheckIsSpotFix));
                OnPropertyChanged(nameof(CheckIsOffline));
            }
        }
    }

    public bool CheckIsScan
    {
        get => CheckMode == "Scan";
        set { if (value) CheckMode = "Scan"; }
    }

    public bool CheckIsSpotFix
    {
        get => CheckMode == "SpotFix";
        set { if (value) CheckMode = "SpotFix"; }
    }

    public bool CheckIsOffline
    {
        get => CheckMode == "OfflineScanAndFix";
        set { if (value) CheckMode = "OfflineScanAndFix"; }
    }

    public ObservableCollection<char> OptVolumes => DriveLetters;

    private char _selectedOptVolume;
    public char SelectedOptVolume
    {
        get => _selectedOptVolume;
        set
        {
            if (SetProperty(ref _selectedOptVolume, value))
                SelectedOptDrive = value;
        }
    }

    private char _selectedOptDrive;
    public char SelectedOptDrive
    {
        get => _selectedOptDrive;
        set
        {
            if (SetProperty(ref _selectedOptDrive, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _optimizeMode = "Analyze";
    public string OptimizeMode
    {
        get => _optimizeMode;
        set
        {
            if (SetProperty(ref _optimizeMode, value))
            {
                OnPropertyChanged(nameof(OptIsAnalyze));
                OnPropertyChanged(nameof(OptIsDefrag));
                OnPropertyChanged(nameof(OptIsTrim));
            }
        }
    }

    public bool OptIsAnalyze
    {
        get => OptimizeMode == "Analyze";
        set { if (value) OptimizeMode = "Analyze"; }
    }

    public bool OptIsDefrag
    {
        get => OptimizeMode == "Defrag";
        set { if (value) OptimizeMode = "Defrag"; }
    }

    public bool OptIsTrim
    {
        get => OptimizeMode == "Retrim";
        set { if (value) OptimizeMode = "Retrim"; }
    }

    // ──────────────────────── Wipe ────────────────────────

    public ObservableCollection<DiskInfo> AllDisks { get; } = new();

    public ObservableCollection<VolumeInfo> WipeVolumes { get; } = new();

    public ObservableCollection<DiskInfo> WipeTargets => AllDisks;

    private VolumeInfo? _selectedWipeVolume;
    public VolumeInfo? SelectedWipeVolume
    {
        get => _selectedWipeVolume;
        set
        {
            if (SetProperty(ref _selectedWipeVolume, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private DiskInfo? _selectedWipeTarget;
    public DiskInfo? SelectedWipeTarget
    {
        get => _selectedWipeTarget;
        set
        {
            if (SetProperty(ref _selectedWipeTarget, value))
                SelectedWipeDrive = value;
        }
    }

    private DiskInfo? _selectedWipeDrive;
    public DiskInfo? SelectedWipeDrive
    {
        get => _selectedWipeDrive;
        set
        {
            if (SetProperty(ref _selectedWipeDrive, value))
            {
                OnPropertyChanged(nameof(IsNvmeSanitizeAvailable));
                OnPropertyChanged(nameof(NvmeSanitizeAvailabilityText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    private string _wipeMode = "SinglePass";
    public string WipeMode
    {
        get => _wipeMode;
        set
        {
            if (SetProperty(ref _wipeMode, value))
            {
                OnPropertyChanged(nameof(WipeIsFreeSpace));
                OnPropertyChanged(nameof(WipeIsFullDisk));
                OnPropertyChanged(nameof(WipeIsQuickClear));
                OnPropertyChanged(nameof(WipeIsThreePass));
                OnPropertyChanged(nameof(WipeIsSevenPass));
                OnPropertyChanged(nameof(WipeIsOverwrite));
                OnPropertyChanged(nameof(WipeIsNvmeSanitize));
                OnPropertyChanged(nameof(IsNvmeSanitizeAvailable));
                OnPropertyChanged(nameof(NvmeSanitizeAvailabilityText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool WipeIsFreeSpace
    {
        get => WipeMode == "FreeSpace";
        set { if (value) WipeMode = "FreeSpace"; }
    }

    public bool WipeIsFullDisk
    {
        get => WipeMode == "SinglePass";
        set { if (value) WipeMode = "SinglePass"; }
    }

    public bool WipeIsQuickClear
    {
        get => WipeMode == "QuickClear";
        set { if (value) WipeMode = "QuickClear"; }
    }

    public bool WipeIsThreePass
    {
        get => WipeMode == "ThreePass";
        set { if (value) WipeMode = "ThreePass"; }
    }

    public bool WipeIsSevenPass
    {
        get => WipeMode == "SevenPass";
        set { if (value) WipeMode = "SevenPass"; }
    }

    /// <summary>One of the modes that overwrites the whole disk sector by sector.</summary>
    public bool WipeIsOverwrite => WipeIsFullDisk || WipeIsThreePass || WipeIsSevenPass;

    /// <summary>How many times the chosen overwrite mode writes the disk.</summary>
    internal int WipePassCount => WipeIsSevenPass ? 7 : WipeIsThreePass ? 3 : 1;

    public bool WipeIsNvmeSanitize
    {
        get => WipeMode is "NvmeBlockErase" or "NvmeCryptoErase";
        set { if (value) WipeMode = "NvmeBlockErase"; }
    }

    public bool IsNvmeSanitizeAvailable =>
        SecureEraseService.CanSanitizeDisk(SelectedWipeDrive, _physicalDisks, out _);

    public string NvmeSanitizeAvailabilityText
    {
        get
        {
            SecureEraseService.CanSanitizeDisk(SelectedWipeDrive, _physicalDisks, out var reason);
            return reason;
        }
    }

    private bool _useCryptoErase;
    public bool UseCryptoErase
    {
        get => _useCryptoErase;
        set => SetProperty(ref _useCryptoErase, value);
    }

    // ──────────────────────── Boot Repair ────────────────────────

    public ObservableCollection<char> WindowsInstalls => DriveLetters;

    private char _selectedWindowsInstall;
    public char SelectedWindowsInstall
    {
        get => _selectedWindowsInstall;
        set
        {
            if (SetProperty(ref _selectedWindowsInstall, value))
                SelectedBootDrive = value;
        }
    }

    private char _selectedBootDrive;
    public char SelectedBootDrive
    {
        get => _selectedBootDrive;
        set
        {
            if (SetProperty(ref _selectedBootDrive, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    // ──────────────────────── Surface Test ────────────────────────

    public ObservableCollection<char> SurfaceTestVolumes => DriveLetters;

    private char _selectedSurfaceTestVolume;
    public char SelectedSurfaceTestVolume
    {
        get => _selectedSurfaceTestVolume;
        set
        {
            if (SetProperty(ref _selectedSurfaceTestVolume, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _surfaceTestResults = "";
    public string SurfaceTestResults
    {
        get => _surfaceTestResults;
        set => SetProperty(ref _surfaceTestResults, value);
    }

    // ──────────────────────── Capacity Check ────────────────────────

    /// <summary>USB disks and memory cards: the only disks the capacity check runs on.</summary>
    public ObservableCollection<DiskInfo> CapacityCheckDisks { get; } = new();

    private DiskInfo? _selectedCapacityCheckDisk;
    public DiskInfo? SelectedCapacityCheckDisk
    {
        get => _selectedCapacityCheckDisk;
        set
        {
            if (SetProperty(ref _selectedCapacityCheckDisk, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _capacityCheckResults = "";
    public string CapacityCheckResults
    {
        get => _capacityCheckResults;
        set => SetProperty(ref _capacityCheckResults, value);
    }

    // ──────────────────────── Dev Drive ────────────────────────

    private async Task CreateDevDriveAsync()
    {
        if (SelectedDevDriveLetter == default) return;

        if (!IsDevDriveSupported)
        {
            _dialog.ShowError(
                LocExtension.Get("DevDriveNotSupportedBody"),
                LocExtension.Get("DevDriveNotSupportedTitle"));
            return;
        }

        // A Dev Drive is a ReFS volume, and Windows stops mounting ReFS on USB disks and memory cards.
        var refsBlock = FilesystemCapabilityService.GetRefsRemovableBlock(
            await GetBusTypeOfVolumeAsync(SelectedDevDriveLetter));
        if (refsBlock is not null)
        {
            _log.Log($"Dev Drive on {SelectedDevDriveLetter}: blocked by filesystem policy: {refsBlock}");
            _dialog.ShowError(refsBlock, LocExtension.Get("FilesystemUnsupportedTitle"));
            return;
        }

        if (!_dialog.ConfirmWarning(
            LocExtension.Format("DevDriveConfirmBody", SelectedDevDriveLetter),
            LocExtension.Get("DevDriveConfirmTitle"))) return;

        if (!ConfirmBitLockerDestructiveVolume(
                LocExtension.Format("OpCreateDevDrive", SelectedDevDriveLetter), SelectedDevDriveLetter))
            return;

        var ct = BeginOperation(LocExtension.Format("StatusCreatingDevDrive", SelectedDevDriveLetter));
        try
        {
            _log.Log($"Formatting {SelectedDevDriveLetter}: as Dev Drive (ReFS)...");
            var cmd = $"Format-Volume -DriveLetter '{SelectedDevDriveLetter}' -DevDrive -FileSystem ReFS -Confirm:$false";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log, ct);
            _log.Log($"Dev Drive result: {result.Trim()}");

            StatusText = LocExtension.Get("StatusDesignatingDevDrive");
            await _processRunner.RunExeAsync("fsutil", $"devdrv trust {SelectedDevDriveLetter}:", _log, ct: ct);
            _log.Log($"Dev Drive {SelectedDevDriveLetter}: designated as trusted.");

            _dialog.ShowInfo(
                LocExtension.Format("DevDriveCreatedBody", SelectedDevDriveLetter),
                LocExtension.Get("DevDriveCreatedTitle"));
            await RefreshDriveListsAsync();
        }
        catch (OperationCanceledException)
        {
            _log.Log("Dev Drive creation cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"Dev Drive creation failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("DevDriveFailed", ex.Message),
                LocExtension.Get("DevDriveErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    // ──────────────────────── Benchmark ────────────────────────

    public ObservableCollection<char> BenchDrives => DriveLetters;

    private char _selectedBenchDrive;
    public char SelectedBenchDrive
    {
        get => _selectedBenchDrive;
        set
        {
            if (SetProperty(ref _selectedBenchDrive, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _benchmarkResults = "";
    public string BenchmarkResults
    {
        get => _benchmarkResults;
        set => SetProperty(ref _benchmarkResults, value);
    }

    private BenchmarkResult? _lastBenchmarkResult;
    public bool HasBenchmarkResult => _lastBenchmarkResult is not null;

    // ──────────────────────── Dev Drive ────────────────────────

    private char _selectedDevDriveLetter;
    public char SelectedDevDriveLetter
    {
        get => _selectedDevDriveLetter;
        set
        {
            if (SetProperty(ref _selectedDevDriveLetter, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsDevDriveSupported { get; } = Environment.OSVersion.Version.Build >= 22621;

    // ──────────────────────── Shared ────────────────────────

    private CancellationTokenSource? _cts;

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

    /// <summary>
    /// Queues "clear Active on partition N of disk D" on the Partitions tab, where the rest of the pending
    /// operations wait for Apply All. Set by the main window; MBR2GPT validation uses it for its fix.
    /// </summary>
    public Action<int, int>? QueueClearActive { get; set; }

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

    // ──────────────────────── Commands ────────────────────────

    public ICommand ValidateMbrToGptCommand { get; }
    public ICommand ConvertMbrToGptCommand { get; }
    public ICommand RenewBitLockerProtectorCommand { get; }
    public ICommand ConvertFat32Command { get; }
    public ICommand RunFsCheckCommand { get; }
    public ICommand RunOptimizeCommand { get; }
    public ICommand RunWipeCommand { get; }
    public ICommand RunBootRepairCommand { get; }
    public ICommand RunBenchmarkCommand { get; }
    public ICommand RunSurfaceTestCommand { get; }
    public ICommand RunCapacityCheckCommand { get; }
    public ICommand CreateDevDriveCommand { get; }
    public ICommand ExportBenchmarkCommand { get; }
    public ICommand RefreshCommand { get; }
    public ICommand CancelCommand { get; }

    public ToolsViewModel(IWmiDiskService wmiService, ProcessRunner processRunner, ActivityLog log, IDialogService dialog)
    {
        _wmiService = wmiService;
        _processRunner = processRunner;
        _log = log;
        _dialog = dialog;
        _backup = new PartitionTableBackup(wmiService, log);

        ValidateMbrToGptCommand = new AsyncRelayCommand(_ => ValidateMbrToGptAsync(), _ => SelectedMbrDisk is not null);
        ConvertMbrToGptCommand = new AsyncRelayCommand(_ => ConvertMbrToGptAsync(), _ => SelectedMbrDisk is not null);
        RenewBitLockerProtectorCommand = new AsyncRelayCommand(_ => RenewBitLockerProtectorAsync());
        ConvertFat32Command = new AsyncRelayCommand(_ => ConvertFat32Async(), _ => SelectedFat32Volume != default);
        RunFsCheckCommand = new AsyncRelayCommand(_ => RunFsCheckAsync(), _ => SelectedCheckVolume != default);
        RunOptimizeCommand = new AsyncRelayCommand(_ => RunOptimizeAsync(), _ => SelectedOptVolume != default);
        RunWipeCommand = new AsyncRelayCommand(
            _ => RunWipeAsync(),
            _ => CanRunWipe());
        RunBootRepairCommand = new AsyncRelayCommand(_ => RunBootRepairAsync(), _ => SelectedBootDrive != default);
        RunBenchmarkCommand = new AsyncRelayCommand(_ => RunBenchmarkAsync(SelectedBenchDrive), _ => SelectedBenchDrive != default);
        RunSurfaceTestCommand = new AsyncRelayCommand(_ => RunSurfaceTestAsync(), _ => SelectedSurfaceTestVolume != default);
        RunCapacityCheckCommand = new AsyncRelayCommand(_ => RunCapacityCheckAsync(), _ => SelectedCapacityCheckDisk is not null);
        CreateDevDriveCommand = new AsyncRelayCommand(_ => CreateDevDriveAsync(), _ => IsDevDriveSupported && SelectedDevDriveLetter != default);
        ExportBenchmarkCommand = new WpfRelayCommand(_ => ExportBenchmarkResult(), _ => _lastBenchmarkResult is not null);
        RefreshCommand = new AsyncRelayCommand(_ => RefreshDriveListsAsync());
        CancelCommand = new WpfRelayCommand(_ => CancelCurrentOperation(), _ => IsBusy && _cts is not null);
    }

    private bool CanRunWipe()
    {
        if (WipeIsFreeSpace)
            return SelectedWipeVolume?.DriveLetter is not null;

        if (WipeIsThreePass || WipeIsSevenPass)
            return SelectedWipeDrive is not null;

        if (SelectedWipeDrive is null)
            return false;

        return !WipeIsNvmeSanitize || IsNvmeSanitizeAvailable;
    }

    private CancellationToken BeginOperation(string status)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        StatusText = status;
        IsBusy = true;
        return _cts.Token;
    }

    private void EndOperation(string? status = null)
    {
        StatusText = status ?? "";
        IsBusy = false;
        _cts?.Dispose();
        _cts = null;
    }

    private void CancelCurrentOperation()
    {
        _cts?.Cancel();
        _log.Log("Operation cancelled by user.");
        StatusText = LocExtension.Get("StatusCancelling");
    }

    // ──────────────────────── Refresh ────────────────────────

    public async Task RefreshDriveListsAsync()
    {
        IsBusy = true;
        try
        {
            _log.Log("Refreshing tools drive lists...");

            var disks = await _wmiService.GetDisksAsync();
            var volumes = await _wmiService.GetVolumesAsync();
            var physicalDisks = await _wmiService.GetPhysicalDisksAsync();
            var bitlockerStatus = await _wmiService.GetBitLockerStatusAsync();

            var mbrOnly = disks.Where(d => d.PartitionStyle.Equals("MBR", StringComparison.OrdinalIgnoreCase)).ToList();
            var legacyBootDisk = await LegacyBiosBoot.FindDiskAsync(mbrOnly, _wmiService, _processRunner, _log);
            var letters = volumes
                .Where(v => v.DriveLetter.HasValue)
                .Select(v => v.DriveLetter!.Value)
                .OrderBy(c => c)
                .ToList();

            var fat32Letters = volumes
                .Where(v => v.DriveLetter.HasValue && v.FileSystemType.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
                .Select(v => v.DriveLetter!.Value)
                .OrderBy(c => c)
                .ToList();

            Application.Current.Dispatcher.Invoke(() =>
            {
                _physicalDisks = physicalDisks;

                foreach (var volume in volumes.Where(v => v.DriveLetter.HasValue))
                {
                    if (bitlockerStatus.TryGetValue(volume.DriveLetter!.Value, out var status))
                        volume.EncryptionStatus = status;
                }

                // Clearing a list makes its ComboBox push null into the bound selection, so every choice is
                // read before anything is cleared. Otherwise a refresh with the Tools tab open moved the wipe
                // target and the other disk pickers back to the first disk.
                var mbrDisk = SelectedMbrDisk;
                var fat32Volume = SelectedFat32Volume;
                var checkVolume = SelectedCheckVolume;
                var optVolume = SelectedOptVolume;
                var windowsInstall = SelectedWindowsInstall;
                var surfaceTestVolume = SelectedSurfaceTestVolume;
                var capacityCheckDisk = SelectedCapacityCheckDisk;
                var benchDrive = SelectedBenchDrive;
                var devDriveLetter = SelectedDevDriveLetter;
                var wipeVolume = SelectedWipeVolume;
                var wipeDrive = SelectedWipeDrive;

                MbrDisks.Clear();
                foreach (var d in mbrOnly)
                    MbrDisks.Add(d);
                LegacyBootReason = legacyBootDisk is { } bootDisk ? LegacyBiosBoot.Reason(bootDisk) : "";

                AllDisks.Clear();
                foreach (var d in disks)
                    AllDisks.Add(d);

                CapacityCheckDisks.Clear();
                foreach (var d in disks.Where(d => FilesystemCapabilityService.IsRemovableBus(d.BusType)))
                    CapacityCheckDisks.Add(d);
                var noDisks = LocExtension.Get("CapacityCheckNoDisks");
                if (CapacityCheckDisks.Count == 0)
                    CapacityCheckResults = noDisks;
                else if (CapacityCheckResults == noDisks)
                    CapacityCheckResults = "";

                WipeVolumes.Clear();
                foreach (var v in volumes.Where(v => v.DriveLetter.HasValue).OrderBy(v => v.DriveLetter))
                    WipeVolumes.Add(v);

                DriveLetters.Clear();
                foreach (var l in letters)
                    DriveLetters.Add(l);

                Fat32Volumes.Clear();
                foreach (var l in fat32Letters)
                    Fat32Volumes.Add(l);

                SelectedMbrDisk = PickDiskSelection(MbrDisks, mbrDisk, autoSelect: false);
                SelectedFat32Volume = PickDriveSelection(Fat32Volumes, fat32Volume, autoSelect: false);
                SelectedCheckVolume = PickDriveSelection(DriveLetters, checkVolume, autoSelect: true);
                SelectedOptVolume = PickDriveSelection(DriveLetters, optVolume, autoSelect: true);
                SelectedWindowsInstall = PickDriveSelection(DriveLetters, windowsInstall, autoSelect: false);
                SelectedSurfaceTestVolume = PickDriveSelection(DriveLetters, surfaceTestVolume, autoSelect: true);
                SelectedCapacityCheckDisk = PickDiskSelection(CapacityCheckDisks, capacityCheckDisk, autoSelect: true);
                SelectedBenchDrive = PickDriveSelection(DriveLetters, benchDrive, autoSelect: true);
                SelectedDevDriveLetter = PickDriveSelection(DriveLetters, devDriveLetter, autoSelect: false);
                SelectedWipeVolume = PickVolumeSelection(WipeVolumes, wipeVolume, autoSelect: true);
                SelectedWipeDrive = PickDiskSelection(AllDisks, wipeDrive, autoSelect: true);
                SelectedWipeTarget = SelectedWipeDrive;

                // The null a cleared list pushes can't become a char, so the drive letter properties kept their
                // value, but their boxes went blank with a conversion error. A letter that didn't change raises
                // nothing, so each one is announced again to put the letter back in its box.
                foreach (var name in new[]
                         {
                             nameof(SelectedFat32Volume), nameof(SelectedCheckVolume), nameof(SelectedOptVolume),
                             nameof(SelectedWindowsInstall), nameof(SelectedSurfaceTestVolume),
                             nameof(SelectedBenchDrive), nameof(SelectedDevDriveLetter)
                         })
                    OnPropertyChanged(name);
                OnPropertyChanged(nameof(IsNvmeSanitizeAvailable));
                OnPropertyChanged(nameof(NvmeSanitizeAvailabilityText));
            });

            _log.Log($"Tools refresh: {disks.Count} disk(s), {physicalDisks.Count} physical disk(s), {mbrOnly.Count} MBR, {letters.Count} volume(s).");
        }
        catch (Exception ex)
        {
            _log.Log($"Error refreshing drive lists: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── MBR → GPT ────────────────────────

    public static char PickDriveSelection(IEnumerable<char> availableLetters, char current, bool autoSelect)
    {
        var letters = availableLetters
            .Where(char.IsLetter)
            .Select(char.ToUpperInvariant)
            .Distinct()
            .OrderBy(c => c)
            .ToList();

        if (current != default)
        {
            var normalizedCurrent = char.ToUpperInvariant(current);
            if (letters.Contains(normalizedCurrent))
                return normalizedCurrent;
        }

        return autoSelect ? letters.FirstOrDefault() : default;
    }

    /// <summary>
    /// The refreshed entry for the chosen disk. It's kept only while its number still holds the same physical
    /// disk (size, unique ID, serial and path), so a disk swapped in under the same number after a re-plug
    /// can't step into a picker that a wipe, clone or restore reads.
    /// </summary>
    public static DiskInfo? PickDiskSelection(IEnumerable<DiskInfo> disks, DiskInfo? current, bool autoSelect)
    {
        var list = disks.OrderBy(d => d.Number).ToList();
        if (current is not null)
        {
            var identity = current.ToIdentitySnapshot();
            var match = list.FirstOrDefault(d => d.Number == current.Number && identity.Matches(d, out _));
            if (match is not null)
                return match;
        }

        return autoSelect ? list.FirstOrDefault() : null;
    }

    public static VolumeInfo? PickVolumeSelection(IEnumerable<VolumeInfo> volumes, VolumeInfo? current, bool autoSelect)
    {
        var list = volumes
            .Where(v => v.DriveLetter.HasValue)
            .OrderBy(v => v.DriveLetter)
            .ToList();

        if (current?.DriveLetter is char currentLetter)
        {
            var normalizedCurrent = char.ToUpperInvariant(currentLetter);
            var match = list.FirstOrDefault(v =>
                v.DriveLetter.HasValue &&
                char.ToUpperInvariant(v.DriveLetter.Value) == normalizedCurrent);
            if (match is not null)
                return match;
        }

        return autoSelect ? list.FirstOrDefault() : null;
    }

    private async Task ValidateMbrToGptAsync()
    {
        if (SelectedMbrDisk is null) return;

        var diskNumber = SelectedMbrDisk.Number;
        IsBusy = true;
        try
        {
            var partitions = await _wmiService.GetPartitionsAsync(diskNumber);
            var validation = await Mbr2GptService.ValidateAsync(_processRunner, diskNumber, partitions, _log);
            if (validation.Passed)
            {
                _log.Log($"Validation result:\n{validation.Output}");
                _dialog.ShowInfo(validation.Output, LocExtension.Get("Mbr2GptValidationTitle"));
                return;
            }

            var message = Mbr2GptPrecheck.Describe(diskNumber, validation);
            var clearActive = validation.Findings.SelectMany(f => f.ClearActivePartitions).Distinct().ToList();
            if (clearActive.Count > 0 && QueueClearActive is { } queue)
            {
                // Queuing changes nothing on the disk until Apply All, so it needs no question first.
                foreach (var partition in clearActive)
                    queue(diskNumber, partition);
                message += "\n\n" + LocExtension.Format("Mbr2GptClearActiveQueued", string.Join(", ", clearActive));
            }
            _dialog.ShowWarning(message, LocExtension.Get("Mbr2GptValidationTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"MBR2GPT validation failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("Mbr2GptValidationFailed", ex.Message),
                LocExtension.Get("Mbr2GptErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ConvertMbrToGptAsync()
    {
        if (SelectedMbrDisk is null) return;

        var diskNumber = SelectedMbrDisk.Number;
        var protectedTargets = await GetBitLockerProtectedTargetsAsync(diskNumber);
        if (Mbr2GptService.GetBitLockerBlock(diskNumber, protectedTargets) is { } block)
        {
            _log.Log($"MBR to GPT conversion of Disk {diskNumber} blocked by BitLocker state: {string.Join("; ", protectedTargets)}");
            _dialog.ShowError(block, LocExtension.Get("BitLockerActiveTitle"));
            return;
        }

        if (!_dialog.ConfirmWarning(
            LocExtension.Format("Mbr2GptConfirmBody", diskNumber, SelectedMbrDisk.FriendlyName),
            LocExtension.Get("Mbr2GptConfirmTitle"))) return;

        IsBusy = true;
        try
        {
            var partitions = await _wmiService.GetPartitionsAsync(diskNumber);
            var result = await Mbr2GptService.ConvertAsync(
                _processRunner, diskNumber, protectedTargets, _log, partitions: partitions);
            _log.Log($"Conversion result:\n{result.Output}");

            var body = LocExtension.Get("Mbr2GptCompleteBody") + "\n\n" + LocExtension.Get("Mbr2GptFirmwareStep");
            if (result.SuspendedBitLockerVolumes.Count > 0)
            {
                body += "\n\n" + LocExtension.Format(
                    "Mbr2GptBitLockerNextStep",
                    string.Join(", ", result.SuspendedBitLockerVolumes.Select(letter => $"{letter}:")));
            }

            if (result.BootEntriesNotRestored)
            {
                _dialog.ShowWarning(
                    body + "\n\n" + LocExtension.Get("Mbr2GptBootEntriesNotRestored"),
                    LocExtension.Get("ConversionCompleteTitle"));
            }
            else
            {
                _dialog.ShowInfo(body, LocExtension.Get("ConversionCompleteTitle"));
            }

            await RefreshDriveListsAsync();
        }
        catch (Exception ex)
        {
            _log.Log($"MBR to GPT conversion failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("Mbr2GptConversionFailed", ex.Message),
                LocExtension.Get("Mbr2GptErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// The second half of a BitLocker-suspended MBR to GPT conversion, run after the firmware switch:
    /// re-creates the TPM protector on the volume Windows runs from and turns protection back on.
    /// </summary>
    private async Task RenewBitLockerProtectorAsync()
    {
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrEmpty(systemRoot)) return;

        IsBusy = true;
        try
        {
            var result = await BitLockerProtectorService.RenewTpmProtectorAsync(_processRunner, systemRoot[0], _log);
            _log.Log($"BitLocker protector renewal: {result.Outcome}");
            _dialog.ShowInfo(result.Message, LocExtension.Get("BitLockerRenewTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"BitLocker protector renewal failed: {ex.Message}");
            _dialog.ShowError(ex.Message, LocExtension.Get("BitLockerRenewTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── FAT32 → NTFS ────────────────────────

    private async Task ConvertFat32Async()
    {
        if (SelectedFat32Volume == default) return;

        if (!_dialog.ConfirmWarning(
            LocExtension.Format("Fat32ConfirmBody", SelectedFat32Volume),
            LocExtension.Get("Fat32ConfirmTitle"))) return;

        IsBusy = true;
        try
        {
            _log.Log($"Converting {SelectedFat32Volume}: from FAT32 to NTFS...");
            var result = await _processRunner.RunExeAsync("convert.exe", $"{SelectedFat32Volume}: /FS:NTFS /NoSecurity /X", _log);
            _log.Log($"Convert result:\n{result.Trim()}");

            _dialog.ShowInfo(
                LocExtension.Format("Fat32CompleteBody", SelectedFat32Volume),
                LocExtension.Get("ConversionCompleteTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"FAT32 conversion failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("Mbr2GptConversionFailed", ex.Message),
                LocExtension.Get("ConvertErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── File System Check ────────────────────────

    private async Task RunFsCheckAsync()
    {
        if (SelectedCheckDrive == default) return;

        if (!GuardFilesystemCapability(
                FilesystemOperation.Check,
                GetVolumeFileSystemType(SelectedCheckDrive),
                $"Check {SelectedCheckDrive}:"))
            return;

        var ct = BeginOperation(LocExtension.Format("StatusChecking", SelectedCheckDrive, CheckMode));
        try
        {
            string mode = CheckMode switch
            {
                "SpotFix" => "-SpotFix",
                "OfflineScanAndFix" => "-OfflineScanAndFix",
                _ => "-Scan"
            };

            _log.Log($"Running Repair-Volume on {SelectedCheckDrive}: ({CheckMode})...");
            var cmd = $"Repair-Volume -DriveLetter '{SelectedCheckDrive}' {mode}";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log, ct);
            _log.Log($"Check result: {result.Trim()}");

            _dialog.ShowInfo(
                LocExtension.Format("CheckCompleteBody", CheckMode, SelectedCheckDrive, result.Trim()),
                LocExtension.Get("CheckCompleteTitle"));
        }
        catch (OperationCanceledException)
        {
            _log.Log("File system check cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"File system check failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("CheckFailed", ex.Message),
                LocExtension.Get("CheckErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    // ──────────────────────── Optimize ────────────────────────

    private async Task RunOptimizeAsync()
    {
        if (SelectedOptDrive == default) return;

        var ct = BeginOperation(LocExtension.Format("StatusOptimizing", SelectedOptDrive, OptimizeMode));
        try
        {
            string mode = OptimizeMode switch
            {
                "Defrag" => "-Defrag",
                "Retrim" => "-Retrim",
                "SlabConsolidate" => "-SlabConsolidate",
                _ => "-Analyze"
            };

            _log.Log($"Running Optimize-Volume on {SelectedOptDrive}: ({OptimizeMode})...");
            var cmd = $"Optimize-Volume -DriveLetter '{SelectedOptDrive}' {mode} -Verbose";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log, ct);
            _log.Log($"Optimize result: {result.Trim()}");

            _dialog.ShowInfo(
                LocExtension.Format("OptimizeCompleteBody", OptimizeMode, SelectedOptDrive, result.Trim()),
                LocExtension.Get("OptimizeCompleteTitle"));
        }
        catch (OperationCanceledException)
        {
            _log.Log("Optimization cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"Optimization failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("OptimizeFailed", ex.Message),
                LocExtension.Get("OptimizeErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    // ──────────────────────── Disk Wipe ────────────────────────

    private async Task RunFreeSpaceWipeAsync()
    {
        if (SelectedWipeVolume?.DriveLetter is not char letter) return;

        var encryptionStatus = SelectedWipeVolume.EncryptionStatus;
        if (BitLockerPreflight.RequiresUnlockForRead(encryptionStatus))
        {
            _dialog.ShowError(
                BitLockerPreflight.BuildUnlockRequiredMessage(
                    LocExtension.Format("OpWipeFreeSpace", letter), $"{letter}:", encryptionStatus),
                LocExtension.Get("BitLockerVolumeLockedTitle"));
            return;
        }

        if (!ConfirmBitLockerDestructiveVolume(LocExtension.Format("OpWipeFreeSpace", letter), letter, encryptionStatus))
            return;

        var freeSpacePrompt = WipeWorkflowService.BuildFreeSpacePrompt(letter, encryptionStatus);
        if (!_dialog.Confirm(freeSpacePrompt.Message, freeSpacePrompt.Title)) return;

        var ct = BeginOperation(LocExtension.Format("StatusWipingFreeSpace", letter));
        try
        {
            _log.Log($"Wiping free space on {letter}: with cipher /w...");
            using var volumeLock = VolumeLockService.RequireLock(letter, _log);
            await _processRunner.RunExeAsync("cipher", $"/w:{letter}:\\", _log, ct: ct);

            _log.Log($"Free-space wipe complete on {letter}:.");
            _dialog.ShowInfo(
                LocExtension.Format("FreeSpaceWipeCompleteBody", letter),
                LocExtension.Get("WipeCompleteTitle"));

            await RefreshDriveListsAsync();
        }
        catch (OperationCanceledException)
        {
            _log.Log($"Free-space wipe on {letter}: cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"Free-space wipe failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("FreeSpaceWipeFailed", ex.Message),
                LocExtension.Get("WipeErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    internal async Task RunNvmeSanitizeAsync()
    {
        if (SelectedWipeDrive is null) return;
        var diskIdentity = SelectedWipeDrive.ToIdentitySnapshot();

        if (!SecureEraseService.CanSanitizeDisk(SelectedWipeDrive, _physicalDisks, out var availability))
        {
            _dialog.ShowError(availability, LocExtension.Get("NvmeSanitizeUnavailableTitle"));
            return;
        }

        var method = UseCryptoErase
            ? SecureEraseService.SanitizeMethod.CryptoErase
            : SecureEraseService.SanitizeMethod.BlockErase;

        var disk = SelectedWipeDrive;
        try
        {
            await SecureEraseService.ValidateTargetAsync(disk, _wmiService, SecureEraseService.IsRunningInWinPE());
        }
        catch (InvalidOperationException ex)
        {
            _log.Log($"NVMe sanitize refused: {ex.Message}");
            _dialog.ShowError(ex.Message, LocExtension.Get("SanitizeErrorTitle"));
            return;
        }

        var protectedTargets = await GetBitLockerProtectedTargetsAsync(SelectedWipeDrive.Number);
        if (protectedTargets.Count > 0 &&
            !_dialog.ConfirmDanger(
                BitLockerPreflight.BuildDestructiveConfirmation(
                    LocExtension.Format("OpNvmeSanitizeDisk", SelectedWipeDrive.Number),
                    protectedTargets),
                LocExtension.Get("BitLockerSanitizeTitle")))
        {
            return;
        }

        if (!DestructiveWorkflowGuard.ConfirmPrompts(
                WipeWorkflowService.BuildNvmeSanitizePrompts(diskIdentity, method), _dialog))
            return;

        if (!await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
                diskIdentity, LocExtension.Get("NvmeSanitizeTargetChangedTitle"), _wmiService, _log, _dialog))
            return;

        var ct = BeginOperation(LocExtension.Format("StatusNvmeSanitize", method, SelectedWipeDrive.Number));
        var sanitizeStarted = false;
        var startedAt = DateTimeOffset.Now;
        try
        {
            int diskNum = SelectedWipeDrive.Number;
            StatusText = LocExtension.Get("StatusSavingTargetSnapshot");
            await _backup.SaveSnapshotForDestructiveOperationAsync(diskNum, "NVMe sanitize", ct);

            _log.Log($"Starting NVMe sanitize ({method}) on Disk {diskNum}...");

            var progress = new Progress<double>(percent =>
                SetProgressStatus(LocExtension.Format("StatusSanitizeProgress", Math.Floor(percent), diskNum), percent));
            sanitizeStarted = true;
            startedAt = DateTimeOffset.Now;
            var result = await SecureEraseService.SanitizeAsync(disk, method, _wmiService, _log, progress, ct);

            var summary = result.Summary(diskNum) + SaveEraseReport(diskNum,
                physical => EraseReport.FromSanitize(disk, physical, method, result, null, startedAt, DateTimeOffset.Now));
            _log.Log(summary);
            if (result.Completed)
                _dialog.ShowInfo(summary, LocExtension.Get("SanitizeCompleteTitle"));
            else
                _dialog.ShowError(summary, LocExtension.Get("SanitizeNotConfirmedTitle"));
            await RefreshDriveListsAsync();
        }
        catch (OperationCanceledException)
        {
            _log.Log("NVMe sanitize cancelled.");
        }
        catch (SimulationModeException ex)
        {
            // Shown on its own: under the failure heading it would read as if the drive had refused.
            _log.Log($"NVMe sanitize refused: {ex.Message}");
            _dialog.ShowError(ex.Message, LocExtension.Get("SanitizeErrorTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"NVMe sanitize failed: {ex.Message}");
            var report = sanitizeStarted
                ? SaveEraseReport(disk.Number,
                    physical => EraseReport.FromSanitize(disk, physical, method, null, ex, startedAt, DateTimeOffset.Now))
                : "";
            _dialog.ShowError(
                LocExtension.Format("NvmeSanitizeFailedBody", ex.Message) + report,
                LocExtension.Get("SanitizeErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    /// <summary>
    /// Saves the erase record (JSON plus a printable page) to Documents\PartitionPilot\Erase reports and
    /// returns the line that tells the user where it is, or why it couldn't be saved.
    /// </summary>
    private string SaveEraseReport(int diskNumber, Func<PhysicalDiskInfo?, EraseReport> build)
    {
        var deviceId = diskNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var (_, htmlPath) = EraseReportWriter.Save(build(_physicalDisks.FirstOrDefault(p => p.DeviceId == deviceId)));
            _log.Log($"Erase report saved: {htmlPath}");
            return "\n\n" + LocExtension.Format("EraseReportSaved", htmlPath);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _log.Log($"Erase report not saved: {ex.Message}");
            return "\n\n" + LocExtension.Format("EraseReportNotSaved", ex.Message);
        }
    }

    private async Task RunWipeAsync()
    {
        if (WipeIsFreeSpace)
        {
            await RunFreeSpaceWipeAsync();
            return;
        }

        if (WipeIsNvmeSanitize)
        {
            await RunNvmeSanitizeAsync();
            return;
        }

        if (WipeIsQuickClear)
        {
            await RunQuickClearAsync();
            return;
        }

        if (SelectedWipeDrive is null) return;
        var disk = SelectedWipeDrive;
        var diskIdentity = disk.ToIdentitySnapshot();
        var passes = WipePassCount;

        if (await RefuseWindowsDiskAsync(disk))
            return;

        var protectedTargets = await GetBitLockerProtectedTargetsAsync(disk.Number);
        if (protectedTargets.Count > 0 &&
            !_dialog.ConfirmDanger(
                BitLockerPreflight.BuildDestructiveConfirmation(
                    passes == 1
                        ? LocExtension.Format("OpWipeDisk", disk.Number)
                        : LocExtension.Format("OpMultiPassWipeDisk", passes, disk.Number),
                    protectedTargets),
                LocExtension.Get("BitLockerWipeTitle")))
        {
            return;
        }

        var prompts = passes == 1
            ? WipeWorkflowService.BuildFullDiskPrompts(diskIdentity, LocExtension.Get("Xaml_OnePassZeros"), disk.Size)
            : WipeWorkflowService.BuildMultiPassPrompts(diskIdentity, passes, disk.Size);
        if (!DestructiveWorkflowGuard.ConfirmPrompts(prompts, _dialog))
            return;

        if (!await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
                diskIdentity, LocExtension.Get("WipeTargetChangedTitle"), _wmiService, _log, _dialog))
            return;

        var ct = BeginOperation(LocExtension.Format("StatusWipingDisk", disk.Number));
        var started = false;
        var startedAt = DateTimeOffset.Now;
        string FailedReport(Exception error) => SaveEraseReport(disk.Number,
            physical => EraseReport.FromWipe(disk, physical, passes, null, error, startedAt, DateTimeOffset.Now));
        try
        {
            int diskNum = disk.Number;
            StatusText = LocExtension.Get("StatusSavingTargetSnapshot");
            await _backup.SaveSnapshotForDestructiveOperationAsync(
                diskNum, passes == 1 ? "disk wipe" : $"{passes}-pass wipe", ct);

            _log.Log($"Wiping Disk {diskNum}: every sector is overwritten {passes} time(s), then the disk is read back.");

            StatusText = LocExtension.Format("StatusClearingDisk", diskNum);
            started = true;
            startedAt = DateTimeOffset.Now;
            var result = await DiskWipeService.WipeDiskAsync(
                disk, passes, _wmiService, _processRunner, _log, WipeProgress(diskNum), ct);

            var summary = result.Summary(diskNum) + SaveEraseReport(diskNum,
                physical => EraseReport.FromWipe(disk, physical, passes, result, null, startedAt, DateTimeOffset.Now));
            if (result.Wiped)
            {
                _log.Log($"Disk {diskNum} wipe complete and read back as zeros.");
                _dialog.ShowInfo(summary, LocExtension.Get("WipeCompleteTitle"));
            }
            else
            {
                _log.Log($"Disk {diskNum} wipe was not confirmed by the read-back.");
                _dialog.ShowError(summary, LocExtension.Get("WipeNotConfirmedTitle"));
            }

            await RefreshDriveListsAsync();
        }
        catch (OperationCanceledException)
        {
            _log.Log("Disk wipe cancelled.");
            if (started)
            {
                var body = LocExtension.Format("WipeCancelledBody", disk.Number);
                _dialog.ShowError(
                    body + FailedReport(new OperationCanceledException(body)),
                    LocExtension.Get("WipeNotConfirmedTitle"));
                await RefreshDriveListsAsync();
            }
        }
        catch (Exception ex)
        {
            _log.Log($"Wipe failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("WipeFailed", ex.Message) + (started ? FailedReport(ex) : ""),
                LocExtension.Get("WipeErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    /// <summary>
    /// Removes the partitions and nothing else. It's quick, and the result says plainly that the files
    /// are still on the disk.
    /// </summary>
    internal async Task RunQuickClearAsync()
    {
        if (SelectedWipeDrive is null) return;
        var disk = SelectedWipeDrive;
        var diskIdentity = disk.ToIdentitySnapshot();

        if (await RefuseWindowsDiskAsync(disk))
            return;

        var protectedTargets = await GetBitLockerProtectedTargetsAsync(disk.Number);
        if (protectedTargets.Count > 0 &&
            !_dialog.ConfirmDanger(
                BitLockerPreflight.BuildDestructiveConfirmation(
                    LocExtension.Format("OpQuickClearDisk", disk.Number),
                    protectedTargets),
                LocExtension.Get("BitLockerWipeTitle")))
        {
            return;
        }

        if (!DestructiveWorkflowGuard.ConfirmPrompts(
                WipeWorkflowService.BuildQuickClearPrompts(diskIdentity, disk.Size), _dialog))
            return;

        if (!await DestructiveWorkflowGuard.VerifyDiskIdentityBeforeExecuteAsync(
                diskIdentity, LocExtension.Get("WipeTargetChangedTitle"), _wmiService, _log, _dialog))
            return;

        var ct = BeginOperation(LocExtension.Format("StatusClearingDisk", disk.Number));
        try
        {
            int diskNum = disk.Number;
            StatusText = LocExtension.Get("StatusSavingTargetSnapshot");
            await _backup.SaveSnapshotForDestructiveOperationAsync(diskNum, "partition table clear", ct);

            StatusText = LocExtension.Format("StatusClearingDisk", diskNum);
            await DiskWipeService.ClearPartitionTableAsync(disk, _wmiService, _processRunner, _log, ct);

            _dialog.ShowInfo(
                CoreStrings.Format("QuickClearSummary", diskNum),
                LocExtension.Get("QuickClearCompleteTitle"));
            await RefreshDriveListsAsync();
        }
        catch (OperationCanceledException)
        {
            _log.Log("Partition table clear cancelled.");
        }
        catch (Exception ex)
        {
            _log.Log($"Partition table clear failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("WipeFailed", ex.Message),
                LocExtension.Get("WipeErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    private async Task<bool> RefuseWindowsDiskAsync(DiskInfo disk)
    {
        try
        {
            await DiskWipeService.ValidateTargetAsync(disk, _wmiService);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            _log.Log($"Wipe refused: {ex.Message}");
            _dialog.ShowError(ex.Message, LocExtension.Get("WipeErrorTitle"));
            return true;
        }
    }

    private IProgress<DiskWipeProgress> WipeProgress(int diskNumber) =>
        new Progress<DiskWipeProgress>(p =>
        {
            if (!IsBusy)
                return;

            var percent = p.PercentComplete.ToString("F1", System.Globalization.CultureInfo.CurrentCulture);
            SetProgressStatus(p.Phase == DiskWipePhase.Writing
                ? LocExtension.Format("StatusWipeWriting", diskNumber, p.Pass, p.Passes,
                    SizeUtil.Format(p.BytesDone), SizeUtil.Format(p.TotalBytes), percent)
                : LocExtension.Format("StatusWipeReadingBack", diskNumber,
                    SizeUtil.Format(p.BytesDone), SizeUtil.Format(p.TotalBytes), percent), p.PercentComplete);
        });

    private bool ConfirmBitLockerDestructiveVolume(string operation, char letter)
    {
        return ConfirmBitLockerDestructiveVolume(operation, letter, GetVolumeEncryptionStatus(letter));
    }

    private bool ConfirmBitLockerDestructiveVolume(string operation, char letter, string? encryptionStatus)
    {
        if (!BitLockerPreflight.IsProtected(encryptionStatus))
            return true;

        return _dialog.ConfirmDanger(
            BitLockerPreflight.BuildDestructiveConfirmation(
                operation,
                new[] { $"{char.ToUpperInvariant(letter)}: {BitLockerPreflight.Describe(encryptionStatus)}" }),
            LocExtension.Get("BitLockerDataLossTitle"));
    }

    private string? GetVolumeEncryptionStatus(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        return WipeVolumes.FirstOrDefault(v =>
            v.DriveLetter.HasValue &&
            char.ToUpperInvariant(v.DriveLetter.Value) == letter)?.EncryptionStatus;
    }

    private string? GetVolumeFileSystemType(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        return WipeVolumes.FirstOrDefault(v =>
            v.DriveLetter.HasValue &&
            char.ToUpperInvariant(v.DriveLetter.Value) == letter)?.FileSystemType;
    }

    private bool GuardFilesystemCapability(FilesystemOperation operation, string? fileSystem, string target)
    {
        var result = FilesystemCapabilityService.Evaluate(fileSystem, operation);
        if (result.IsAllowed)
            return true;

        _log.Log($"{target} blocked by filesystem policy: {result.Reason}");
        _dialog.ShowError(result.Reason, LocExtension.Get("FilesystemUnsupportedTitle"));
        return false;
    }

    private Task<List<string>> GetBitLockerProtectedTargetsAsync(int diskNumber) =>
        _wmiService.GetBitLockerProtectedTargetsAsync(diskNumber);

    /// <summary>The bus type of the disk that holds a lettered volume, or null when no disk lists it.</summary>
    private async Task<string?> GetBusTypeOfVolumeAsync(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        foreach (var disk in await _wmiService.GetDisksAsync())
        {
            var partitions = await _wmiService.GetPartitionsAsync(disk.Number);
            if (partitions.Any(p => p.DriveLetter.HasValue && char.ToUpperInvariant(p.DriveLetter.Value) == letter))
                return disk.BusType;
        }

        return null;
    }

    // ──────────────────────── Boot Repair ────────────────────────

    private async Task RunBootRepairAsync()
    {
        if (SelectedBootDrive == default) return;

        var bitLockerStatus = await _wmiService.GetBitLockerStatusAsync();
        var encryptionStatus = bitLockerStatus.GetValueOrDefault(char.ToUpperInvariant(SelectedBootDrive));
        if (BootRepairService.GetBitLockerBlock(SelectedBootDrive, encryptionStatus) is { } block)
        {
            _log.Log($"Boot repair for {SelectedBootDrive}: blocked by BitLocker state: {BitLockerPreflight.Describe(encryptionStatus)}");
            _dialog.ShowError(block, LocExtension.Get("BitLockerActiveTitle"));
            return;
        }

        IsBusy = true;
        try
        {
            await using var cleanup = new OperationCleanupScope(_log);
            var result = await BootRepairService.RunAsync(_processRunner, SelectedBootDrive, encryptionStatus, cleanup, _log);

            _dialog.ShowInfo(
                LocExtension.Format("BootRepairCompleteBody", result.Output),
                LocExtension.Get("BootRepairCompleteTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"Boot repair failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("BootRepairFailed", ex.Message),
                LocExtension.Get("BootRepairErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── Surface Test ────────────────────────

    private async Task RunSurfaceTestAsync()
    {
        if (SelectedSurfaceTestVolume == default) return;

        // The scan reads raw sectors, so it works the same on any file system, or none.
        var letter = SelectedSurfaceTestVolume;
        var ct = BeginOperation(LocExtension.Format("StatusSurfaceTest", letter));
        SurfaceTestResults = LocExtension.Get("SurfaceTestRunning");
        try
        {
            var progress = new Progress<SurfaceScanProgress>(p =>
                SetProgressStatus(LocExtension.Format("StatusSurfaceScanProgress", letter, Math.Floor(p.PercentComplete)),
                    p.PercentComplete));
            var report = await SurfaceScanService.ScanVolumeAsync(letter, _log, progress, ct);

            var saved = LocExtension.Format("SurfaceTestReportSaved", SurfaceScanService.SaveReport(report));
            SurfaceTestResults = report.FormatReport() + "\n\n" + saved;
            var body = LocExtension.Format("SurfaceTestCompleteBody", letter, report.Summary() + "\n\n" + saved);
            if (report.Clean)
                _dialog.ShowInfo(body, LocExtension.Get("SurfaceTestCompleteTitle"));
            else
                _dialog.ShowWarning(body, LocExtension.Get("SurfaceTestCompleteTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"Surface test failed: {ex.Message}");
            SurfaceTestResults = LocExtension.Format("CloneFailedShort", ex.Message);
            _dialog.ShowError(
                LocExtension.Format("SurfaceTestFailed", ex.Message),
                LocExtension.Get("SurfaceTestErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    // ──────────────────────── Capacity Check ────────────────────────

    private async Task RunCapacityCheckAsync()
    {
        if (SelectedCapacityCheckDisk is not { } disk) return;

        if (CapacityCheckService.GetRefusal(disk, await _wmiService.GetPartitionsAsync(disk.Number)) is { } refusal)
        {
            _dialog.ShowError(refusal, LocExtension.Get("CapacityCheckErrorTitle"));
            return;
        }

        // The markers sit on the disk for a few seconds, and an unplug in that window damages files, so
        // this one write gets a warning first.
        if (!_dialog.ConfirmDanger(
                LocExtension.Format("CapacityCheckConfirm", disk.Number, disk.FriendlyName),
                LocExtension.Get("CapacityCheckConfirmTitle")))
            return;

        var ct = BeginOperation(LocExtension.Format("StatusCapacityCheck", disk.Number));
        CapacityCheckResults = LocExtension.Get("CapacityCheckRunning");
        try
        {
            var progress = new Progress<CapacityCheckProgress>(p =>
                SetProgressStatus(LocExtension.Format("StatusCapacityCheckProgress", disk.Number, p.Pass,
                    Math.Floor(p.PercentComplete)), p.PercentComplete));
            var result = await CapacityCheckService.CheckDiskAsync(disk, _wmiService, _backup, _log, progress, ct);

            var summary = result.Summary(disk.Number);
            CapacityCheckResults = summary;
            if (result.Genuine)
                _dialog.ShowInfo(summary, LocExtension.Get("CapacityCheckCompleteTitle"));
            else
                _dialog.ShowWarning(summary, LocExtension.Get("CapacityCheckFakeTitle"));
        }
        catch (OperationCanceledException)
        {
            _log.Log("Capacity check cancelled.");
            CapacityCheckResults = LocExtension.Get("CapacityCheckCancelled");
        }
        catch (Exception ex)
        {
            _log.Log($"Capacity check failed: {ex.Message}");
            CapacityCheckResults = LocExtension.Format("CloneFailedShort", ex.Message);
            _dialog.ShowError(
                LocExtension.Format("CapacityCheckFailed", ex.Message),
                LocExtension.Get("CapacityCheckErrorTitle"));
        }
        finally
        {
            EndOperation();
        }
    }

    // ──────────────────────── Benchmark ────────────────────────

    internal async Task RunBenchmarkAsync(char driveLetter)
    {
        if (driveLetter == default) return;

        var ct = BeginOperation(LocExtension.Format("StatusBenchmarking", driveLetter));
        BenchmarkResults = LocExtension.Get("BenchmarkRunning");
        try
        {
            _log.Log($"Starting disk benchmark on {driveLetter}:...");

            IProgress<string> progress = new Progress<string>(msg =>
            {
                Application.Current.Dispatcher.Invoke(() =>
                {
                    BenchmarkResults = msg;
                    StatusText = msg.Split('\n')[0];
                });
            });

            BenchmarkResult result;

            try
            {
                await DiskSpdService.EnsureAvailableAsync(_log, ct);
                result = await DiskSpdService.RunProfilesAsync(driveLetter, _log, progress, ct);
                _log.Log("DiskSpd benchmark complete.");
            }
            // A simulated session's refusal is the answer, not a reason to try the built-in benchmark,
            // which writes a test file to the real drive with that letter.
            catch (Exception dsEx) when (dsEx is not OperationCanceledException and not SimulationModeException)
            {
                _log.Log($"DiskSpd unavailable ({dsEx.Message}), falling back to built-in benchmark.");
                progress.Report(LocExtension.Get("BenchDiskSpdUnavailable"));
                result = await Task.Run(() => RunBenchmarkCore(driveLetter, progress, ct), ct);
            }

            var driveModel = "";
            long driveCapacity = 0;
            PhysicalDiskInfo? physDisk = null;
            try
            {
                var allDisks = await _wmiService.GetDisksAsync();
                var parts = await _wmiService.GetPartitionsAsync(
                    allDisks.FirstOrDefault()?.Number ?? 0);
                foreach (var disk in allDisks)
                {
                    var diskParts = await _wmiService.GetPartitionsAsync(disk.Number);
                    if (diskParts.Any(p => p.DriveLetter.HasValue &&
                        char.ToUpperInvariant(p.DriveLetter.Value) == char.ToUpperInvariant(driveLetter)))
                    {
                        physDisk = _physicalDisks.FirstOrDefault(pd =>
                            pd.DeviceId == disk.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        break;
                    }
                }
            }
            catch { }
            physDisk ??= _physicalDisks.FirstOrDefault();
            if (physDisk is not null)
            {
                driveModel = physDisk.FriendlyName;
                driveCapacity = physDisk.Size;
            }

            result.DriveLetter = driveLetter;
            result.DriveModel = driveModel;
            result.DriveCapacityBytes = driveCapacity;
            result.Timestamp = DateTimeOffset.Now;
            _lastBenchmarkResult = result;
            OnPropertyChanged(nameof(HasBenchmarkResult));
            CommandManager.InvalidateRequerySuggested();

            _log.Log($"Benchmark complete for {driveLetter}:.");
        }
        catch (OperationCanceledException)
        {
            _log.Log("Benchmark cancelled.");
            BenchmarkResults = LocExtension.Get("BenchmarkCancelled");
        }
        catch (Exception ex)
        {
            _log.Log($"Benchmark failed: {ex.Message}");
            BenchmarkResults = LocExtension.Format("BenchmarkFailed", ex.Message);
        }
        finally
        {
            EndOperation();
        }
    }

    internal BenchmarkResult RunBenchmarkCore(char driveLetter, IProgress<string> progress, CancellationToken ct)
    {
        SimulationGuard.ThrowIfActive();
        const int fileSizeMB = 256;
        const int blockSize = 1024 * 1024; // 1 MB
        const int totalBlocks = fileSizeMB;
        const int random4KOps = 500;
        const int random4KBlockSize = 4096;

        string tempPath = Path.Combine($"{driveLetter}:\\", $"pp_bench_{Guid.NewGuid():N}.tmp");
        var cleanup = new OperationCleanupScope(_log);
        cleanup.RegisterFileDelete(tempPath);

        var sw = new Stopwatch();
        var results = new System.Text.StringBuilder();
        var rng = new Random();

        try
        {
            byte[] buffer = new byte[blockSize];
            rng.NextBytes(buffer);

            // ---- Sequential Write ----
            progress.Report(LocExtension.Get("BenchSeqWriteRunning"));
            sw.Restart();
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, blockSize, FileOptions.WriteThrough))
            {
                for (int i = 0; i < totalBlocks; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    fs.Write(buffer, 0, blockSize);
                }
            }
            sw.Stop();
            double seqWriteMBs = fileSizeMB / sw.Elapsed.TotalSeconds;
            results.AppendLine(LocExtension.Format("BenchSeqWriteResult",
                seqWriteMBs.ToString("F1", CultureInfo.CurrentCulture),
                sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.CurrentCulture)));
            progress.Report(results.ToString());

            // ---- Sequential Read ----
            progress.Report(results + "\n" + LocExtension.Get("BenchSeqReadRunning"));
            sw.Restart();
            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.None, blockSize, FileOptions.SequentialScan))
            {
                while (fs.Read(buffer, 0, blockSize) > 0)
                    ct.ThrowIfCancellationRequested();
            }
            sw.Stop();
            double seqReadMBs = fileSizeMB / sw.Elapsed.TotalSeconds;
            results.AppendLine(LocExtension.Format("BenchSeqReadResult",
                seqReadMBs.ToString("F1", CultureInfo.CurrentCulture),
                sw.Elapsed.TotalSeconds.ToString("F2", CultureInfo.CurrentCulture)));
            progress.Report(results.ToString());

            // ---- Random 4K Write ----
            byte[] smallBuf = new byte[random4KBlockSize];
            rng.NextBytes(smallBuf);
            long fileSizeBytes = (long)fileSizeMB * 1024 * 1024;
            long maxOffset = fileSizeBytes - random4KBlockSize;

            progress.Report(results + "\n" + LocExtension.Get("BenchRandomWriteRunning"));
            sw.Restart();
            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.None, random4KBlockSize, FileOptions.WriteThrough))
            {
                for (int i = 0; i < random4KOps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    long offset = (long)(rng.NextDouble() * maxOffset);
                    offset = offset - (offset % random4KBlockSize);
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.Write(smallBuf, 0, random4KBlockSize);
                }
            }
            sw.Stop();
            double rand4KWriteIOPS = random4KOps / sw.Elapsed.TotalSeconds;
            double rand4KWriteMBs = (random4KOps * random4KBlockSize / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;
            results.AppendLine(LocExtension.Format("BenchRandomWriteResult",
                rand4KWriteIOPS.ToString("F0", CultureInfo.CurrentCulture),
                rand4KWriteMBs.ToString("F1", CultureInfo.CurrentCulture)));
            progress.Report(results.ToString());

            // ---- Random 4K Read ----
            progress.Report(results + "\n" + LocExtension.Get("BenchRandomReadRunning"));
            sw.Restart();
            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.None, random4KBlockSize, FileOptions.RandomAccess))
            {
                for (int i = 0; i < random4KOps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    long offset = (long)(rng.NextDouble() * maxOffset);
                    offset = offset - (offset % random4KBlockSize);
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.ReadExactly(smallBuf, 0, random4KBlockSize);
                }
            }
            sw.Stop();
            double rand4KReadIOPS = random4KOps / sw.Elapsed.TotalSeconds;
            double rand4KReadMBs = (random4KOps * random4KBlockSize / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds;
            results.AppendLine(LocExtension.Format("BenchRandomReadResult",
                rand4KReadIOPS.ToString("F0", CultureInfo.CurrentCulture),
                rand4KReadMBs.ToString("F1", CultureInfo.CurrentCulture)));

            results.AppendLine();
            results.AppendLine(LocExtension.Get("BenchmarkComplete"));
            progress.Report(results.ToString());

            _log.Log($"Benchmark {driveLetter}: SeqW={seqWriteMBs:F0} MB/s, SeqR={seqReadMBs:F0} MB/s, " +
                     $"Rnd4KW={rand4KWriteIOPS:F0} IOPS, Rnd4KR={rand4KReadIOPS:F0} IOPS");

            return new BenchmarkResult
            {
                SeqWriteMBps = seqWriteMBs,
                SeqReadMBps = seqReadMBs,
                Rnd4kWriteIOPS = rand4KWriteIOPS,
                Rnd4kReadIOPS = rand4KReadIOPS,
                Rnd4kWriteMBps = rand4KWriteMBs,
                Rnd4kReadMBps = rand4KReadMBs
            };
        }
        finally
        {
            cleanup.Dispose();
        }
    }

    private void ExportBenchmarkResult()
    {
        if (_lastBenchmarkResult is null) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocExtension.Get("ExportBenchmarkTitle"),
            Filter = LocExtension.Get("BenchmarkFilter"),
            DefaultExt = ".json",
            FileName = $"benchmark_{_lastBenchmarkResult.DriveLetter}_{_lastBenchmarkResult.Timestamp:yyyyMMdd_HHmmss}"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
            string content;
            if (ext == ".json")
            {
                content = System.Text.Json.JsonSerializer.Serialize(_lastBenchmarkResult,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            }
            else
            {
                content = _lastBenchmarkResult.ToExportText();
            }

            System.IO.File.WriteAllText(dlg.FileName, content);
            _log.Log($"Benchmark exported to: {dlg.FileName}");
            _dialog.ShowInfo(
                LocExtension.Format("BenchmarkExportedBody", dlg.FileName),
                LocExtension.Get("ExportCompleteTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"Benchmark export failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("BenchmarkExportFailed", ex.Message),
                LocExtension.Get("ExportErrorTitle"));
        }
    }
}
