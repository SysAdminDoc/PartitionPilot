using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace PartitionPilot;

public class DiskImagesViewModel : ViewModelBase
{
    private readonly ProcessRunner _processRunner;
    private readonly IWmiDiskService _wmiService;
    private readonly ActivityLog _log;
    private readonly IDialogService _dialog;

    // ──────────────────────── Mount ────────────────────────

    private string _mountPath = "";
    public string MountPath
    {
        get => _mountPath;
        set
        {
            if (SetProperty(ref _mountPath, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private bool _mountWritable;

    /// <summary>
    /// Off by default, so a backup or someone else's image is mounted read-only and Windows can't change it.
    /// </summary>
    public bool MountWritable
    {
        get => _mountWritable;
        set => SetProperty(ref _mountWritable, value);
    }

    public ObservableCollection<MountedImageInfo> MountedImages { get; } = new();

    private MountedImageInfo? _selectedMountedImage;
    public MountedImageInfo? SelectedMountedImage
    {
        get => _selectedMountedImage;
        set
        {
            if (SetProperty(ref _selectedMountedImage, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    // ──────────────────────── Create VHD ────────────────────────

    private string _vhdPath = "";
    public string VhdPath
    {
        get => _vhdPath;
        set
        {
            if (SetProperty(ref _vhdPath, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private double _vhdSizeGB = 10;
    public double VhdSizeGB
    {
        get => _vhdSizeGB;
        set
        {
            if (SetProperty(ref _vhdSizeGB, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private bool _vhdIsDynamic = true;
    public bool VhdIsDynamic
    {
        get => _vhdIsDynamic;
        set
        {
            if (SetProperty(ref _vhdIsDynamic, value))
                OnPropertyChanged(nameof(VhdIsFixed));
        }
    }

    public bool VhdIsFixed
    {
        get => !VhdIsDynamic;
        set => VhdIsDynamic = !value;
    }

    private string _vhdFileSystem = "NTFS";
    public string VhdFileSystem
    {
        get => _vhdFileSystem;
        set => SetProperty(ref _vhdFileSystem, value);
    }

    // ──────────────────────── Shared ────────────────────────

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

    // ──────────────────────── Commands ────────────────────────

    public ICommand BrowseMountCommand { get; }
    public ICommand MountCommand { get; }
    public ICommand DismountCommand { get; }
    public ICommand BrowseVhdCommand { get; }
    public ICommand CreateVhdCommand { get; }
    public ICommand RefreshCommand { get; }

    public DiskImagesViewModel(ProcessRunner processRunner, IWmiDiskService wmiService, ActivityLog log, IDialogService dialog)
    {
        _processRunner = processRunner;
        _wmiService = wmiService;
        _log = log;
        _dialog = dialog;

        BrowseMountCommand = new WpfRelayCommand(_ => BrowseMountPath());
        MountCommand = new AsyncRelayCommand(_ => MountAsync(), _ => !string.IsNullOrWhiteSpace(MountPath));
        DismountCommand = new AsyncRelayCommand(_ => DismountAsync(), _ => SelectedMountedImage is not null);
        BrowseVhdCommand = new WpfRelayCommand(_ => BrowseVhdPath());
        CreateVhdCommand = new AsyncRelayCommand(_ => CreateVhdAsync(), _ => !string.IsNullOrWhiteSpace(VhdPath) && VhdSizeGB > 0);
        RefreshCommand = new AsyncRelayCommand(_ => RefreshAsync());
    }

    // ──────────────────────── Browse ────────────────────────

    private void BrowseMountPath()
    {
        var dlg = new OpenFileDialog
        {
            Title = LocExtension.Get("SelectDiskImageTitle"),
            Filter = LocExtension.Get("DiskImageFilter"),
            CheckFileExists = true
        };

        if (dlg.ShowDialog() == true)
            MountPath = dlg.FileName;
    }

    private void BrowseVhdPath()
    {
        var dlg = new SaveFileDialog
        {
            Title = LocExtension.Get("CreateVhdTitle"),
            Filter = LocExtension.Get("VhdFilter"),
            DefaultExt = ".vhdx",
            OverwritePrompt = true
        };

        if (dlg.ShowDialog() == true)
            VhdPath = dlg.FileName;
    }

    // ──────────────────────── Mount / Dismount ────────────────────────

    private async Task MountAsync()
    {
        if (string.IsNullOrWhiteSpace(MountPath)) return;

        IsBusy = true;
        try
        {
            _log.Log($"Mounting disk image: {MountPath}...");

            var cmd = $"{CloneWorkflowService.BuildMountImageCommand(MountPath, MountWritable)} -PassThru | Get-Volume";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log);
            _log.Log($"Mount result: {result.Trim()}");

            await RefreshAsync();

            _dialog.ShowInfo(LocExtension.Format("ImageMounted", result.Trim()), LocExtension.Get("MountCompleteTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"Mount failed: {ex.Message}");
            _dialog.ShowError(LocExtension.Format("ImageMountFailed", ex.Message), LocExtension.Get("MountErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DismountAsync()
    {
        if (SelectedMountedImage is null) return;

        IsBusy = true;
        try
        {
            string imagePath = SelectedMountedImage.ImagePath;
            _log.Log($"Dismounting disk image: {imagePath}...");

            var cmd = $"Dismount-DiskImage -ImagePath {ProcessRunner.EscapePowerShellString(imagePath)}";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log);
            _log.Log($"Dismount result: {result.Trim()}");

            SelectedMountedImage = null;
            await RefreshAsync();

            _dialog.ShowInfo(LocExtension.Get("ImageDismounted"), LocExtension.Get("DismountCompleteTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"Dismount failed: {ex.Message}");
            _dialog.ShowError(LocExtension.Format("ImageDismountFailed", ex.Message), LocExtension.Get("DismountErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── Create VHD ────────────────────────

    private async Task CreateVhdAsync()
    {
        if (string.IsNullOrWhiteSpace(VhdPath) || VhdSizeGB <= 0 || VhdSizeGB > 64_000) return;

        IsBusy = true;
        try
        {
            await using var cleanup = new OperationCleanupScope(_log);
            long sizeMB = (long)(VhdSizeGB * 1024);
            string diskType = VhdIsDynamic ? "expandable" : "fixed";
            string ext = System.IO.Path.GetExtension(VhdPath).ToLowerInvariant();
            string vdiskType = ext == ".vhdx" ? "vhdx" : "vhd";
            VhdFileSystem = ProcessRunner.ValidateFileSystem(VhdFileSystem);
            var createCapability = FilesystemCapabilityService.Evaluate(VhdFileSystem, FilesystemOperation.Create);
            if (!createCapability.IsAllowed)
                throw new InvalidOperationException(createCapability.Reason);

            _log.Log($"Creating {vdiskType.ToUpper()} ({diskType}): {VhdPath}, {VhdSizeGB:F1} GB...");

            var sanitizedVhdPath = ProcessRunner.ValidateNativePathArgument(VhdPath);
            string attachScript = $"""
                create vdisk file="{sanitizedVhdPath}" maximum={sizeMB} type={diskType}
                select vdisk file="{sanitizedVhdPath}"
                attach vdisk
                """;

            var attachResult = await _processRunner.RunDiskpartAsync(attachScript, _log);
            _log.Log($"Create VHD attach result: {attachResult.Trim()}");

            var detachScript = $"""
                select vdisk file="{sanitizedVhdPath}"
                detach vdisk
                """;
            var detachCleanup = cleanup.Register(
                $"Detach VHD after failed create flow {VhdPath}",
                () => _processRunner.RunDiskpartAsync(detachScript, _log),
                $"Run diskpart, select vdisk file=\"{sanitizedVhdPath}\", then detach vdisk.");

            string setupScript = $"""
                select vdisk file="{sanitizedVhdPath}"
                create partition primary
                format fs={VhdFileSystem} label="NewVHD" quick
                assign
                """;

            var result = await _processRunner.RunDiskpartAsync(setupScript, _log);
            _log.Log($"Create VHD result: {result.Trim()}");
            detachCleanup.Complete();

            await RefreshAsync();

            _dialog.ShowInfo(LocExtension.Format("VhdCreated", VhdPath, VhdSizeGB), LocExtension.Get("VhdCreatedTitle"));
        }
        catch (Exception ex)
        {
            _log.Log($"Create VHD failed: {ex.Message}");
            _dialog.ShowError(LocExtension.Format("VhdCreateFailed", ex.Message), LocExtension.Get("CreateVhdErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── Refresh ────────────────────────

    public async Task RefreshAsync()
    {
        IsBusy = true;
        try
        {
            _log.Log("Refreshing mounted disk images...");
            var images = await _wmiService.GetMountedImagesAsync();

            Application.Current.Dispatcher.Invoke(() =>
            {
                MountedImages.Clear();
                foreach (var img in images)
                    MountedImages.Add(img);
            });

            _log.Log($"Found {images.Count} mounted image(s).");
        }
        catch (Exception ex)
        {
            _log.Log($"Error refreshing mounted images: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }
}
