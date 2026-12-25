using System.Globalization;
using System.Windows;

namespace PartitionPilot.Dialogs;

public partial class MovePartitionDialog : Window
{
    private const long Megabyte = 1024 * 1024;
    private readonly IDialogService _dialog;
    private readonly PartitionMoveRange _range;

    /// <summary>Where the partition should start, in bytes from the start of the disk.</summary>
    public long NewOffset { get; private set; }

    public MovePartitionDialog(PartitionInfo partition, PartitionMoveRange range)
        : this(partition, range, new MessageBoxDialogService())
    {
    }

    internal MovePartitionDialog(PartitionInfo partition, PartitionMoveRange range, IDialogService dialog)
    {
        ArgumentNullException.ThrowIfNull(partition);
        _dialog = dialog;
        _range = range;
        InitializeComponent();
        txtInfo.Text = LocExtension.Format("MoveDialogInfo",
            partition.PartitionNumber, partition.LetterDisplay, partition.SizeText, SizeUtil.Format(partition.Offset));
        txtRange.Text = LocExtension.Format("MoveDialogRange", Mb(range.MinOffset), Mb(range.MaxOffset));
        txtStart.Text = (range.SuggestedOffset / Megabyte).ToString(CultureInfo.CurrentCulture);
    }

    private static string Mb(long bytes) => (bytes / Megabyte).ToString("N0", CultureInfo.CurrentCulture);

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!long.TryParse(txtStart.Text.Trim(), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var mb)
            || mb * Megabyte < _range.MinOffset || mb * Megabyte > _range.MaxOffset)
        {
            _dialog.ShowWarning(LocExtension.Format("MoveDialogOutOfRange", Mb(_range.MinOffset), Mb(_range.MaxOffset)),
                LocExtension.Get("MoveTitle"));
            return;
        }

        NewOffset = mb * Megabyte;
        DialogResult = true;
    }
}
