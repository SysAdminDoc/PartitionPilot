using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace PartitionPilot;

public class DiskHealthViewModel : ViewModelBase, IDisposable
{
    private readonly IWmiDiskService _wmiService;
    private readonly IProcessRunner _runner;
    private readonly ActivityLog _log;
    private readonly IDialogService? _dialog;
    private readonly Dictionary<string, double> _simulatedRatedTbw = new();
    private readonly SmartHistoryService _history = new();
    private readonly TemperatureMonitorService _tempMonitor;
    private readonly DiskPerfCounterService _perfCounters = new();
    private CancellationTokenSource? _healthCts;
    private bool _disposed;

    public ObservableCollection<PhysicalDiskInfo> PhysicalDisks { get; } = new();
    public ObservableCollection<AlignmentInfo> AlignmentEntries { get; } = new();
    public ObservableCollection<TemperatureAlert> TemperatureAlerts { get; } = new();

    /// <summary>
    /// The alignment, temperature alert and trend rows show text that Core builds in the interface language,
    /// and a ListView reads it once per row. Adding the rows again makes each table read it in the language just
    /// picked. The rest of the tab (health banner, reason, NVMe warnings, SMART advisories and attributes, the
    /// selected disk's health and media type) is built in getters, so one all-properties change makes every
    /// binding read it again.
    /// </summary>
    public void RefreshLocalizedText()
    {
        Redraw(AlignmentEntries);
        Redraw(TemperatureAlerts);
        Redraw(Trends);
        OnPropertyChanged(string.Empty);
    }

    private static void Redraw<T>(ObservableCollection<T> rows)
    {
        var copy = rows.ToList();
        rows.Clear();
        foreach (var row in copy)
            rows.Add(row);
    }

    private PhysicalDiskInfo? _selectedDisk;
    public PhysicalDiskInfo? SelectedDisk
    {
        get => _selectedDisk;
        set
        {
            if (_disposed) return;

            if (SetProperty(ref _selectedDisk, value))
            {
                OnPropertyChanged(nameof(DiskSizeText));
                OnPropertyChanged(nameof(SectorSizeText));
                LoadRatedTbw();
                OnPropertyChanged(nameof(RatedTbwTB));
                _healthCts?.Cancel();
                _healthCts?.Dispose();
                _healthCts = new CancellationTokenSource();
                OnPropertyChanged(nameof(CanRunSmartSelfTest));
                _ = RefreshSmartSelfTestCapabilityAsync(_healthCts.Token);
                _ = LoadHealthDataAsync(_healthCts.Token);
            }
        }
    }

    private SmartData? _smart;
    public SmartData? Smart
    {
        get => _smart;
        set
        {
            if (SetProperty(ref _smart, value))
            {
                OnPropertyChanged(nameof(HasSmartData));
                OnPropertyChanged(nameof(TemperatureText));
                OnPropertyChanged(nameof(WearText));
                OnPropertyChanged(nameof(PowerOnText));
                OnPropertyChanged(nameof(ReadErrorsText));
                OnPropertyChanged(nameof(WriteErrorsText));
                OnPropertyChanged(nameof(ReadLatencyText));
                OnPropertyChanged(nameof(WriteLatencyText));
                OnPropertyChanged(nameof(ReallocatedSectorsText));
                OnPropertyChanged(nameof(PendingSectorsText));
                OnPropertyChanged(nameof(PowerCycleText));
                OnPropertyChanged(nameof(TotalWrittenText));
                OnPropertyChanged(nameof(TotalReadText));
                OnPropertyChanged(nameof(NvmeAvailableSpareText));
                OnPropertyChanged(nameof(NvmeMediaErrorsText));
                OnPropertyChanged(nameof(NvmeUnsafeShutdownsText));
                OnPropertyChanged(nameof(NvmeControllerBusyText));
                OnPropertyChanged(nameof(NvmeErrorLogText));
                OnPropertyChanged(nameof(NvmeCriticalWarningText));
                OnPropertyChanged(nameof(IsNvmeDrive));
                OnPropertyChanged(nameof(HasEnduranceData));
                OnPropertyChanged(nameof(EnduranceText));
                OnPropertyChanged(nameof(EndurancePercent));
                OnPropertyChanged(nameof(HasExtendedSmartData));
                OnPropertyChanged(nameof(SmartAttributes));
                OnPropertyChanged(nameof(HasSmartAdvisories));
                OnPropertyChanged(nameof(SmartAdvisories));
                OnPropertyChanged(nameof(SmartMetadataVersionText));
                OnPropertyChanged(nameof(HealthLevel));
                OnPropertyChanged(nameof(HealthStatusText));
                OnPropertyChanged(nameof(HealthReasonText));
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
            {
                OnPropertyChanged(nameof(CanRunSmartSelfTest));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    // ──────────────────────── Display Properties ────────────────────────

    public bool HasSmartData => Smart is not null;

    public string DiskSizeText => SelectedDisk is not null ? SizeUtil.Format(SelectedDisk.Size) : "";

    public string SectorSizeText => SelectedDisk is not null
        ? LocExtension.Format("HealthSectorSizes", SelectedDisk.LogicalSectorSize, SelectedDisk.PhysicalSectorSize)
        : "";

    public string TemperatureText => Smart?.Temperature is not null
        ? LocExtension.Format("HealthTemperatureC", Smart.Temperature)
        : LocExtension.Get("NotAvailable");

    public string WearText => Smart?.Wear is not null
        ? LocExtension.Format("HealthWearUsed", Smart.Wear)
        : LocExtension.Get("NotAvailable");

    public string PowerOnText => Smart?.PowerOnHours is not null
        ? LocExtension.Format("HealthPowerOnHours", Smart.PowerOnHours.Value.ToString("N0", CultureInfo.CurrentCulture))
        : LocExtension.Get("NotAvailable");

    public string ReadErrorsText
    {
        get
        {
            if (Smart?.ReadErrorsTotal is null) return LocExtension.Get("NotAvailable");
            var corrected = Smart.ReadErrorsCorrected?.ToString() ?? "?";
            return LocExtension.Format("HealthErrorsTotal", Smart.ReadErrorsTotal, corrected);
        }
    }

    public string WriteErrorsText
    {
        get
        {
            if (Smart?.WriteErrorsTotal is null) return LocExtension.Get("NotAvailable");
            var corrected = Smart.WriteErrorsCorrected?.ToString() ?? "?";
            return LocExtension.Format("HealthErrorsTotal", Smart.WriteErrorsTotal, corrected);
        }
    }

    public string ReadLatencyText => Smart?.ReadLatencyMax is not null
        ? LocExtension.Format("HealthMilliseconds", Smart.ReadLatencyMax)
        : LocExtension.Get("NotAvailable");

    public string WriteLatencyText => Smart?.WriteLatencyMax is not null
        ? LocExtension.Format("HealthMilliseconds", Smart.WriteLatencyMax)
        : LocExtension.Get("NotAvailable");

    public string ReallocatedSectorsText => Smart?.ReallocatedSectors is not null ? Smart.ReallocatedSectors.Value.ToString("N0", CultureInfo.CurrentCulture) : LocExtension.Get("NotAvailable");

    public string PendingSectorsText => Smart?.PendingSectors is not null ? Smart.PendingSectors.Value.ToString("N0", CultureInfo.CurrentCulture) : LocExtension.Get("NotAvailable");

    public string PowerCycleText => Smart?.PowerCycleCount is not null ? Smart.PowerCycleCount.Value.ToString("N0", CultureInfo.CurrentCulture) : LocExtension.Get("NotAvailable");

    public string TotalWrittenText => Smart?.TotalBytesWritten is not null ? SizeUtil.Format(Smart.TotalBytesWritten.Value) : LocExtension.Get("NotAvailable");

    public string TotalReadText => Smart?.TotalBytesRead is not null ? SizeUtil.Format(Smart.TotalBytesRead.Value) : LocExtension.Get("NotAvailable");

    public string NvmeAvailableSpareText => Smart?.NvmeAvailableSpare is not null
        ? LocExtension.Format("HealthPercentValue", Smart.NvmeAvailableSpare)
        : LocExtension.Get("NotAvailable");

    public string NvmeMediaErrorsText => Smart?.NvmeMediaErrors is not null ? Smart.NvmeMediaErrors.Value.ToString("N0", CultureInfo.CurrentCulture) : LocExtension.Get("NotAvailable");

    public string NvmeUnsafeShutdownsText => Smart?.NvmeUnsafeShutdowns is not null ? Smart.NvmeUnsafeShutdowns.Value.ToString("N0", CultureInfo.CurrentCulture) : LocExtension.Get("NotAvailable");

    public string NvmeControllerBusyText => Smart?.NvmeControllerBusyMinutes is not null
        ? LocExtension.Format("HealthMinutes", Smart.NvmeControllerBusyMinutes.Value.ToString("N0", CultureInfo.CurrentCulture))
        : LocExtension.Get("NotAvailable");

    public string NvmeErrorLogText => Smart?.NvmeErrorLogEntries is not null ? Smart.NvmeErrorLogEntries.Value.ToString("N0", CultureInfo.CurrentCulture) : LocExtension.Get("NotAvailable");

    public string NvmeCriticalWarningText
    {
        get
        {
            var flags = Smart?.CriticalWarningFlagsDisplay ?? new();
            return flags.Count > 0 ? string.Join(", ", flags) : LocExtension.Get("CriticalWarningNone");
        }
    }

    public bool IsNvmeDrive => SelectedDisk?.BusType == "NVMe";

    public string EnduranceText
    {
        get
        {
            if (Smart?.TotalBytesWritten is null) return "";
            var writtenTB = Smart.TotalBytesWritten.Value / (1024.0 * 1024 * 1024 * 1024);
            if (RatedTbwTB <= 0)
                return LocExtension.Format("EnduranceUnrated",
                    writtenTB.ToString("F1", CultureInfo.CurrentCulture));

            var pct = writtenTB / RatedTbwTB * 100;
            return LocExtension.Format("EnduranceRated",
                writtenTB.ToString("F1", CultureInfo.CurrentCulture),
                RatedTbwTB.ToString("F0", CultureInfo.CurrentCulture),
                pct.ToString("F1", CultureInfo.CurrentCulture));
        }
    }

    public double EndurancePercent
    {
        get
        {
            if (Smart?.TotalBytesWritten is null || RatedTbwTB <= 0) return 0;
            var writtenTB = Smart.TotalBytesWritten.Value / (1024.0 * 1024 * 1024 * 1024);
            return Math.Min(100, writtenTB / RatedTbwTB * 100);
        }
    }

    private double _ratedTbwTB;
    public double RatedTbwTB
    {
        get => _ratedTbwTB;
        set
        {
            if (SetProperty(ref _ratedTbwTB, value))
            {
                OnPropertyChanged(nameof(EnduranceText));
                OnPropertyChanged(nameof(EndurancePercent));
                SaveRatedTbw();
            }
        }
    }

    public bool HasEnduranceData => Smart?.TotalBytesWritten is not null;

    private void LoadRatedTbw()
    {
        if (SelectedDisk is null) return;
        // Simulated disks share their numbers with real ones, so the saved rating belongs to a real disk.
        if (SimulationGuard.IsActive)
        {
            _ratedTbwTB = _simulatedRatedTbw.GetValueOrDefault(SelectedDisk.DeviceId);
            return;
        }

        var path = GetRatedTbwPath(SelectedDisk.DeviceId);
        if (File.Exists(path) && double.TryParse(File.ReadAllText(path).Trim(), out var val))
            _ratedTbwTB = val;
        else
            _ratedTbwTB = 0;
    }

    private void SaveRatedTbw()
    {
        if (SelectedDisk is null) return;
        if (SimulationGuard.IsActive)
        {
            _simulatedRatedTbw[SelectedDisk.DeviceId] = _ratedTbwTB;
            return;
        }

        var path = GetRatedTbwPath(SelectedDisk.DeviceId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, _ratedTbwTB.ToString("F0"));
    }

    internal static string GetRatedTbwPath(string deviceId, string? exeDirectory = null)
    {
        var safeId = string.Concat(deviceId.Where(char.IsLetterOrDigit));
        return Path.Combine(AppDataPaths.PathFor("settings", exeDirectory), $"tbw_disk{safeId}.txt");
    }

    internal static string ReportDirectory(string? exeDirectory = null) => AppDataPaths.Folder("reports", exeDirectory);

    public bool HasExtendedSmartData => Smart?.AllAttributes.Count > 0;

    // A new list each read, so the all-properties change after a language switch redraws the rows.
    public IReadOnlyList<SmartAttribute> SmartAttributes => Smart?.AllAttributes.ToList() ?? new List<SmartAttribute>();

    public bool HasSmartAdvisories => Smart?.Advisories.Count > 0;

    public IReadOnlyList<SmartAdvisory> SmartAdvisories => Smart?.Advisories ?? new List<SmartAdvisory>();

    public string SmartMetadataVersionText => Smart is null ? "" : LocExtension.Format("SmartMetadataVersion", Smart.MetadataVersion);

    public ObservableCollection<SmartTrend> Trends { get; } = new();
    public bool HasTrends => Trends.Count > 0;

    private int _historyCount;
    public int HistoryCount
    {
        get => _historyCount;
        set => SetProperty(ref _historyCount, value);
    }

    public string HistoryCountText => HistoryCount switch
    {
        0 => LocExtension.Get("HistoryNone"),
        1 => LocExtension.Get("HistoryOne"),
        _ => LocExtension.Format("HistoryMany", HistoryCount)
    };

    /// <summary>The health level as data, for the banner colors. <see cref="HealthStatusText"/> is translated, so it can't drive a trigger.</summary>
    public HealthStatus HealthLevel => Smart?.Health ?? HealthStatus.Unknown;

    public string HealthStatusText => Smart?.Health switch
    {
        HealthStatus.Good => LocExtension.Get("Good"),
        HealthStatus.Warning => LocExtension.Get("Warning"),
        HealthStatus.Critical => LocExtension.Get("Critical"),
        _ => LocExtension.Get("Unknown")
    };

    public string HealthReasonText => Smart?.HealthReasonDisplay ?? LocExtension.Get("NoSmartData");

    private bool _isMonitoring;
    public bool IsMonitoring
    {
        get => _isMonitoring;
        set
        {
            if (SetProperty(ref _isMonitoring, value))
            {
                OnPropertyChanged(nameof(MonitorButtonText));
                OnPropertyChanged(nameof(HasTemperatureAlerts));
            }
        }
    }

    public string MonitorButtonText => IsMonitoring ? LocExtension.Get("StopMonitoring") : LocExtension.Get("StartMonitoring");
    public bool HasTemperatureAlerts => TemperatureAlerts.Count > 0;

    private string _liveTemperatureText = "";
    public string LiveTemperatureText
    {
        get => _liveTemperatureText;
        set => SetProperty(ref _liveTemperatureText, value);
    }

    public ICommand RefreshCommand { get; }
    public ICommand ToggleMonitorCommand { get; }
    public ICommand RunShortTestCommand { get; }
    public ICommand RunExtendedTestCommand { get; }
    public ICommand ExportReportCommand { get; }
    public ICommand TogglePerfCountersCommand { get; }

    private bool _isPerfMonitoring;
    public bool IsPerfMonitoring
    {
        get => _isPerfMonitoring;
        set
        {
            if (SetProperty(ref _isPerfMonitoring, value))
                OnPropertyChanged(nameof(PerfButtonText));
        }
    }

    public string PerfButtonText => IsPerfMonitoring ? LocExtension.Get("StopIoMonitor") : LocExtension.Get("StartIoMonitor");

    private string _perfText = "";
    public string PerfText
    {
        get => _perfText;
        set => SetProperty(ref _perfText, value);
    }

    public bool HasPerfData => !string.IsNullOrEmpty(PerfText);

    private string _selfTestStatus = "";
    public string SelfTestStatus
    {
        get => _selfTestStatus;
        set => SetProperty(ref _selfTestStatus, value);
    }

    private SmartctlCapability _smartSelfTestCapability = new()
    {
        CanRunSelfTest = false,
        Status = "NotChecked",
        Detail = LocExtension.Get("SelfTestSelectDisk")
    };

    public SmartctlCapability SmartSelfTestCapability
    {
        get => _smartSelfTestCapability;
        private set
        {
            if (SetProperty(ref _smartSelfTestCapability, value))
            {
                OnPropertyChanged(nameof(CanRunSmartSelfTest));
                OnPropertyChanged(nameof(SmartSelfTestSupportText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool CanRunSmartSelfTest => SelectedDisk is not null && SmartSelfTestCapability.CanRunSelfTest && !IsBusy;

    public string SmartSelfTestSupportText
    {
        get
        {
            var detail = SmartSelfTestCapability.Detail;
            if (!string.IsNullOrWhiteSpace(SmartSelfTestCapability.Remediation) &&
                !SmartSelfTestCapability.CanRunSelfTest)
                detail = $"{detail} {SmartSelfTestCapability.Remediation}".Trim();
            return string.IsNullOrWhiteSpace(detail) ? LocExtension.Get("SelfTestSupportUnchecked") : detail;
        }
    }

    public DiskHealthViewModel(IWmiDiskService wmiService, IProcessRunner runner, ActivityLog log, IDialogService? dialog = null)
    {
        _wmiService = wmiService;
        _runner = runner;
        _log = log;
        _dialog = dialog;
        _tempMonitor = new TemperatureMonitorService(wmiService, log);

        _tempMonitor.AlertRaised += OnTemperatureAlert;
        _tempMonitor.TemperaturesUpdated += OnTemperaturesUpdated;

        RefreshCommand = new AsyncRelayCommand(_ => RefreshAsync());
        ToggleMonitorCommand = new WpfRelayCommand(_ => ToggleMonitoring());
        RunShortTestCommand = new AsyncRelayCommand(_ => RunSelfTestAsync(SmartTestType.Short),
            _ => CanRunSmartSelfTest);
        RunExtendedTestCommand = new AsyncRelayCommand(_ => RunSelfTestAsync(SmartTestType.Extended),
            _ => CanRunSmartSelfTest);
        ExportReportCommand = new AsyncRelayCommand(_ => ExportReportAsync(),
            _ => SelectedDisk is not null && Smart is not null);
        TogglePerfCountersCommand = new WpfRelayCommand(_ => TogglePerfCounters());

        _perfCounters.Updated += OnPerfUpdated;
    }

    private void TogglePerfCounters()
    {
        if (IsPerfMonitoring)
        {
            _perfCounters.Stop();
            IsPerfMonitoring = false;
            PerfText = "";
            OnPropertyChanged(nameof(HasPerfData));
            _log.Log("Disk I/O monitoring stopped.");
        }
        else
        {
            var diskNums = PhysicalDisks.Select(d => int.TryParse(d.DeviceId, out var n) ? n : -1).Where(n => n >= 0);
            _perfCounters.Start(diskNums);
            IsPerfMonitoring = true;
            OnPropertyChanged(nameof(HasPerfData));
            _log.Log("Disk I/O monitoring started.");
        }
    }

    private void OnPerfUpdated(List<DiskPerfSnapshot> snapshots)
    {
        if (_disposed) return;

        var sb = new System.Text.StringBuilder();
        foreach (var s in snapshots)
        {
            sb.AppendLine(LocExtension.Format("PerfLine",
                s.DiskNumber,
                s.ReadMBps.ToString("F1", CultureInfo.CurrentCulture),
                s.ReadIOPS.ToString("F0", CultureInfo.CurrentCulture),
                s.WriteMBps.ToString("F1", CultureInfo.CurrentCulture),
                s.WriteIOPS.ToString("F0", CultureInfo.CurrentCulture),
                s.QueueLength.ToString("F1", CultureInfo.CurrentCulture),
                s.AvgReadLatencyMs.ToString("F1", CultureInfo.CurrentCulture),
                s.AvgWriteLatencyMs.ToString("F1", CultureInfo.CurrentCulture)));
        }
        Application.Current?.Dispatcher?.BeginInvoke(() =>
        {
            if (_disposed) return;
            PerfText = sb.ToString().TrimEnd();
            OnPropertyChanged(nameof(HasPerfData));
        });
    }

    internal async Task ExportReportAsync()
    {
        if (SelectedDisk is null || Smart is null) return;

        // The report would pair made-up readings with the history of the real disk that has the same number,
        // land in the real reports folder and open a browser.
        if (SimulationGuard.IsActive)
        {
            _log.Log("SMART report export refused: simulated session.");
            _dialog?.ShowError(CoreStrings.Get("SimulationRefused"), LocExtension.Get("Xaml_ExportReport"));
            return;
        }

        var deviceId = SelectedDisk.DeviceId;
        var readings = await _history.GetHistoryAsync(deviceId);
        var trends = SmartHistoryService.AnalyzeTrends(readings);
        var alignments = await _wmiService.GetAlignmentAuditAsync();

        var html = SmartHistoryService.FormatHtmlReport(SelectedDisk, Smart, readings, trends, alignments);

        var path = Path.Combine(ReportDirectory(), $"smart_report_disk{deviceId}_{DateTimeOffset.Now:yyyyMMdd_HHmmss}.html");
        await File.WriteAllTextAsync(path, html);

        _log.Log($"SMART report exported to: {path}");

        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { }
    }

    private async Task RunSelfTestAsync(SmartTestType testType)
    {
        var selectedDisk = SelectedDisk;
        if (selectedDisk is null) return;
        if (!SmartSelfTestCapability.CanRunSelfTest)
        {
            SelfTestStatus = SmartSelfTestSupportText;
            return;
        }

        IsBusy = true;
        SelfTestStatus = LocExtension.Format("SelfTestStarting", testType);

        try
        {
            var result = await SmartTestService.StartTestAsync(selectedDisk, testType, _runner, _log);
            SelfTestStatus = result.Started
                ? LocExtension.Format("SelfTestStarted", testType, result.EstimatedDuration ?? "")
                : result.Message;
        }
        catch (Exception ex)
        {
            SelfTestStatus = LocExtension.Format("SelfTestFailedStatus", ex.Message);
            _log.Log($"SMART self-test error: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RefreshAsync()
    {
        await LoadPhysicalDisksAsync();
        await RefreshSmartSelfTestCapabilityAsync(CancellationToken.None);
        await LoadHealthDataAsync(CancellationToken.None);
    }

    private async Task RefreshSmartSelfTestCapabilityAsync(CancellationToken ct)
    {
        var selectedDisk = SelectedDisk;
        if (selectedDisk is null)
        {
            SmartSelfTestCapability = new SmartctlCapability
            {
                CanRunSelfTest = false,
                Status = "NoDisk",
                Detail = LocExtension.Get("SelfTestNoDisk")
            };
            return;
        }

        if (_wmiService is SimulatedDiskService)
        {
            SmartSelfTestCapability = new SmartctlCapability
            {
                CanRunSelfTest = true,
                Status = "Simulated",
                Detail = LocExtension.Get("SelfTestSimulationReady")
            };
            return;
        }

        SmartSelfTestCapability = new SmartctlCapability
        {
            CanRunSelfTest = false,
            Status = "Checking",
            Detail = LocExtension.Get("SelfTestChecking")
        };

        try
        {
            var capability = await SmartTestService.GetSelfTestCapabilityAsync(selectedDisk, _runner, _log);
            ct.ThrowIfCancellationRequested();
            if (SelectedDisk?.DeviceId == selectedDisk.DeviceId)
                SmartSelfTestCapability = capability;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            SmartSelfTestCapability = new SmartctlCapability
            {
                CanRunSelfTest = false,
                Status = "Error",
                Detail = LocExtension.Format("SelfTestCheckFailed", ex.Message),
                Remediation = LocExtension.Get("SelfTestCheckRemediation")
            };
        }
    }

    private async Task LoadPhysicalDisksAsync()
    {
        IsBusy = true;
        try
        {
            _log.Log("Loading physical disk information...");
            var disks = await _wmiService.GetPhysicalDisksAsync();

            Application.Current.Dispatcher.Invoke(() =>
            {
                PhysicalDisks.Clear();
                foreach (var d in disks)
                    PhysicalDisks.Add(d);
            });

            _log.Log($"Found {disks.Count} physical disk(s).");

            if (PhysicalDisks.Count > 0 && SelectedDisk is null)
                SelectedDisk = PhysicalDisks[0];
        }
        catch (Exception ex)
        {
            _log.Log($"Error loading physical disks: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadHealthDataAsync(CancellationToken ct)
    {
        if (SelectedDisk is null) return;

        IsBusy = true;
        try
        {
            _log.Log($"Loading health data for {SelectedDisk.FriendlyName}...");

            var smartData = await _wmiService.GetSmartDataAsync(SelectedDisk.DeviceId);
            ct.ThrowIfCancellationRequested();
            Smart = smartData;

            if (smartData is not null)
            {
                _log.Log($"SMART data loaded — Temperature: {smartData.Temperature?.ToString() ?? "N/A"}C, " +
                          $"Wear: {smartData.Wear?.ToString() ?? "N/A"}%, " +
                          $"Power-on hours: {smartData.PowerOnHours?.ToString() ?? "N/A"}");

                await _history.RecordAsync(SelectedDisk.DeviceId, smartData);
                var readings = await _history.GetHistoryAsync(SelectedDisk.DeviceId);
                var trends = SmartHistoryService.AnalyzeTrends(readings);

                Application.Current.Dispatcher.Invoke(() =>
                {
                    Trends.Clear();
                    foreach (var t in trends)
                        Trends.Add(t);
                });
                HistoryCount = readings.Count;
                OnPropertyChanged(nameof(HasTrends));
                OnPropertyChanged(nameof(HistoryCountText));

                if (trends.Count > 0)
                    _log.Log($"SMART trends: {trends.Count} alert(s) — {string.Join("; ", trends.Select(t => t.Message))}");
            }
            else
            {
                _log.Log("No SMART data available for this disk.");
                Application.Current.Dispatcher.Invoke(() => Trends.Clear());
                HistoryCount = 0;
                OnPropertyChanged(nameof(HasTrends));
                OnPropertyChanged(nameof(HistoryCountText));
            }

            _log.Log("Running partition alignment audit...");
            var alignments = await _wmiService.GetAlignmentAuditAsync();
            ct.ThrowIfCancellationRequested();

            Application.Current.Dispatcher.Invoke(() =>
            {
                AlignmentEntries.Clear();
                foreach (var a in alignments)
                    AlignmentEntries.Add(a);
            });

            int misaligned = alignments.Count(a => !a.IsAligned);
            if (misaligned > 0)
                _log.Log($"Alignment audit: {misaligned} misaligned partition(s) detected.");
            else
                _log.Log($"Alignment audit: all {alignments.Count} partition(s) are properly aligned.");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Log($"Error loading health data: {ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ToggleMonitoring()
    {
        if (IsMonitoring)
        {
            _tempMonitor.Stop();
            IsMonitoring = false;
            LiveTemperatureText = "";
        }
        else
        {
            _tempMonitor.Start(TimeSpan.FromSeconds(30));
            IsMonitoring = true;
        }
    }

    private void OnTemperatureAlert(object? sender, TemperatureAlert alert)
    {
        if (_disposed) return;

        Application.Current?.Dispatcher?.BeginInvoke(() =>
        {
            if (_disposed) return;
            TemperatureAlerts.Insert(0, alert);
            if (TemperatureAlerts.Count > 50)
                TemperatureAlerts.RemoveAt(TemperatureAlerts.Count - 1);
            OnPropertyChanged(nameof(HasTemperatureAlerts));
        });
    }

    private void OnTemperaturesUpdated(object? sender, Dictionary<string, int> temps)
    {
        if (_disposed || temps.Count == 0) return;
        var parts = temps.Select(kv => LocExtension.Format("LiveTempEntry", kv.Key, kv.Value));
        var text = string.Join("  |  ", parts);
        Application.Current?.Dispatcher?.BeginInvoke(() =>
        {
            if (!_disposed)
                LiveTemperatureText = text;
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _healthCts?.Cancel();
        _healthCts?.Dispose();
        _healthCts = null;

        _tempMonitor.AlertRaised -= OnTemperatureAlert;
        _tempMonitor.TemperaturesUpdated -= OnTemperaturesUpdated;
        _tempMonitor.Stop();

        _perfCounters.Updated -= OnPerfUpdated;
        _perfCounters.Dispose();

        IsMonitoring = false;
        IsPerfMonitoring = false;
        GC.SuppressFinalize(this);
    }
}
