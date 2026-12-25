using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PartitionPilot.Dialogs;

namespace PartitionPilot.Views;

public partial class PartitionsView : UserControl
{
    private readonly IDialogService _dialog;

    public PartitionsView() : this(new MessageBoxDialogService())
    {
    }

    internal PartitionsView(IDialogService dialog)
    {
        _dialog = dialog;
        InitializeComponent();
    }

    private PartitionsViewModel? VM => DataContext as PartitionsViewModel;

    private void OnPartitionRowRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListViewItem item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    private async void OnCreate(object sender, RoutedEventArgs e)
    {
        if (VM is not { SelectedDisk: not null } vm) return;
        var available = await vm.GetAvailableLettersAsync();
        var freeGB = Math.Round(vm.SelectedDisk.LargestFreeExtent / (double)(1L << 30), 2);
        if (freeGB < 0.01) { _dialog.ShowWarning(LocExtension.Get("CreateNoUnallocated"), LocExtension.Get("Xaml_CreatePartition")); return; }
        var dlg = new CreatePartitionDialog(freeGB, available, vm.RefsBlockReason) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
            await vm.ExecuteCreateAsync(dlg.SizeGB, dlg.SelectedLetter, dlg.FileSystem, dlg.VolumeLabel, dlg.QuickFormat);
    }

    private async void OnFindLostPartitions(object sender, RoutedEventArgs e)
    {
        if (VM is not { SelectedDisk: { } disk } vm) return;
        var partitions = await vm.GetPartitionsOfSelectedDiskAsync();
        var dlg = new LostPartitionsDialog(disk, partitions, vm.ActivityLog) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.ChosenCandidate is { } candidate)
            await vm.QueueRestoreLostPartitionAsync(disk, candidate);
    }

    private async void OnFormat(object sender, RoutedEventArgs e)
    {
        if (VM is not { SelectedPartition: { DriveLetter: not null } part } vm) { _dialog.ShowInfo(LocExtension.Get("FormatSelectPartition"), LocExtension.Get("Xaml_FormatPartition")); return; }
        if (part.IsCritical && !_dialog.ConfirmDanger(BuildFormatCriticalPrompt(part, vm.SelectedDisk), LocExtension.Get("FormatCriticalTitle")))
            return;
        var dlg = new FormatPartitionDialog(part.DriveLetter.Value, part.FileSystem, part.Size, vm.RefsBlockReason) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        var confirm = _dialog.ConfirmWarning(
            BuildFormatConfirmPrompt(part, dlg.FileSystem, vm.SelectedDisk),
            LocExtension.Get("ConfirmFormat"));
        if (confirm)
            await vm.ExecuteFormatAsync(part.DriveLetter.Value, dlg.FileSystem, dlg.VolumeLabel, dlg.QuickFormat, dlg.AllocationUnitSize);
    }

    /// <summary>The warning shown before formatting a Boot or System partition, in the interface language.</summary>
    internal static string BuildFormatCriticalPrompt(PartitionInfo part, DiskInfo? disk)
    {
        var flags = (part.IsBoot ? LocExtension.Get("PartitionFlagBoot") : "") +
                    (part.IsSystem ? LocExtension.Get("PartitionFlagSystem") : "");
        return LocExtension.Format("FormatCriticalPrompt", part.DriveLetter, part.Type, flags, TargetBlock(disk));
    }

    /// <summary>The last confirmation before a format, in the interface language.</summary>
    internal static string BuildFormatConfirmPrompt(PartitionInfo part, string fileSystem, DiskInfo? disk)
    {
        var encryptionLine = string.IsNullOrWhiteSpace(part.EncryptionStatus)
            ? ""
            : LocExtension.Format("EncryptionLine", part.EncryptionStatus);
        return LocExtension.Format("FormatConfirmPrompt", part.DriveLetter, fileSystem, TargetBlock(disk), encryptionLine);
    }

    private static string TargetBlock(DiskInfo? disk) =>
        disk is null ? "" : LocExtension.Format("PromptTargetBlock", disk.ConfirmationSummary);

    private async void OnResize(object sender, RoutedEventArgs e)
    {
        if (VM is not { SelectedPartition: { DriveLetter: not null } part } vm) { _dialog.ShowInfo(LocExtension.Get("ResizeSelectPartition"), LocExtension.Get("Xaml_ResizePartition")); return; }
        var (min, max) = await vm.GetSupportedSizeAsync(part.DriveLetter.Value);
        var dlg = new ResizePartitionDialog(part.DriveLetter.Value, part.Size, min, max) { Owner = Window.GetWindow(this) };

        // Only worth explaining when the floor is meaningfully above what the volume actually holds;
        // otherwise there is no unmovable file standing in the way.
        var blocker = await vm.FindShrinkBlockerAsync(part.DriveLetter.Value, min);
        if (blocker is not null)
            dlg.ShowShrinkBlocker(blocker.Value.Blocker, blocker.Value.BytesPerCluster);

        if (dlg.ShowDialog() == true)
            await vm.ExecuteResizeAsync(part.DriveLetter.Value, dlg.NewSizeBytes);
    }

    private async void OnMove(object sender, RoutedEventArgs e)
    {
        var title = LocExtension.Get("MoveTitle");
        if (VM is not { SelectedPartition: { } part } vm) { _dialog.ShowInfo(LocExtension.Get("MoveSelectPartition"), title); return; }
        if (await vm.OfferToFinishMoveAsync()) return;
        if (vm.GetSelectedMoveRange() is not { } range) { _dialog.ShowInfo(LocExtension.Get("MoveNoRoom"), title); return; }
        var dlg = new MovePartitionDialog(part, range) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
            await vm.ExecuteMoveAsync(part, dlg.NewOffset);
    }

    private async void OnSplit(object sender, RoutedEventArgs e)
    {
        if (VM is not { SelectedPartition: { DriveLetter: not null } part } vm) { _dialog.ShowInfo(LocExtension.Get("SplitSelectPartition"), LocExtension.Get("Xaml_SplitPartition")); return; }
        var (min, _) = await vm.GetSupportedSizeAsync(part.DriveLetter.Value);
        var available = await vm.GetAvailableLettersAsync();
        var maxNewGB = Math.Floor((part.Size - min) / (double)(1L << 30));
        if (maxNewGB < 1) { _dialog.ShowWarning(LocExtension.Get("SplitNoRoom"), LocExtension.Get("Xaml_SplitPartition")); return; }
        var dlg = new SplitPartitionDialog(part.DriveLetter.Value, part.Size, min, maxNewGB, available, vm.RefsBlockReason) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
            await vm.ExecuteSplitAsync(part.DriveLetter.Value, dlg.NewPartSizeGB, dlg.NewLetter, dlg.FileSystem, dlg.VolumeLabel);
    }

    private async void OnMerge(object sender, RoutedEventArgs e)
    {
        if (VM is not { } vm || vm.Partitions.Count < 2) { _dialog.ShowInfo(LocExtension.Get("MergeNeedsTwo"), LocExtension.Get("Xaml_MergePartitions")); return; }
        var dlg = new MergePartitionDialog(vm.Partitions) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true && dlg.PrimaryPartition is not null && dlg.SecondaryPartition is not null)
            await vm.ExecuteMergeAsync(dlg.PrimaryPartition, dlg.SecondaryPartition);
    }

    private async void OnChangeLetter(object sender, RoutedEventArgs e)
    {
        if (VM is not { SelectedPartition: { } part } vm) { _dialog.ShowInfo(LocExtension.Get("ChangeLetterSelectPartition"), LocExtension.Get("Xaml_ChangeDriveLetter")); return; }
        var available = await vm.GetAvailableLettersAsync();
        var dlg = new ChangeLetterDialog(part.DriveLetter, available) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() == true)
            await vm.ExecuteChangeLetterAsync(part.PartitionNumber, dlg.NewLetter);
    }
}
