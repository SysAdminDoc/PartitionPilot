using System.Windows.Controls;

namespace PartitionPilot.Tests;

/// <summary>
/// The partition list's Status column takes whatever width the other columns leave, so a long status
/// ("Boot, System, Pagefile, BitLocker: On (Unlocked)") isn't cut off at a fixed 260 px on a wide window.
/// </summary>
public class GridViewFillTests
{
    [Fact]
    public void LastColumnTakesTheRoomLeftAndKeepsItsMinimum()
    {
        DispatcherThread.Run(_ =>
        {
            // The Partitions tab's columns. At a 1600 px window the list is about 1130 px wide; the disk rail
            // and the action panel take the rest. At 1280 it's about 810.
            var view = new GridView();
            foreach (var width in new double[] { 180, 104, 112, 108, 108, 260 })
                view.Columns.Add(new GridViewColumn { Width = width });
            var list = new ListView { View = view };
            GridViewFill.SetLastColumnMinWidth(list, 160);
            var status = view.Columns[^1];

            GridViewFill.Fill(list, 1130);
            Assert.True(status.Width > 260, $"Status column at a 1600 px window: {status.Width}");
            Assert.Equal(Math.Floor(1130 - 612 - GridViewFill.ChromeWidth), status.Width);

            view.Columns[0].Width = 240;
            GridViewFill.Fill(list, 1130);
            Assert.Equal(Math.Floor(1130 - 672 - GridViewFill.ChromeWidth), status.Width);

            GridViewFill.Fill(list, 700);
            Assert.Equal(160, status.Width);
            return Task.CompletedTask;
        });
    }
}
