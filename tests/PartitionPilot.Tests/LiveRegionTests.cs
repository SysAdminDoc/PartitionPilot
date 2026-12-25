using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;

namespace PartitionPilot.Tests;

/// <summary>
/// The status blocks are UI Automation live regions: a screen reader hears each status change once, a progress
/// run in a few steps instead of on every tick, and nothing from a hidden busy panel.
/// </summary>
public class LiveRegionTests
{
    /// <summary>Runs the dispatcher until the behaviour's queued announcement has gone out.</summary>
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ContextIdle, () => { });

    [Fact]
    public void StatusChangeRaisesOneLiveRegionEventFromTheTextBlocksPeer()
    {
        DispatcherThread.Run(_ =>
        {
            var raised = new List<AutomationPeer>();
            LiveRegion.RaiseOverride = raised.Add;
            try
            {
                var status = new TextBlock { Text = "Ready" };
                LiveRegion.SetAnnounce(status, true);
                Pump();
                Assert.Empty(raised);

                status.Text = "Reading sector 0...";
                status.Text = "Sector 0 read (512 bytes)";
                Pump();

                var peer = Assert.Single(raised);
                Assert.Same(UIElementAutomationPeer.FromElement(status), peer);
                Assert.Equal("Sector 0 read (512 bytes)", peer.GetName());
                Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(status));

                status.Text = "";
                Pump();
                var hidden = new TextBlock { Text = "" };
                var busyPanel = new Border { Visibility = Visibility.Collapsed, Child = hidden };
                LiveRegion.SetAnnounce(hidden, true);
                Pump();
                hidden.Text = "Cloning Disk 1 to Disk 2";
                Pump();
                Assert.Single(raised);
                Assert.Same(busyPanel, hidden.Parent);
            }
            finally
            {
                LiveRegion.RaiseOverride = null;
            }
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void ProgressFromZeroToHundredIsAnnouncedOncePerQuarter()
    {
        DispatcherThread.Run(_ =>
        {
            var raised = 0;
            LiveRegion.RaiseOverride = _ => raised++;
            try
            {
                var status = new TextBlock { Text = "" };
                LiveRegion.SetAnnounce(status, true);
                Pump();

                for (var percent = 0.0; percent <= 100.0; percent += 0.5)
                {
                    LiveRegion.SetPercent(status, percent);
                    status.Text = $"Cloning... {percent:F1}%";
                    Pump();
                }
                Assert.Equal(5, raised);

                LiveRegion.SetPercent(status, double.NaN);
                status.Text = "Checking that the copy can start...";
                Pump();
                Assert.Equal(6, raised);
            }
            finally
            {
                LiveRegion.RaiseOverride = null;
            }
            return Task.CompletedTask;
        });
    }
}
