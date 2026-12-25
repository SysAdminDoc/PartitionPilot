using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;

namespace PartitionPilot;

public class PartitionsViewModel : ViewModelBase
{
    private readonly IWmiDiskService _wmiService;
    private readonly ProcessRunner _processRunner;
    private readonly IActivityLog _log;
    private readonly IDialogService _dialog;
    private readonly PartitionTableBackup _backup;
    private readonly Action<Action> _invokeOnUiThread;
    private CancellationTokenSource? _loadCts;
    private int _activeLoadCount;

    public ObservableCollection<DiskInfo> Disks { get; } = new();
    public ObservableCollection<PartitionInfo> Partitions { get; } = new();
    public ObservableCollection<DiskBarSegment> DiskBarSegments { get; } = new();
    public OperationQueue Queue { get; } = new();
    private bool _journalCheckDone;

    private DiskInfo? _selectedDisk;
    public DiskInfo? SelectedDisk
    {
        get => _selectedDisk;
        set
        {
            if (SetProperty(ref _selectedDisk, value))
            {
                OnPropertyChanged(nameof(HasSelectedDisk));
                OnPropertyChanged(nameof(IsSelectedDiskRaw));
                OnPropertyChanged(nameof(SelectedDiskSummary));
                OnPropertyChanged(nameof(DiskCapacityText));
                OnPropertyChanged(nameof(DiskFreeExtentText));
                OnPropertyChanged(nameof(DiskPartitionStyleText));
                CommandManager.InvalidateRequerySuggested();
                _loadCts?.Cancel();
                _loadCts?.Dispose();
                _loadCts = new CancellationTokenSource();
                _ = LoadPartitionsAsync(_loadCts.Token);
            }
        }
    }

    private PartitionInfo? _selectedPartition;
    public PartitionInfo? SelectedPartition
    {
        get => _selectedPartition;
        set
        {
            if (SetProperty(ref _selectedPartition, value))
            {
                OnPropertyChanged(nameof(HasSelectedPartition));
                OnPropertyChanged(nameof(SelectedPartitionName));
                OnPropertyChanged(nameof(SelectedPartitionSummary));
                CommandManager.InvalidateRequerySuggested();
            }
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

    private string? _pendingOperation;
    public string? PendingOperation
    {
        get => _pendingOperation;
        set => SetProperty(ref _pendingOperation, value);
    }

    public bool HasSelectedDisk => SelectedDisk is not null;

    public bool HasSelectedPartition => SelectedPartition is not null;

    public string SelectedDiskSummary => SelectedDisk is null
        ? LocExtension.Get("SelectDiskPrompt")
        : LocExtension.Format("DiskSummaryFormat",
            SizeUtil.Format(SelectedDisk.Size), SelectedDisk.PartitionStyle, SelectedDisk.NumberOfPartitions,
            SizeUtil.Format(SelectedDisk.LargestFreeExtent));

    public string DiskCapacityText => SelectedDisk is null
        ? LocExtension.Get("NoDiskSelected")
        : LocExtension.Format("DiskTotalFormat", SizeUtil.Format(SelectedDisk.Size));

    public string DiskFreeExtentText => SelectedDisk is null
        ? LocExtension.Get("RefreshDisksHint")
        : LocExtension.Format("LargestFreeExtentFormat", SizeUtil.Format(SelectedDisk.LargestFreeExtent));

    public string DiskPartitionStyleText => SelectedDisk is null
        ? LocExtension.Get("PartitionStyleUnavailable")
        : LocExtension.Format("PartitionStyleFormat", SelectedDisk.PartitionStyle);

    public string SelectedPartitionName => SelectedPartition is null
        ? LocExtension.Get("NoPartitionSelected")
        : SelectedPartition.PartitionDisplay;

    public string SelectedPartitionSummary
    {
        get
        {
            if (SelectedPartition is null)
                return LocExtension.Get("SelectPartitionPrompt");

            var fileSystem = string.IsNullOrWhiteSpace(SelectedPartition.FileSystem)
                ? LocExtension.Get("NoFileSystem")
                : SelectedPartition.FileSystem;
            return $"{SelectedPartition.SizeText} | {fileSystem} | {SelectedPartition.Details}";
        }
    }

    public bool IsSelectedDiskRaw => SelectedDisk?.IsRaw == true;
    public bool HasPendingOperations => Queue.HasPending;
    public string PendingCountText => Queue.Count switch
    {
        0 => LocExtension.Get("NoPendingOperations"),
        1 => LocExtension.Get("PendingOperationsOne"),
        var count => LocExtension.Format("PendingOperationsMany", count)
    };

    /// <summary>Re-reads the counter after the interface language changes.</summary>
    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(PendingCountText));
        // The grid's Type and Status columns are read once per row; a refresh draws the rows again.
        System.Windows.Data.CollectionViewSource.GetDefaultView(Partitions)?.Refresh();
    }

    // Commands
    public ICommand RefreshCommand { get; }
    public ICommand DeleteCommand { get; }
    public ICommand ExtendCommand { get; }
    public ICommand MakeRoomForWinReCommand { get; }
    public ICommand MoveRecoveryToEndCommand { get; }
    public ICommand SetActiveCommand { get; }
    public ICommand HideCommand { get; }
    public ICommand InitializeDiskCommand { get; }
    public ICommand NewDiskIdCommand { get; }
    public ICommand ApplyQueueCommand { get; }
    public ICommand ClearQueueCommand { get; }
    public ICommand RemoveQueuedOperationCommand { get; }
    public ICommand CancelMoveCommand { get; }

    // Color map for disk bar segments
    private static readonly Dictionary<string, string> SegmentColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["System"]      = "#4CC2FF",
        ["Reserved"]    = "#8391A2",
        ["Recovery"]    = "#F4C96A",
        ["Basic"]       = "#5EE0A0",
        ["Unallocated"] = "#343A42",
    };

    private const string DefaultColor = "#B18CFF";
    private const double MinProportion = 0.018;

    public PartitionsViewModel(
        IWmiDiskService wmiService,
        ProcessRunner processRunner,
        IActivityLog log,
        IDialogService dialog,
        Action<Action>? invokeOnUiThread = null)
    {
        _wmiService = wmiService;
        _processRunner = processRunner;
        _log = log;
        _dialog = dialog;
        _backup = new PartitionTableBackup(wmiService, log);
        _invokeOnUiThread = invokeOnUiThread ?? InvokeOnUiThread;

        RefreshCommand = new AsyncRelayCommand(_ => LoadDisksAsync());
        DeleteCommand = new AsyncRelayCommand(_ => ExecuteDeleteAsync(), _ => SelectedPartition is not null);
        ExtendCommand = new AsyncRelayCommand(_ => ExecuteExtendAsync(), _ => SelectedPartition is not null);
        MakeRoomForWinReCommand = new AsyncRelayCommand(
            _ => ExecuteWinReAsync(WinReAction.MakeRoom), _ => SelectedPartition is { } p && IsRecoveryPartition(p));
        MoveRecoveryToEndCommand = new AsyncRelayCommand(
            _ => ExecuteWinReAsync(WinReAction.MoveToEnd), _ => SelectedPartition is { } p && IsRecoveryPartition(p));
        SetActiveCommand =new AsyncRelayCommand(_ => ExecuteSetActiveAsync(), _ => SelectedPartition is not null);
        HideCommand = new AsyncRelayCommand(_ => ExecuteHideToggleAsync(), _ => SelectedPartition is not null);
        InitializeDiskCommand = new AsyncRelayCommand(_ => ExecuteInitializeDiskAsync(), _ => SelectedDisk?.IsRaw == true);
        NewDiskIdCommand = new AsyncRelayCommand(_ => ExecuteNewDiskIdAsync(), _ => SelectedDisk is { IsRaw: false });
        ApplyQueueCommand = new AsyncRelayCommand(_ => ApplyQueueAsync(), _ => Queue.HasPending);
        ClearQueueCommand = new WpfRelayCommand(_ => ClearQueue(), _ => Queue.HasPending);
        RemoveQueuedOperationCommand = new WpfRelayCommand(
            op => RemoveQueuedOperation(op as PendingOperation),
            op => op is PendingOperation);
        CancelMoveCommand = new WpfRelayCommand(_ => _moveCts?.Cancel(), _ => IsMoving);

        Queue.Pending.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasPendingOperations));
            OnPropertyChanged(nameof(PendingCountText));
            CommandManager.InvalidateRequerySuggested();
        };
    }

    // ──────────────────────── Delegate Methods ────────────────────────

    public Task<List<char>> GetAvailableLettersAsync() => _wmiService.GetAvailableLettersAsync();

    public Task<(long Min, long Max)> GetSupportedSizeAsync(char letter) => _wmiService.GetPartitionSupportedSizeAsync(letter);

    /// <summary>
    /// Finds what is holding the shrink floor up, if Windows has recorded a shrink analysis for this
    /// volume. Returns null when nothing is blocking, nothing was recorded, or the log cannot be read.
    /// </summary>
    public async Task<(ShrinkBlocker Blocker, int BytesPerCluster)?> FindShrinkBlockerAsync(char letter, long minimumSize)
    {
        if (minimumSize <= 0)
            return null;

        try
        {
            var blocker = await ShrinkBlockerService.FindLatestBlockerAsync(letter, _processRunner, _log);
            if (blocker is null)
                return null;

            var bytesPerCluster = await ReadBytesPerClusterAsync(letter);
            return (blocker, bytesPerCluster);
        }
        catch (Exception ex)
        {
            _log.Log($"Shrink blocker lookup failed for {letter}: {ex.Message}");
            return null;
        }
    }

    private async Task<int> ReadBytesPerClusterAsync(char letter)
    {
        try
        {
            var text = await _processRunner.RunPowerShellAsync(
                $"(Get-Volume -DriveLetter '{letter}').AllocationUnitSize", _log);
            return int.TryParse(text.Trim(), out var size) && size > 0 ? size : 4096;
        }
        catch
        {
            return 4096;
        }
    }

    // ──────────────────────── Load Methods ────────────────────────

    public async Task LoadDisksAsync()
    {
        BeginLoad();
        try
        {
            if (!_journalCheckDone)
            {
                _journalCheckDone = true;
                await CheckInterruptedJournalsAsync();
            }

            _log.Log("Refreshing disk list...");
            var priorDiskNumber = SelectedDisk?.Number;
            var disks = await _wmiService.GetDisksAsync();
            var poolMembership = await _wmiService.GetStoragePoolMembershipAsync();
            var poolHealth = await _wmiService.GetStoragePoolHealthAsync();
            foreach (var disk in disks)
            {
                if (poolMembership.TryGetValue(disk.Number, out var poolName))
                {
                    disk.StoragePoolName = poolName;
                    if (poolHealth.TryGetValue(poolName, out var health))
                    {
                        disk.StoragePoolHealth = health.Health;
                        disk.StoragePoolStatus = health.Status;
                        disk.StoragePoolReadOnly = health.ReadOnly;
                    }
                }
            }

            _invokeOnUiThread(() =>
            {
                Disks.Clear();
                foreach (var d in disks)
                    Disks.Add(d);

                SelectedDisk = Disks.FirstOrDefault(d => d.Number == priorDiskNumber) ?? Disks.FirstOrDefault();
            });

            _log.Log($"Found {disks.Count} disk(s).");
        }
        catch (Exception ex)
        {
            _log.Log($"Error loading disks: {ex.Message}");
        }
        finally
        {
            EndLoad();
        }
    }

    public Task LoadPartitionsAsync() => LoadPartitionsAsync(CancellationToken.None);

    private async Task LoadPartitionsAsync(CancellationToken ct)
    {
        if (SelectedDisk is null)
        {
            _invokeOnUiThread(() =>
            {
                Partitions.Clear();
                DiskBarSegments.Clear();
            });
            return;
        }

        BeginLoad();
        try
        {
            var disk = SelectedDisk;
            _log.Log($"Loading partitions for Disk {disk.Number}...");

            var parts = await _wmiService.GetPartitionsAsync(disk.Number);
            ct.ThrowIfCancellationRequested();
            var vols = await _wmiService.GetVolumesAsync();
            ct.ThrowIfCancellationRequested();
            WmiDiskService.EnrichPartitionsWithVolumes(parts, vols);

            var pagefileLetters = await _wmiService.GetPagefileLocationsAsync();
            var bitlockerStatus = await _wmiService.GetBitLockerStatusAsync();
            ct.ThrowIfCancellationRequested();
            foreach (var p in parts)
            {
                if (p.DriveLetter.HasValue)
                {
                    if (pagefileLetters.Contains(p.DriveLetter.Value))
                        p.HasPagefile = true;
                    if (bitlockerStatus.TryGetValue(p.DriveLetter.Value, out var blStatus))
                        p.EncryptionStatus = blStatus;
                }

                p.RefsOnRemovableDisk = FilesystemCapabilityService.IsRefsOnRemovableBus(p.FileSystem, disk.BusType);
                if (p.RefsOnRemovableDisk)
                    _log.Log($"Warning for {p.PartitionDisplay} on Disk {disk.Number}: {CoreStrings.English("RefsRemovableExistingWarning")}");
            }

            ct.ThrowIfCancellationRequested();
            _invokeOnUiThread(() =>
            {
                Partitions.Clear();
                foreach (var p in parts)
                    Partitions.Add(p);
            });

            ComputeDiskBarSegments(disk, parts);
            _log.Log($"Loaded {parts.Count} partition(s) for Disk {disk.Number}.");
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer load request — expected, don't log as error
        }
        catch (Exception ex)
        {
            _log.Log($"Error loading partitions: {ex.Message}");
        }
        finally
        {
            EndLoad();
        }
    }

    private void BeginLoad()
    {
        if (Interlocked.Increment(ref _activeLoadCount) == 1)
            _invokeOnUiThread(() => IsBusy = true);
    }

    private void EndLoad()
    {
        if (Interlocked.Decrement(ref _activeLoadCount) == 0)
            _invokeOnUiThread(() => IsBusy = false);
    }

    private static void InvokeOnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.Invoke(action);
    }

    // ──────────────────────── Disk Bar ────────────────────────

    private void ComputeDiskBarSegments(DiskInfo disk, List<PartitionInfo> partitions)
    {
        var segments = new List<DiskBarSegment>();
        long totalSize = disk.Size;
        if (totalSize <= 0) return;

        // Sort by offset
        var sorted = partitions.OrderBy(p => p.Offset).ToList();

        long cursor = 0;
        foreach (var part in sorted)
        {
            // Gap before this partition = unallocated
            if (part.Offset > cursor)
            {
                long gap = part.Offset - cursor;
                segments.Add(new DiskBarSegment
                {
                    Type = "Unallocated",
                    SizeBytes = gap,
                    Label = "Unallocated",
                    ColorHex = SegmentColors["Unallocated"],
                });
            }

            string label = part.PartitionDisplay;

            segments.Add(new DiskBarSegment
            {
                Type = part.Type,
                SizeBytes = part.Size,
                Label = label,
                Partition = part,
                ColorHex = SegmentColors.GetValueOrDefault(part.Type, DefaultColor),
            });

            cursor = part.Offset + part.Size;
        }

        // Trailing unallocated space
        if (cursor < totalSize)
        {
            long gap = totalSize - cursor;
                segments.Add(new DiskBarSegment
                {
                    Type = "Unallocated",
                    SizeBytes = gap,
                    Label = "Unallocated",
                    ColorHex = SegmentColors["Unallocated"],
                });
        }

        // Compute proportions, enforce minimum
        foreach (var seg in segments)
            seg.Proportion = (double)seg.SizeBytes / totalSize;

        // Enforce minimum proportion
        double totalBorrowed = 0;
        int belowMinCount = 0;
        foreach (var seg in segments)
        {
            if (seg.Proportion < MinProportion)
            {
                totalBorrowed += MinProportion - seg.Proportion;
                seg.Proportion = MinProportion;
                belowMinCount++;
            }
        }

        if (totalBorrowed > 0 && segments.Count > belowMinCount)
        {
            // Redistribute borrowed space from segments above minimum
            var aboveMin = segments.Where(s => s.Proportion > MinProportion).ToList();
            double totalAbove = aboveMin.Sum(s => s.Proportion);
            foreach (var seg in aboveMin)
                seg.Proportion -= totalBorrowed * (seg.Proportion / totalAbove);
        }

        Application.Current.Dispatcher.Invoke(() =>
        {
            DiskBarSegments.Clear();
            foreach (var seg in segments)
                DiskBarSegments.Add(seg);
        });
    }

    // ──────────────────────── Dialog-driven Operations ────────────────────────

    public Task ExecuteCreateAsync(double sizeGB, char letter, string fs, string label, bool quick)
    {
        if (SelectedDisk is null) return Task.CompletedTask;
        if (!GuardStoragePool(LocExtension.Get("OpCreatePartition"))) return Task.CompletedTask;

        int diskNum = SelectedDisk.Number;
        letter = ProcessRunner.ValidateDriveLetter(letter);
        label = ProcessRunner.SanitizeLabel(label);
        fs = ProcessRunner.ValidateFileSystem(fs);
        if (!GuardFilesystemCapability(FilesystemOperation.Create, fs, $"Create {fs} partition"))
            return Task.CompletedTask;

        var diskIdentity = SelectedDisk.ToIdentitySnapshot();
        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Create,
            Description = LocExtension.Format("QueueDescCreate",
                sizeGB.ToString("F1", CultureInfo.CurrentCulture), fs, letter, diskNum),
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("DiskTargetFallback", diskNum)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            Execute = async () =>
            {
                long sizeMB = (long)(sizeGB * 1024);
                _log.Log($"Creating partition on Disk {diskNum}: {sizeGB:F2} GB, {fs}, letter={letter}...");
                string script = $"""
                    select disk {diskNum}
                    create partition primary size={sizeMB}
                    assign letter={letter}
                    format fs={fs} label="{label}" {(quick ? "quick" : "")}
                    """;
                await _processRunner.RunDiskpartAsync(script, _log);
            }
        });

        _log.Log($"Queued: Create partition on Disk {diskNum}");
        return Task.CompletedTask;
    }

    /// <summary>The log the lost-partition scan writes to, the same one as the rest of the tab.</summary>
    internal IActivityLog ActivityLog => _log;

    /// <summary>The selected disk's partitions as Windows reports them now, for the lost-partition scan.</summary>
    public async Task<IReadOnlyList<PartitionInfo>> GetPartitionsOfSelectedDiskAsync() =>
        SelectedDisk is null ? [] : await _wmiService.GetPartitionsAsync(SelectedDisk.Number);

    /// <summary>
    /// Queues a lost partition to go back in the table at its exact start and length, with no format. The check
    /// runs again when the queue is applied, against the table as it is then.
    /// </summary>
    public async Task QueueRestoreLostPartitionAsync(DiskInfo disk, CandidatePartition candidate)
    {
        var reason = LostPartitionRestore.Check(candidate, disk, await _wmiService.GetPartitionsAsync(disk.Number));
        if (reason is not null)
        {
            _dialog.ShowWarning(reason, LocExtension.Get("Xaml_FindLostPartitions"));
            return;
        }

        var diskIdentity = disk.ToIdentitySnapshot();
        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Create,
            Description = LocExtension.Format("QueueDescRestoreLost", candidate.FileSystem, candidate.OffsetText, candidate.SizeText, disk.Number),
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("DiskTargetFallback", disk.Number)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            Execute = async () =>
                await LostPartitionRestore.RestoreAsync(candidate, disk, _wmiService, _processRunner, _backup, _log)
        });
        _log.Log($"Queued: restore the lost {candidate.FileSystem} partition at byte {candidate.Offset} on Disk {disk.Number}");
    }

    public Task ExecuteFormatAsync(char letter, string fs, string label, bool quick, string? allocationUnitSize = null)
    {
        letter = ProcessRunner.ValidateDriveLetter(letter);
        label = ProcessRunner.SanitizeLabel(label);
        fs = ProcessRunner.ValidateFileSystem(fs);
        allocationUnitSize = ProcessRunner.ValidateAllocationUnitSize(allocationUnitSize);
        var partition = FindPartitionByLetter(letter);
        if (!GuardUnsupportedType(partition, LocExtension.Format("OpFormatDrive", letter)))
            return Task.CompletedTask;
        if (!ConfirmBitLockerDestructiveOperation(partition, LocExtension.Format("OpFormatDrive", letter)))
            return Task.CompletedTask;
        if (!GuardFilesystemCapability(FilesystemOperation.Format, fs, LocExtension.Format("OpFormatDrive", letter)))
            return Task.CompletedTask;

        var diskNum = SelectedDisk?.Number;
        var diskIdentity = FindDiskForPartition(partition)?.ToIdentitySnapshot();

        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Format,
            Description = LocExtension.Format("QueueDescFormat", letter, fs),
            DiskTarget = DiskTargetText(diskIdentity, diskNum.HasValue
                ? LocExtension.Format("DiskTargetFallback", diskNum)
                : LocExtension.Format("VolumeTargetFallback", letter)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            RiskLevel = "Destructive",
            Execute = async () =>
            {
                _log.Log($"Formatting {letter}: as {fs} (label=\"{label}\", quick={quick})...");
                if (diskNum.HasValue)
                    await _backup.SaveSnapshotAsync(diskNum.Value);
                using var volumeLock = VolumeLockService.RequireLock(letter, _log);

                var part = FindPartitionByLetter(letter);
                bool isLargeFat32 = fs.Equals("FAT32", StringComparison.OrdinalIgnoreCase) &&
                                    part is not null && part.Size > 32L * 1024 * 1024 * 1024;

                if (isLargeFat32)
                {
                    var clusterSize = part!.Size switch
                    {
                        > 2L * 1024 * 1024 * 1024 * 1024 => 65536,
                        > 32L * 1024 * 1024 * 1024 => 32768,
                        _ => 4096
                    };
                    _log.Log($"Using format.com for FAT32 >32GB (cluster size {clusterSize})");
                    var labelArg = string.IsNullOrEmpty(label) ? "" : ProcessRunner.EscapePowerShellString(label);
                    var ps = $"Format-Volume -DriveLetter '{letter}' -FileSystem FAT32 -AllocationUnitSize {clusterSize}{(string.IsNullOrEmpty(label) ? "" : $" -NewFileSystemLabel {labelArg}")} -Force -Confirm:$false";
                    await _processRunner.RunPowerShellAsync(ps, _log);
                }
                else
                {
                    var unitParam = !string.IsNullOrEmpty(allocationUnitSize) ? $"unit={allocationUnitSize} " : "";
                    string script = $"""
                        select volume {letter}
                        format fs={fs} label="{label}" {unitParam}{(quick ? "quick" : "")}
                        """;
                    await _processRunner.RunDiskpartAsync(script, _log);
                }
            }
        });

        _log.Log($"Queued: Format {letter}: as {fs}");
        return Task.CompletedTask;
    }

    public Task ExecuteResizeAsync(char letter, long newSizeBytes)
    {
        letter = ProcessRunner.ValidateDriveLetter(letter);
        var partition = FindPartitionByLetter(letter);
        if (!GuardBitLockerMutation(partition, LocExtension.Format("OpResizeDrive", letter)))
            return Task.CompletedTask;
        if (!GuardFilesystemCapability(FilesystemOperation.Resize, partition?.FileSystem, $"Resize {letter}:"))
            return Task.CompletedTask;
        var diskIdentity = FindDiskForPartition(partition)?.ToIdentitySnapshot();

        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Resize,
            Description = LocExtension.Format("QueueDescResize", letter, SizeUtil.Format(newSizeBytes)),
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("VolumeTargetFallback", letter)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            Execute = async () =>
            {
                _log.Log($"Resizing {letter}: to {SizeUtil.Format(newSizeBytes)}...");
                using var volumeLock = VolumeLockService.RequireLock(letter, _log);
                var cmd = $"Resize-Partition -DriveLetter '{letter}' -Size {newSizeBytes}";
                await _processRunner.RunPowerShellAsync(cmd, _log);
            }
        });

        _log.Log($"Queued: Resize {letter}: to {SizeUtil.Format(newSizeBytes)}");
        return Task.CompletedTask;
    }

    public Task ExecuteSplitAsync(char letter, double newPartGB, char newLetter, string fs, string label)
    {
        letter = ProcessRunner.ValidateDriveLetter(letter);
        newLetter = ProcessRunner.ValidateDriveLetter(newLetter);
        label = ProcessRunner.SanitizeLabel(label);
        fs = ProcessRunner.ValidateFileSystem(fs);
        var partition = FindPartitionByLetter(letter);
        if (!GuardBitLockerMutation(partition, LocExtension.Format("OpSplitDrive", letter)))
            return Task.CompletedTask;
        if (!GuardFilesystemCapability(FilesystemOperation.Resize, partition?.FileSystem, $"Split {letter}:"))
            return Task.CompletedTask;
        if (!GuardFilesystemCapability(FilesystemOperation.Create, fs, $"Create split target {newLetter}:"))
            return Task.CompletedTask;

        var diskNum = SelectedDisk?.Number;
        var diskIdentity = FindDiskForPartition(partition)?.ToIdentitySnapshot();

        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Split,
            Description = LocExtension.Format("QueueDescSplit",
                letter, newPartGB.ToString("F1", CultureInfo.CurrentCulture), newLetter, fs),
            DiskTarget = DiskTargetText(diskIdentity, diskNum.HasValue
                ? LocExtension.Format("DiskTargetFallback", diskNum)
                : LocExtension.Format("VolumeTargetFallback", letter)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            Execute = async () =>
            {
                if (diskNum.HasValue)
                    await _backup.SaveSnapshotAsync(diskNum.Value);
                _log.Log($"Splitting {letter}: shrink by {newPartGB:F2} GB, new partition {newLetter}:...");
                using var volumeLock = VolumeLockService.RequireLock(letter, _log);
                long shrinkMB = (long)(newPartGB * 1024);
                var shrinkCmd = $"Resize-Partition -DriveLetter '{letter}' -Size ((Get-Partition -DriveLetter '{letter}').Size - {shrinkMB * 1024 * 1024})";
                await _processRunner.RunPowerShellAsync(shrinkCmd, _log);
                if (!diskNum.HasValue) return;
                string script = $"""
                    select disk {diskNum}
                    create partition primary size={shrinkMB}
                    assign letter={newLetter}
                    format fs={fs} label="{label}" quick
                    """;
                await _processRunner.RunDiskpartAsync(script, _log);
            }
        });

        _log.Log($"Queued: Split {letter}:");
        return Task.CompletedTask;
    }

    public Task ExecuteChangeLetterAsync(int partNum, char newLetter)
    {
        if (SelectedDisk is null) return Task.CompletedTask;
        if (partNum <= 0)
            throw new ArgumentException($"Invalid partition number: {partNum}", nameof(partNum));
        newLetter = ProcessRunner.ValidateDriveLetter(newLetter);

        var diskNum = SelectedDisk.Number;
        var partition = Partitions.FirstOrDefault(p => p.PartitionNumber == partNum);
        var oldLetter = partition?.DriveLetter;
        var diskIdentity = SelectedDisk.ToIdentitySnapshot();

        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.ChangeLetter,
            Description = LocExtension.Format("QueueDescChangeLetter", partNum, diskNum, newLetter),
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("DiskTargetFallback", diskNum)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            Execute = async () =>
            {
                _log.Log($"Changing drive letter for Disk {diskNum}, Partition {partNum} to {newLetter}:...");
                string script;
                if (oldLetter.HasValue)
                {
                    script = $"""
                        select volume {oldLetter}
                        remove letter={oldLetter}
                        assign letter={newLetter}
                        """;
                }
                else
                {
                    script = $"""
                        select disk {diskNum}
                        select partition {partNum}
                        assign letter={newLetter}
                        """;
                }
                await _processRunner.RunDiskpartAsync(script, _log);
            }
        });

        _log.Log($"Queued: Change letter on Disk {diskNum} partition {partNum} to {newLetter}:");
        return Task.CompletedTask;
    }

    public async Task ExecuteMergeAsync(PartitionInfo primary, PartitionInfo secondary)
    {
        if (SelectedDisk is null) return;
        if (!IsForwardAdjacentMergePair(Partitions, primary, secondary))
        {
            _dialog.ShowWarning(
                LocExtension.Get("MergeNotAvailableBody"),
                LocExtension.Get("MergeNotAvailableTitle"));
            return;
        }
        if (!await GuardRecoveryPartitionOperationAsync(primary, "merge", "VerbMerge")) return;
        if (!await GuardRecoveryPartitionOperationAsync(secondary, "merge", "VerbMerge")) return;
        if (!GuardUnsupportedType(primary, LocExtension.Format("OpMergeInto", primary.LetterDisplay))) return;
        if (!GuardUnsupportedType(secondary, LocExtension.Format("OpDeleteToMerge", secondary.LetterDisplay))) return;
        if (!GuardStoragePool(LocExtension.Get("OpMergePartitions"))) return;
        if (!GuardFilesystemCapability(FilesystemOperation.Extend, primary.FileSystem, LocExtension.Format("OpMergeInto", primary.LetterDisplay))) return;
        if (!GuardBitLockerMutation(primary, LocExtension.Format("OpMergeInto", primary.LetterDisplay))) return;
        if (!ConfirmBitLockerDestructiveOperation(secondary, LocExtension.Format("OpDeleteToMerge", secondary.LetterDisplay))) return;

        var diskNum = SelectedDisk.Number;
        var primaryLetter = primary.DriveLetter!.Value;
        var secondaryPartNum = secondary.PartitionNumber;
        var secondaryLetter = secondary.DriveLetter;
        var diskIdentity = SelectedDisk.ToIdentitySnapshot();

        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Delete,
            Description = LocExtension.Format("QueueDescMerge",
                secondaryPartNum, secondary.LetterDisplay, primaryLetter, diskNum),
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("DiskTargetFallback", diskNum)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            RiskLevel = "Destructive",
            Execute = async () =>
            {
                await _backup.SaveSnapshotAsync(diskNum);
                _log.Log($"Merge: deleting secondary partition {secondaryPartNum} on Disk {diskNum}...");
                using var secondaryLock = secondaryLetter.HasValue
                    ? VolumeLockService.RequireLock(secondaryLetter.Value, _log)
                    : null;
                string deleteScript = $"""
                    select disk {diskNum}
                    select partition {secondaryPartNum}
                    delete partition override
                    """;
                await _processRunner.RunDiskpartAsync(deleteScript, _log);
                _log.Log($"Merge: extending {primaryLetter}: to fill freed space...");
                var sizeInfo = await _wmiService.GetPartitionSupportedSizeAsync(primaryLetter);
                var extendCmd = $"Resize-Partition -DriveLetter '{primaryLetter}' -Size {sizeInfo.Max}";
                await _processRunner.RunPowerShellAsync(extendCmd, _log);
                _log.Log($"Merge complete: {primaryLetter}: extended to {SizeUtil.Format(sizeInfo.Max)}.");
            }
        });

        _log.Log($"Queued: Merge partition {secondaryPartNum} into {primaryLetter}: on Disk {diskNum}");
    }

    public static bool IsForwardAdjacentMergePair(IEnumerable<PartitionInfo> partitions, PartitionInfo primary, PartitionInfo secondary)
    {
        if (ReferenceEquals(primary, secondary)) return false;
        if (!primary.DriveLetter.HasValue || !secondary.DriveLetter.HasValue) return false;
        if (primary.DiskNumber != secondary.DiskNumber) return false;
        if (primary.Offset >= secondary.Offset) return false;

        var ordered = partitions
            .Where(p => p.DiskNumber == primary.DiskNumber)
            .OrderBy(p => p.Offset)
            .ThenBy(p => p.PartitionNumber)
            .ToList();

        var primaryIndex = ordered.FindIndex(p => IsSamePartition(p, primary));
        if (primaryIndex < 0 || primaryIndex + 1 >= ordered.Count) return false;

        var next = ordered[primaryIndex + 1];
        return IsSamePartition(next, secondary) && primary.Offset + primary.Size <= secondary.Offset;
    }

    private static bool IsSamePartition(PartitionInfo left, PartitionInfo right) =>
        ReferenceEquals(left, right) ||
        left.DiskNumber == right.DiskNumber &&
        left.PartitionNumber == right.PartitionNumber &&
        left.Offset == right.Offset;

    // ──────────────────────── Queue Apply / Clear ────────────────────

    private async Task ApplyQueueAsync()
    {
        if (!Queue.HasPending) return;

        var impactPreview = BuildImpactPreview();
        if (!_dialog.ConfirmWarning(impactPreview, LocExtension.Get("ApplyPendingOperationsTitle")))
            return;

        await Queue.ApplyAllAsync(_log, _dialog,
            busy => IsBusy = busy,
            status => PendingOperation = status);

        await LoadDisksAsync();
    }

    internal string BuildImpactPreview()
    {
        var ops = Queue.Pending.ToList();
        var sb = new System.Text.StringBuilder();

        sb.AppendLine(LocExtension.Format("ImpactApplyHeading", ops.Count));
        sb.AppendLine();

        var highRisk = ops.Count(o => o.RiskLevel != "Normal");
        var destructive = ops.Count(o => o.Type is PendingOperationType.Delete or PendingOperationType.Format);
        var targets = ops.Select(o => o.DiskTarget).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();

        if (highRisk > 0 || destructive > 0)
        {
            sb.AppendLine(LocExtension.Get("ImpactRiskHeading"));
            if (destructive > 0)
                sb.AppendLine(LocExtension.Format("ImpactDestructiveCount", destructive));
            if (highRisk > 0)
                sb.AppendLine(LocExtension.Format("ImpactElevatedCount", highRisk));
            sb.AppendLine();
        }

        if (targets.Count > 0)
        {
            sb.AppendLine(LocExtension.Get("ImpactTargetsHeading"));
            foreach (var target in targets)
                sb.AppendLine($"  {target}");
            foreach (var identity in ops.Select(o => o.DiskIdentity).Where(i => i is not null).Cast<DiskIdentitySnapshot>().DistinctBy(i => i.DiskNumber))
                sb.AppendLine($"  {identity.StableIdentityText}");
            sb.AppendLine();
        }

        sb.AppendLine(LocExtension.Get("ImpactOperationsHeading"));
        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            var riskLabel = op.RiskLevel == "Destructive" ? LocExtension.Get("RiskDestructive") : op.RiskLevel;
            var risk = op.RiskLevel != "Normal" ? $" [{riskLabel}]" : "";
            sb.AppendLine($"  {i + 1}. [{LocalizedValueConverter.Translate(op.Type)}]{risk} {op.Description}");
        }

        sb.AppendLine();
        sb.AppendLine(LocExtension.Get("ImpactFooterOrder"));
        sb.AppendLine(LocExtension.Get("ImpactFooterBackup"));

        return sb.ToString();
    }

    private DiskInfo? FindDiskForPartition(PartitionInfo? partition)
    {
        if (partition is null)
            return SelectedDisk;

        return Disks.FirstOrDefault(d => d.Number == partition.DiskNumber) ?? SelectedDisk;
    }

    private static string DiskTargetText(DiskIdentitySnapshot? identity, string fallback) =>
        identity?.Summary ?? fallback;

    private Func<Task> BuildTargetValidator(DiskIdentitySnapshot? identity) =>
        identity is null ? () => Task.CompletedTask : () => identity.VerifyCurrentAsync(_wmiService);

    private async Task CheckInterruptedJournalsAsync()
    {
        try
        {
            var interrupted = await OperationJournalService.LoadInterruptedJournalsAsync();
            if (interrupted.Count == 0) return;

            foreach (var journal in interrupted)
            {
                var entries = journal.Entries;
                var completedCount = entries.Count(e => e.Status == JournalEntryStatus.Completed);
                var failedCount = entries.Count(e => e.Status == JournalEntryStatus.Failed);
                var skippedCount = entries.Count(e => e.Status == JournalEntryStatus.Skipped || e.Status == JournalEntryStatus.Queued);

                var summary = LocExtension.Format("InterruptedJournalSummary",
                    journal.CreatedAt.ToString("g", CultureInfo.CurrentCulture),
                    completedCount, failedCount, skippedCount,
                    string.Join("\n", entries.Select(e => $"  [{e.Status}] {e.Description}")));

                _log.Log($"Interrupted journal detected: {journal.Id} ({completedCount} completed, {failedCount} failed, {skippedCount} skipped)");
                foreach (var entry in entries)
                    _log.Log($"  Journal [{entry.Status}] {entry.Description}{(entry.ErrorMessage is not null ? $" — {entry.ErrorMessage}" : "")}");

                _dialog.ShowWarning(summary, LocExtension.Get("InterruptedJournalTitle"));
                await OperationJournalService.DiscardJournalAsync(journal.Id);
            }
        }
        catch (Exception ex)
        {
            _log.Log($"Journal check failed (non-fatal): {ex.Message}");
        }
    }

    private void ClearQueue()
    {
        if (!Queue.HasPending) return;
        Queue.Clear();
        _log.Log("Pending operations cleared.");
    }

    private void RemoveQueuedOperation(PendingOperation? op)
    {
        if (op is null) return;
        Queue.Remove(op);
        _log.Log($"Removed pending operation: {op.Description}");
    }

    // ──────────────────────── Initialize Disk ────────────────────────

    private async Task ExecuteInitializeDiskAsync()
    {
        if (SelectedDisk is null || !SelectedDisk.IsRaw) return;

        var diskNum = SelectedDisk.Number;
        var diskName = SelectedDisk.FriendlyName;
        var diskSize = SizeUtil.Format(SelectedDisk.Size);

        if (!_dialog.Confirm(
            LocExtension.Format("InitializeDiskPrompt",
                diskNum, diskName, diskSize, SelectedDisk.IdentitySummary),
            LocExtension.Get("InitializeDiskTitle"))) return;

        IsBusy = true;
        try
        {
            _log.Log($"Initializing Disk {diskNum} as GPT...");
            var cmd = $"Initialize-Disk -Number {diskNum} -PartitionStyle GPT -Confirm:$false";
            await _processRunner.RunPowerShellAsync(cmd, _log);
            _log.Log($"Disk {diskNum} initialized as GPT.");
            _dialog.ShowInfo(
                LocExtension.Format("DiskInitializedBody", diskNum),
                LocExtension.Get("DiskInitializedTitle"));
            await LoadDisksAsync();
        }
        catch (Exception ex)
        {
            _log.Log($"Initialize disk failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("InitializeDiskFailed", ex.Message),
                LocExtension.Get("InitializeErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Gives the selected disk a new disk ID, for a clone that still shares its ID with the source, then
    /// rebuilds the boot files of the Windows on it so its boot entries name the new ID.
    /// </summary>
    private async Task ExecuteNewDiskIdAsync()
    {
        if (SelectedDisk is not { } disk) return;

        var title = LocExtension.Get("NewDiskIdTitle");
        if (DiskIdService.CheckNewId(disk, Partitions.ToList()) is { } refusal)
        {
            _log.Log($"New disk ID refused on Disk {disk.Number}: {refusal}");
            _dialog.ShowError(refusal, title);
            return;
        }

        var identity = disk.ToIdentitySnapshot();
        if (!_dialog.Confirm(LocExtension.Format("NewDiskIdPrompt", disk.Number, identity.ConfirmationSummary), title))
            return;

        IsBusy = true;
        try
        {
            await identity.VerifyCurrentAsync(_wmiService);
            await _backup.SaveSnapshotAsync(disk.Number);
            var newId = await DiskIdService.AssignNewIdAsync(disk, _processRunner, _log);
            await LoadDisksAsync();

            var partitions = await _wmiService.GetPartitionsAsync(disk.Number);
            if (DiskIdService.FindWindowsDrive(partitions, System.IO.File.Exists) is not { } windows)
            {
                _log.Log($"No Windows with a drive letter on Disk {disk.Number}; boot files left as they are.");
                _dialog.ShowInfo(LocExtension.Format("NewDiskIdNoWindowsBody", disk.Number, newId.Value), title);
                return;
            }

            try
            {
                var bitLocker = await _wmiService.GetBitLockerStatusAsync();
                await using var cleanup = new OperationCleanupScope(_log);
                var repair = await BootRepairService.RunAsync(
                    _processRunner, windows, bitLocker.GetValueOrDefault(windows), cleanup, _log);
                _dialog.ShowInfo(
                    LocExtension.Format("NewDiskIdRepairedBody", disk.Number, newId.Value, windows, repair.Output), title);
            }
            catch (Exception ex)
            {
                _log.Log($"Boot repair after the new disk ID failed for {windows}: {ex.Message}");
                _dialog.ShowWarning(
                    LocExtension.Format("NewDiskIdRepairFailed", disk.Number, newId.Value, windows, ex.Message), title);
            }
        }
        catch (Exception ex)
        {
            _log.Log($"New disk ID failed on Disk {disk.Number}: {ex.Message}");
            _dialog.ShowError(LocExtension.Format("NewDiskIdFailed", ex.Message), title);
            await LoadDisksAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ──────────────────────── Move Partition ────────────────────────

    private CancellationTokenSource? _moveCts;

    private bool _isMoving;
    /// <summary>A partition move is running: the busy panel shows its progress and a Cancel button.</summary>
    public bool IsMoving
    {
        get => _isMoving;
        private set
        {
            if (SetProperty(ref _isMoving, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    private string _moveProgressText = "";
    public string MoveProgressText
    {
        get => _moveProgressText;
        private set => SetProperty(ref _moveProgressText, value);
    }

    private double _moveProgressPercent = double.NaN;
    /// <summary>The percentage <see cref="MoveProgressText"/> reports, or NaN; screen readers hear it in steps.</summary>
    public double MoveProgressPercent
    {
        get => _moveProgressPercent;
        private set => SetProperty(ref _moveProgressPercent, value);
    }

    /// <summary>
    /// Where <paramref name="partition"/> can start: from the end of the partition before it (or 1 MB into the
    /// disk) to the last start that still ends before the next one (or 1 MB before the disk's end), in whole
    /// megabytes. Null when there's no free space on either side. The suggestion is the left edge when there's
    /// room before the partition, else the right edge. Core checks the exact table limits when the move is planned.
    /// </summary>
    internal static PartitionMoveRange? GetMoveRange(DiskInfo disk, IEnumerable<PartitionInfo> partitions, PartitionInfo partition)
    {
        const long mb = 1024 * 1024;
        var end = partition.Offset + partition.Size;
        // An MBR extended partition holds its logical ones, so it isn't a neighbor of a partition inside it.
        var others = partitions
            .Where(p => p.DiskNumber == partition.DiskNumber && p.Size > 0 && p.Offset != partition.Offset
                        && !(p.Offset <= partition.Offset && p.Offset + p.Size >= end))
            .ToList();
        var before = others.Where(p => p.Offset + p.Size <= partition.Offset).Select(p => p.Offset + p.Size).DefaultIfEmpty(mb).Max();
        var after = others.Where(p => p.Offset >= end).Select(p => p.Offset).DefaultIfEmpty(disk.Size / mb * mb - mb).Min();
        var min = (before + mb - 1) / mb * mb;
        var max = (after - partition.Size) / mb * mb;
        if (max < min || (min >= partition.Offset && max <= partition.Offset))
            return null;
        return new PartitionMoveRange(min, max, min < partition.Offset ? min : max);
    }

    /// <summary>The selected partition's move range, for the Move dialog.</summary>
    public PartitionMoveRange? GetSelectedMoveRange() =>
        SelectedDisk is { } disk && SelectedPartition is { } partition ? GetMoveRange(disk, Partitions, partition) : null;

    /// <summary>
    /// A move that a crash or Cancel stopped leaves its journal behind, and no other move can start on that disk
    /// until it's finished. Returns true when there is one (finished now, or left for later).
    /// </summary>
    public async Task<bool> OfferToFinishMoveAsync()
    {
        if (SelectedDisk is not { } disk) return false;
        PartitionMoveJournal? saved;
        try
        {
            saved = PartitionMoveRunner.JournalFor(disk.Number).Load();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _log.Log($"Couldn't read the partition move journal for Disk {disk.Number}: {ex.Message}");
            return false;
        }

        if (saved is null) return false;
        var title = LocExtension.Get("MoveTitle");
        if (_dialog.ConfirmWarning(LocExtension.Format("MoveFinishPrompt", disk.Number, saved.ChunksDone, saved.ChunkCount), title))
            await RunMoveAsync(disk, saved, title);
        return true;
    }

    public async Task ExecuteMoveAsync(PartitionInfo partition, long newOffset)
    {
        if (SelectedDisk is not { } disk) return;
        var title = LocExtension.Get("MoveTitle");
        if (!GuardBitLockerMutation(partition, LocExtension.Format("OpMovePartition", partition.PartitionNumber)))
            return;

        PartitionMoveJournal journal;
        try
        {
            journal = await PartitionMoveRunner.PlanAsync(disk, partition, newOffset, _wmiService);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception)
        {
            _log.Log($"Move of partition {partition.PartitionNumber} on Disk {disk.Number} refused: {ex.Message}");
            _dialog.ShowError(ex.Message, title);
            return;
        }

        var prompt = LocExtension.Format("MovePrompt", partition.PartitionNumber, partition.LetterDisplay, partition.SizeText,
            SizeUtil.Format(partition.Offset), SizeUtil.Format(newOffset), disk.ToIdentitySnapshot().ConfirmationSummary);
        if (journal.Overlaps)
            prompt += "\n\n" + LocExtension.Get("MoveOverlapNote");
        if (!_dialog.ConfirmDanger(prompt, title)) return;

        await RunMoveAsync(disk, journal, title);
    }

    private async Task RunMoveAsync(DiskInfo disk, PartitionMoveJournal journal, string title)
    {
        _moveCts?.Dispose();
        _moveCts = new CancellationTokenSource();
        var sectorSize = journal.SectorSize;
        var lastReport = System.Diagnostics.Stopwatch.StartNew();
        MoveProgressText = LocExtension.Get("MoveStarting");
        MoveProgressPercent = double.NaN;
        IsMoving = true;
        IsBusy = true;
        try
        {
            await PartitionMoveRunner.RunAsync(disk, journal, _wmiService, _backup, _processRunner, _log,
                (done, total) =>
                {
                    // Called after every chunk on the copy thread; a few updates a second are plenty.
                    if (done < total && lastReport.ElapsedMilliseconds < 250) return;
                    lastReport.Restart();
                    var percent = total > 0 ? 100.0 * done / total : 100;
                    _invokeOnUiThread(() =>
                    {
                        MoveProgressText = LocExtension.Format("MoveProgress", SizeUtil.Format(done * sectorSize),
                            SizeUtil.Format(total * sectorSize), percent.ToString("F1", CultureInfo.CurrentCulture));
                        MoveProgressPercent = percent;
                    });
                },
                _moveCts.Token);
            _dialog.ShowInfo(LocExtension.Format("MoveDone", disk.Number, SizeUtil.Format(journal.NewStartLba * sectorSize)), title);
        }
        catch (OperationCanceledException)
        {
            _log.Log($"Partition move on Disk {disk.Number} stopped between chunks.");
            _dialog.ShowWarning(LocExtension.Format(journal.Overlaps ? "MoveStoppedOverlap" : "MoveStopped", disk.Number), title);
        }
        catch (Exception ex)
        {
            _log.Log($"Partition move on Disk {disk.Number} failed: {ex.Message}");
            _dialog.ShowError(LocExtension.Format("MoveFailed", ex.Message, disk.Number), title);
        }
        finally
        {
            IsMoving = false;
            IsBusy = false;
            MoveProgressText = "";
            MoveProgressPercent = double.NaN;
            _moveCts.Dispose();
            _moveCts = null;
            await LoadPartitionsAsync();
        }
    }

    // ──────────────────────── Inline-confirmation Operations ────────────────────────

    private async Task ExecuteDeleteAsync()
    {
        if (SelectedPartition is null || SelectedDisk is null) return;

        var part = SelectedPartition;
        var diskNum = SelectedDisk.Number;
        var diskIdentity = SelectedDisk.ToIdentitySnapshot();
        if (!GuardStoragePool(LocExtension.Format("OpDeletePartition", part.PartitionNumber)))
            return;
        if (!await GuardRecoveryPartitionOperationAsync(part, "delete", "VerbDelete"))
            return;
        if (!GuardUnsupportedType(part, LocExtension.Format("OpDeletePartition", part.PartitionNumber)))
            return;

        var encryptionLine = string.IsNullOrWhiteSpace(part.EncryptionStatus)
            ? ""
            : LocExtension.Format("EncryptionLine", part.EncryptionStatus);

        if (part.IsCritical)
        {
            var flags = (part.IsBoot ? LocExtension.Get("PartitionFlagBoot") : "") +
                        (part.IsSystem ? LocExtension.Get("PartitionFlagSystem") : "");

            if (!_dialog.ConfirmDanger(
                LocExtension.Format("DeleteCriticalPrompt",
                    part.PartitionNumber, part.Type, flags, diskIdentity.ConfirmationSummary,
                    part.LetterDisplay, part.SizeText, encryptionLine),
                LocExtension.Get("DeleteCriticalTitle"))) return;
        }

        if (!ConfirmBitLockerDestructiveOperation(part, LocExtension.Format("OpDeletePartition", part.PartitionNumber)))
            return;

        if (!_dialog.ConfirmWarning(
            LocExtension.Format("ConfirmDeletePrompt",
                part.PartitionNumber, diskNum, diskIdentity.ConfirmationSummary,
                part.LetterDisplay, part.SizeText, encryptionLine),
            LocExtension.Get("ConfirmDeleteTitle"))) return;

        var partNum = part.PartitionNumber;
        var driveLetter = part.DriveLetter;

        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.Delete,
            Description = LocExtension.Format("QueueDescDelete", partNum, part.LetterDisplay, diskNum),
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("DiskTargetFallback", diskNum)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            RiskLevel = "Destructive",
            Execute = async () =>
            {
                await _backup.SaveSnapshotAsync(diskNum);
                using var volumeLock = driveLetter.HasValue
                    ? VolumeLockService.RequireLock(driveLetter.Value, _log)
                    : null;
                string script = $"""
                    select disk {diskNum}
                    select partition {partNum}
                    delete partition override
                    """;
                await _processRunner.RunDiskpartAsync(script, _log);
            }
        });

        _log.Log($"Queued: Delete partition {partNum} on Disk {diskNum}");
    }

    private async Task ExecuteExtendAsync()
    {
        if (SelectedPartition is null || SelectedDisk is null) return;

        var part = SelectedPartition;
        if (!await GuardRecoveryPartitionOperationAsync(part, "extend", "VerbExtend"))
            return;

        if (!GuardBitLockerMutation(part, LocExtension.Format("OpExtendPartition", part.PartitionNumber)))
            return;
        if (!GuardFilesystemCapability(FilesystemOperation.Extend, part.FileSystem, LocExtension.Format("OpExtendPartition", part.PartitionNumber)))
            return;

        // A Windows partition with Recovery right behind it can't grow until Recovery moves.
        if (part.DriveLetter is { } letter && NextPartitionOnDisk(part) is { } next && IsRecoveryPartition(next))
        {
            var supported = await _wmiService.GetPartitionSupportedSizeAsync(letter);
            if (supported.Max <= part.Size)
            {
                _dialog.ShowInfo(LocExtension.Format("ExtendBlockedByRecovery", part.LetterDisplay), LocExtension.Get("ConfirmExtendTitle"));
                return;
            }
        }

        // Warn about pagefile / system partitions
        var warnings = new List<string>();
        if (part.HasPagefile)
            warnings.Add(LocExtension.Get("ExtendWarningPagefile"));
        if (part.IsSystem)
            warnings.Add(LocExtension.Get("ExtendWarningSystem"));

        var msg = LocExtension.Format("ExtendPrompt",
            part.PartitionNumber, part.LetterDisplay, SelectedDisk.Number);
        if (warnings.Count > 0)
            msg += LocExtension.Format("ExtendWarningsHeading",
                string.Join("\n", warnings.Select(w => $"  - {w}")));

        if (!_dialog.Confirm(msg, LocExtension.Get("ConfirmExtendTitle"))) return;

        IsBusy = true;
        try
        {
            await _backup.SaveSnapshotAsync(SelectedDisk.Number);
            _log.Log($"Extending partition {part.PartitionNumber} on Disk {SelectedDisk.Number}...");
            using var volumeLock = part.DriveLetter.HasValue
                ? VolumeLockService.RequireLock(part.DriveLetter.Value, _log)
                : null;

            if (part.HasPagefile)
            {
                _log.Log("Pagefile detected on partition. Attempting extend with pagefile awareness...");

                // Use diskpart extend which may work even with pagefile
                string script = $"""
                    select disk {SelectedDisk.Number}
                    select partition {part.PartitionNumber}
                    extend
                    """;
                var output = await _processRunner.RunDiskpartAsync(script, _log);
                _log.Log($"Extend result: {output.Trim()}");
            }
            else if (part.DriveLetter.HasValue)
            {
                // Standard extend via PowerShell
                var sizeInfo = await _wmiService.GetPartitionSupportedSizeAsync(part.DriveLetter.Value);
                var extendCmd = $"Resize-Partition -DriveLetter '{part.DriveLetter}' -Size {sizeInfo.Max}";
                await _processRunner.RunPowerShellAsync(extendCmd, _log);
                _log.Log($"Extended {part.DriveLetter}: to {SizeUtil.Format(sizeInfo.Max)}.");
            }
            else
            {
                // No drive letter, use diskpart.
                string script = $"""
                    select disk {SelectedDisk.Number}
                    select partition {part.PartitionNumber}
                    extend
                    """;
                var output = await _processRunner.RunDiskpartAsync(script, _log);
                _log.Log($"Extend result: {output.Trim()}");
            }

            await LoadPartitionsAsync();
        }
        catch (Exception ex)
        {
            _log.Log($"Extend failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("ExtendFailed", ex.Message),
                LocExtension.Get("ExtendErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    public static bool IsRecoveryPartition(PartitionInfo partition) =>
        partition.Type.Equals("Recovery", StringComparison.OrdinalIgnoreCase);

    private PartitionInfo? NextPartitionOnDisk(PartitionInfo partition) =>
        Partitions
            .Where(p => p.DiskNumber == partition.DiskNumber && p.Offset > partition.Offset)
            .OrderBy(p => p.Offset)
            .FirstOrDefault();

    private static char RunningWindowsDrive() =>
        char.ToUpperInvariant(Environment.GetFolderPath(Environment.SpecialFolder.Windows)[0]);

    /// <summary>"Make room for Windows RE" and "Move Recovery to the end of the disk" on the selected Recovery partition.</summary>
    private async Task ExecuteWinReAsync(WinReAction action)
    {
        if (SelectedPartition is not { } recovery || SelectedDisk is not { } disk || !IsRecoveryPartition(recovery))
            return;

        var title = LocExtension.Get(action == WinReAction.MakeRoom ? "WinReMakeRoomTitle" : "WinReMoveTitle");
        if (WinReWorkflowService.CheckLayout(disk, Partitions.ToList(), recovery, RunningWindowsDrive(), out var checkedLayout) is { } refusal)
        {
            _log.Log($"Recovery partition {action} refused on Disk {disk.Number}: {refusal}");
            _dialog.ShowError(refusal, title);
            return;
        }

        var layout = checkedLayout!;
        var prompt = LocExtension.Format(
            action == WinReAction.MakeRoom ? "WinReMakeRoomPrompt" : "WinReMovePrompt",
            layout.WindowsDrive, recovery.PartitionNumber, disk.Number);
        if (!_dialog.Confirm(prompt, title)) return;

        IsBusy = true;
        try
        {
            await _backup.SaveSnapshotAsync(disk.Number);
            _log.Log($"Recovery partition {action}: Disk {disk.Number}, Windows partition {layout.Windows.PartitionNumber}, Recovery partition {recovery.PartitionNumber}.");
            var result = await WinReWorkflowService.RunAsync(action, layout, _processRunner, _log);
            await LoadPartitionsAsync();
            if (result.WinReOnRecoveryPartition)
                _dialog.ShowInfo(result.Summary(), title);
            else
                _dialog.ShowWarning(result.Summary(), title);
        }
        catch (Exception ex)
        {
            _log.Log($"Recovery partition {action} failed: {ex.Message}");
            _dialog.ShowError(LocExtension.Format("WinReFailed", ex.Message), title);
            await LoadPartitionsAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// <paramref name="operation"/> is the English verb for the activity log, which stays English because it
    /// travels in support bundles; <paramref name="operationKey"/> names the translated verb for the dialog.
    /// </summary>
    private async Task<bool> GuardRecoveryPartitionOperationAsync(
        PartitionInfo partition, string operation, string operationKey)
    {
        if (!IsRecoveryPartition(partition))
            return true;

        string reagentInfo;
        try
        {
            reagentInfo = (await _processRunner.RunExeAsync("reagentc", "/info", _log)).Trim();
            _log.Log($"reagentc /info before Recovery partition {operation}: {reagentInfo}");
        }
        catch (Exception ex)
        {
            _log.Log($"Unable to read Windows RE status: {ex.Message}");
            reagentInfo = LocExtension.Format("ReagentUnavailable", ex.Message);
        }

        _dialog.ShowError(
            LocExtension.Format("RecoveryGuardBody", LocExtension.Get(operationKey), reagentInfo),
            LocExtension.Get("RecoveryGuardTitle"));
        return false;
    }

    private PartitionInfo? FindPartitionByLetter(char letter)
    {
        letter = char.ToUpperInvariant(letter);
        return Partitions.FirstOrDefault(p => p.DriveLetter.HasValue && char.ToUpperInvariant(p.DriveLetter.Value) == letter);
    }

    private bool GuardStoragePool(string operation)
    {
        if (SelectedDisk is null || !SelectedDisk.IsPooled)
            return true;

        return _dialog.ConfirmDanger(
            LocExtension.Format("StoragePoolGuardBody",
                operation, SelectedDisk.ConfirmationSummary, SelectedDisk.StoragePoolName),
            LocExtension.Get("StoragePoolGuardTitle"));
    }

    /// <summary>Why ReFS isn't offered on the selected disk (a USB disk or memory card), or null when it is.</summary>
    public string? RefsBlockReason => FilesystemCapabilityService.GetRefsRemovableBlock(SelectedDisk?.BusType);

    private bool GuardFilesystemCapability(FilesystemOperation operation, string? fileSystem, string target)
    {
        var result = FilesystemCapabilityService.Evaluate(fileSystem, operation, SelectedDisk?.BusType);
        if (result.IsAllowed)
            return true;

        _log.Log($"{target} blocked by filesystem policy: {result.Reason}");
        _dialog.ShowError(result.Reason, LocExtension.Get("FilesystemUnsupportedTitle"));
        return false;
    }

    private bool GuardUnsupportedType(PartitionInfo? partition, string operation)
    {
        if (partition is null || !partition.IsUnsupportedType)
            return true;

        if (!_dialog.ConfirmDanger(
            LocExtension.Format("UnsupportedTypeBody",
                operation, partition.Type, partition.PartitionDisplay, partition.SizeText),
            LocExtension.Format("UnsupportedTypeTitle", partition.Type)))
        {
            _log.Log($"{operation} cancelled - unsupported partition type: {partition.Type}");
            return false;
        }

        return true;
    }

    private bool GuardBitLockerMutation(PartitionInfo? partition, string operation)
    {
        if (partition is null || !BitLockerPreflight.RequiresSuspensionForMutation(partition.EncryptionStatus))
            return true;

        _log.Log($"{operation} blocked by BitLocker state: {BitLockerPreflight.Describe(partition.EncryptionStatus)}");
        _dialog.ShowError(
            BitLockerPreflight.BuildMutationBlockedMessage(operation, partition.PartitionDisplay, partition.EncryptionStatus),
            LocExtension.Get("BitLockerActiveTitle"));
        return false;
    }

    private bool ConfirmBitLockerDestructiveOperation(PartitionInfo? partition, string operation)
    {
        if (partition is null || !BitLockerPreflight.IsProtected(partition.EncryptionStatus))
            return true;

        return _dialog.ConfirmDanger(
            BitLockerPreflight.BuildDestructiveConfirmation(
                operation,
                new[] { BitLockerPreflight.DescribePartitionTarget(partition) }),
            LocExtension.Get("BitLockerDataLossTitle"));
    }

    private async Task ExecuteSetActiveAsync()
    {
        if (SelectedPartition is null || SelectedDisk is null) return;

        var part = SelectedPartition;
        if (!_dialog.ConfirmWarning(
            LocExtension.Format("SetActivePrompt", part.PartitionNumber, SelectedDisk.Number),
            LocExtension.Get("ConfirmSetActiveTitle"))) return;

        IsBusy = true;
        try
        {
            _log.Log($"Setting partition {part.PartitionNumber} on Disk {SelectedDisk.Number} as active...");

            var cmd = $"Set-Partition -DiskNumber {SelectedDisk.Number} -PartitionNumber {part.PartitionNumber} -IsActive $true";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log);
            _log.Log($"Set active result: {result.Trim()}");
            await LoadPartitionsAsync();
        }
        catch (Exception ex)
        {
            _log.Log($"Set active failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format("SetActiveFailed", ex.Message),
                LocExtension.Get("SetActiveErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Queues clearing the Active flag on one MBR partition. MBR2GPT refuses a disk with more than one Active
    /// partition, and its validation names the one to clear. Queuing the same fix twice adds it once.
    /// </summary>
    public void QueueClearActive(int diskNum, int partNum)
    {
        var description = LocExtension.Format("QueueDescClearActive", partNum, diskNum);
        if (Queue.Pending.Any(op => op.Description == description))
            return;

        var diskIdentity = Disks.FirstOrDefault(d => d.Number == diskNum)?.ToIdentitySnapshot();
        Queue.Enqueue(new PendingOperation
        {
            Type = PendingOperationType.SetActive,
            Description = description,
            DiskTarget = DiskTargetText(diskIdentity, LocExtension.Format("DiskTargetFallback", diskNum)),
            DiskIdentity = diskIdentity,
            ValidateTarget = BuildTargetValidator(diskIdentity),
            Execute = async () =>
            {
                await _backup.SaveSnapshotAsync(diskNum);
                await _processRunner.RunPowerShellAsync(
                    $"Set-Partition -DiskNumber {diskNum} -PartitionNumber {partNum} -IsActive $false", _log);
            }
        });
        _log.Log($"Queued: clear Active on partition {partNum} of Disk {diskNum}.");
    }

    private async Task ExecuteHideToggleAsync()
    {
        if (SelectedPartition is null || SelectedDisk is null) return;

        var part = SelectedPartition;
        bool willHide = !part.IsHidden;
        string action = willHide ? "Hide" : "Unhide";

        // Separate keys per branch rather than a translated verb dropped into one sentence: word order and
        // capitalisation for "hide" and "unhide" do not line up across the shipped languages.
        if (!_dialog.Confirm(
            LocExtension.Format(willHide ? "HidePartitionPrompt" : "UnhidePartitionPrompt",
                part.PartitionNumber, part.LetterDisplay, SelectedDisk.Number),
            LocExtension.Get(willHide ? "ConfirmHideTitle" : "ConfirmUnhideTitle"))) return;

        IsBusy = true;
        try
        {
            _log.Log($"{action} partition {part.PartitionNumber} on Disk {SelectedDisk.Number}...");

            var cmd = $"Set-Partition -DiskNumber {SelectedDisk.Number} -PartitionNumber {part.PartitionNumber} -IsHidden ${willHide.ToString().ToLower()}";
            var result = await _processRunner.RunPowerShellAsync(cmd, _log);
            _log.Log($"{action} result: {result.Trim()}");
            await LoadPartitionsAsync();
        }
        catch (Exception ex)
        {
            _log.Log($"{action} failed: {ex.Message}");
            _dialog.ShowError(
                LocExtension.Format(willHide ? "HidePartitionFailed" : "UnhidePartitionFailed", ex.Message),
                LocExtension.Get(willHide ? "HideErrorTitle" : "UnhideErrorTitle"));
        }
        finally
        {
            IsBusy = false;
        }
    }
}

/// <summary>Where a partition can start, in bytes from the start of its disk, in whole megabytes.</summary>
public readonly record struct PartitionMoveRange(long MinOffset, long MaxOffset, long SuggestedOffset);
