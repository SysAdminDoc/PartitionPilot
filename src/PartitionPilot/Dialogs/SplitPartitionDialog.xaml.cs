using System.Windows;

namespace PartitionPilot.Dialogs;

public partial class SplitPartitionDialog : Window
{
    private readonly IDialogService _dialog;
    private readonly double _maxNewGB;

    public double NewPartSizeGB { get; private set; }
    public char NewLetter { get; private set; }
    public string FileSystem { get; private set; } = "NTFS";
    public string VolumeLabel { get; private set; } = "";

    /// <param name="refsBlockReason">Why ReFS isn't offered on the volume's disk, or null when it is.</param>
    public SplitPartitionDialog(char driveLetter, long currentBytes, long minKeepBytes, double maxNewGB, IEnumerable<char> availableLetters,
        string? refsBlockReason = null)
        : this(driveLetter, currentBytes, minKeepBytes, maxNewGB, availableLetters, new MessageBoxDialogService(), refsBlockReason)
    {
    }

    internal SplitPartitionDialog(char driveLetter, long currentBytes, long minKeepBytes, double maxNewGB, IEnumerable<char> availableLetters, IDialogService dialog,
        string? refsBlockReason = null)
    {
        _dialog = dialog;
        _maxNewGB = maxNewGB;
        InitializeComponent();
        var curGB = Math.Round(currentBytes / (double)(1L << 30), 2);
        var minKeepGB = Math.Ceiling(minKeepBytes / (double)(1L << 30));
        txtInfo.Text = $"{driveLetter}: — {curGB} GB  (min keep: {minKeepGB} GB, max new: {maxNewGB} GB)";
        txtNewSize.Text = Math.Floor(maxNewGB / 2).ToString("F0");
        foreach (var l in availableLetters) cmbLetter.Items.Add(l);
        if (cmbLetter.Items.Count > 0) cmbLetter.SelectedIndex = 0;
        RefsOption.Apply(itemReFS, txtRefsNote, refsBlockReason);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(txtNewSize.Text, out var size) || size <= 0 || size > _maxNewGB)
        {
            _dialog.ShowWarning(LocExtension.Get("DialogNewPartitionSizeRequired"), LocExtension.Get("DialogSizeRequired"));
            return;
        }
        if (cmbLetter.SelectedItem is not char letter)
        {
            _dialog.ShowWarning(LocExtension.Get("DialogSelectDriveLetterRequired"), LocExtension.Get("DialogDriveLetterRequired"));
            return;
        }
        NewPartSizeGB = size;
        NewLetter = letter;
        FileSystem = (cmbFS.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "NTFS";
        VolumeLabel = txtLabel.Text.Trim();
        DialogResult = true;
    }
}
