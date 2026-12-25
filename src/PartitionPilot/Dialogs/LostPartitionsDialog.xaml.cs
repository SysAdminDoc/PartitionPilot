using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace PartitionPilot.Dialogs;

/// <summary>
/// Scans a disk read-only for volumes whose partition entry is gone, shows the names in a find's root folder, and
/// hands back the one to restore. Nothing here writes to the disk; the restore is queued by the caller.
/// </summary>
public partial class LostPartitionsDialog : Window
{
    private readonly DiskInfo _disk;
    private readonly IReadOnlyList<PartitionInfo> _partitions;
    private readonly IActivityLog _log;
    private CancellationTokenSource? _scan;
    private int _listingVersion;

    public CandidatePartition? ChosenCandidate { get; private set; }

    public sealed class Row(CandidatePartition candidate, string? blocked)
    {
        public CandidatePartition Candidate { get; } = candidate;

        /// <summary>Why it can't go back in the table, or null when it can.</summary>
        public string? Blocked { get; } = blocked;

        public string State => Blocked ?? LocExtension.Get("LostStateRestorable");
    }

    private readonly Func<CandidatePartition, RootFolderListing> _listRootFolder;

    /// <param name="listRootFolder">Reads a find's root folder. Defaults to reading the disk.</param>
    public LostPartitionsDialog(DiskInfo disk, IReadOnlyList<PartitionInfo> partitions, IActivityLog log,
        Func<CandidatePartition, RootFolderListing>? listRootFolder = null)
    {
        _disk = disk;
        _partitions = partitions;
        _log = log;
        _listRootFolder = listRootFolder ?? (candidate => RootFolderReader.List(disk.Number, candidate));
        InitializeComponent();
        TitleText.Text = LocExtension.Format("LostTitle", disk.Number, disk.Model, SizeUtil.Format(disk.Size));
        StatusText.Text = HasDeepResumeState()
            ? LocExtension.Get("LostDeepCarriesOn")
            : LocExtension.Get("LostReady");
    }

    private bool HasDeepResumeState()
    {
        try
        {
            return File.Exists(PartitionRecoveryScanner.GetDefaultResumeStatePath(_disk.Number));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async void OnScan(object sender, RoutedEventArgs e)
    {
        _scan = new CancellationTokenSource();
        var deep = ModeCombo.SelectedIndex == 1;
        SetScanning(true);
        CandidateList.ItemsSource = null;
        FileList.ItemsSource = null;
        RestoreNote.Text = "";
        ScanProgress.Value = 0;
        StatusText.Text = LocExtension.Get(deep ? "LostScanningDeep" : "LostScanningQuick");
        var progress = new Progress<double>(percent =>
        {
            ScanProgress.Value = percent;
            StatusText.Text = LocExtension.Format("LostScanProgress", percent.ToString("F1", CultureInfo.CurrentCulture));
        });
        try
        {
            var options = new RecoveryScanOptions { Mode = deep ? RecoveryScanMode.Deep : RecoveryScanMode.Fast };
            var result = await PartitionRecoveryScanner.ScanAsync(_disk.Number, _disk.Size, _log, options, progress, _scan.Token);
            ShowScanResult(result, deep);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = LocExtension.Get(deep ? "LostScanStoppedDeep" : "LostScanStopped");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Log($"Lost-partition scan of Disk {_disk.Number} failed: {ex.Message}");
            StatusText.Text = LocExtension.Format("LostScanFailed", ex.Message);
        }
        finally
        {
            _scan.Dispose();
            _scan = null;
            SetScanning(false);
        }
    }

    /// <summary>Lists a finished scan's finds, each with whether it can go back in the table, and selects the first.</summary>
    public void ShowScanResult(RecoveryScanResult result, bool deep)
    {
        var rows = result.Candidates
            .OrderBy(candidate => candidate.Offset)
            .Select(candidate => new Row(candidate, LostPartitionRestore.Check(candidate, _disk, _partitions)))
            .ToList();
        CandidateList.ItemsSource = rows;
        ScanProgress.Value = result.IsComplete ? 100 : result.CoveragePercent;
        StatusText.Text = !result.IsComplete
            ? LocExtension.Format("LostScanPartial", rows.Count, SizeUtil.Format(result.LastScannedOffset))
            : rows.Count == 0
                ? LocExtension.Get(deep ? "LostScanNothingDeep" : "LostScanNothingQuick")
                : LocExtension.Format("LostScanFound", rows.Count);
        if (rows.Count > 0)
            CandidateList.SelectedIndex = 0;
    }

    private void OnStop(object sender, RoutedEventArgs e) => _scan?.Cancel();

    private void OnClosing(object? sender, CancelEventArgs e) => _scan?.Cancel();

    private void SetScanning(bool scanning)
    {
        ScanButton.IsEnabled = !scanning;
        ModeCombo.IsEnabled = !scanning;
        StopButton.IsEnabled = scanning;
        RestoreButton.IsEnabled = !scanning && CandidateList.SelectedItem is Row { Blocked: null };
    }

    private async void OnCandidateSelected(object sender, SelectionChangedEventArgs e)
    {
        var row = CandidateList.SelectedItem as Row;
        RestoreButton.IsEnabled = _scan is null && row is { Blocked: null };
        RestoreNote.Text = row is null
            ? ""
            : row.Blocked ?? LocExtension.Format("LostRestoreNote", row.Candidate.FileSystem, row.Candidate.OffsetText, row.Candidate.SizeText);
        FileList.ItemsSource = null;
        var version = ++_listingVersion;
        if (row is null)
        {
            FilesHeading.Text = LocExtension.Get("Xaml_LostRootFiles");
            return;
        }
        if (!RootFolderReader.CanList(row.Candidate.FileSystem))
        {
            FilesHeading.Text = LocExtension.Format("LostRootNotListable", row.Candidate.FileSystem);
            return;
        }

        FilesHeading.Text = LocExtension.Get("LostRootReading");
        try
        {
            var candidate = row.Candidate;
            var listing = await Task.Run(() => _listRootFolder(candidate));
            if (version != _listingVersion)
                return;
            FileList.ItemsSource = listing.Entries
                .Select(entry => entry.IsFolder ? $"{entry.Name}\\" : $"{entry.Name}    {entry.SizeText}")
                .ToList();
            FilesHeading.Text = listing.Entries.Count == 0
                ? LocExtension.Get("LostRootEmpty")
                : listing.Truncated
                    ? LocExtension.Format("LostRootTruncated", listing.Entries.Count)
                    : LocExtension.Format("LostRootCount", listing.Entries.Count);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or Win32Exception
                                       or UnauthorizedAccessException)
        {
            if (version != _listingVersion)
                return;
            _log.Log($"Root folder of the {row.Candidate.FileSystem} volume at {row.Candidate.Offset} couldn't be listed: {ex.Message}");
            FilesHeading.Text = LocExtension.Format("LostRootFailed", ex.Message);
        }
    }

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        if (CandidateList.SelectedItem is not Row { Blocked: null } row)
            return;
        ChosenCandidate = row.Candidate;
        DialogResult = true;
        Close();
    }
}
