using System.Windows;

namespace PartitionPilot.Dialogs;

public partial class CreatePartitionDialog : Window
{
    private readonly IDialogService _dialog;
    private readonly double _availableGB;

    public double SizeGB { get; private set; }
    public char SelectedLetter { get; private set; }
    public string FileSystem { get; private set; } = "NTFS";
    public string VolumeLabel { get; private set; } = "";
    public bool QuickFormat { get; private set; } = true;

    /// <param name="refsBlockReason">Why ReFS isn't offered on the target disk, or null when it is.</param>
    public CreatePartitionDialog(double availableGB, IEnumerable<char> availableLetters, string? refsBlockReason = null)
        : this(availableGB, availableLetters, new MessageBoxDialogService(), refsBlockReason)
    {
    }

    internal CreatePartitionDialog(double availableGB, IEnumerable<char> availableLetters, IDialogService dialog,
        string? refsBlockReason = null)
    {
        _dialog = dialog;
        _availableGB = availableGB;
        InitializeComponent();
        txtInfo.Text = $"{availableGB} GB";
        txtSize.Text = availableGB.ToString("F2");
        foreach (var l in availableLetters) cmbLetter.Items.Add(l);
        if (cmbLetter.Items.Count > 0) cmbLetter.SelectedIndex = 0;
        RefsOption.Apply(itemReFS, txtRefsNote, refsBlockReason);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(txtSize.Text, out var size) || size <= 0 || size > _availableGB)
        {
            _dialog.ShowWarning(LocExtension.Get("DialogPartitionSizeRequired"), LocExtension.Get("DialogSizeRequired"));
            return;
        }
        if (cmbLetter.SelectedItem is not char letter)
        {
            _dialog.ShowWarning(LocExtension.Get("DialogSelectDriveLetterRequired"), LocExtension.Get("DialogDriveLetterRequired"));
            return;
        }
        SizeGB = size;
        SelectedLetter = letter;
        FileSystem = (cmbFS.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() ?? "NTFS";
        VolumeLabel = txtLabel.Text.Trim();
        QuickFormat = chkQuick.IsChecked == true;
        DialogResult = true;
    }
}
