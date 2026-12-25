using System.Windows;
using System.Windows.Controls;

namespace PartitionPilot.Dialogs;

/// <summary>
/// Greys out the ReFS entry of a file system picker and shows why, for a disk where
/// <see cref="FilesystemCapabilityService.GetRefsRemovableBlock"/> returns a reason.
/// </summary>
internal static class RefsOption
{
    public static void Apply(ComboBoxItem refsItem, TextBlock note, string? blockReason)
    {
        if (string.IsNullOrEmpty(blockReason))
            return;

        refsItem.IsEnabled = false;
        refsItem.ToolTip = blockReason;
        ToolTipService.SetShowOnDisabled(refsItem, true);
        note.Text = blockReason;
        note.Visibility = Visibility.Visible;
    }
}
