using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace PartitionPilot;

/// <summary>
/// Makes a status <see cref="TextBlock"/> a UI Automation live region, so a screen reader speaks its new text
/// without the user moving focus to it (WCAG 2.2 SC 4.1.3, Status Messages).
/// <para>
/// Changes are collected on the dispatcher and announced once, so "reading sector" followed at once by
/// "sector read" is one announcement of the last text. While <see cref="PercentProperty"/> holds a number the
/// text is reporting progress, and it is announced only when the percentage crosses another
/// <see cref="StepProperty"/> boundary, not on every tick. Blank text and text inside a collapsed panel are
/// never announced.
/// </para>
/// </summary>
public static class LiveRegion
{
    public static readonly DependencyProperty AnnounceProperty = DependencyProperty.RegisterAttached(
        "Announce", typeof(bool), typeof(LiveRegion), new PropertyMetadata(false, OnAnnounceChanged));

    public static readonly DependencyProperty PercentProperty = DependencyProperty.RegisterAttached(
        "Percent", typeof(double), typeof(LiveRegion), new PropertyMetadata(double.NaN, OnWatchedChanged));

    public static readonly DependencyProperty StepProperty = DependencyProperty.RegisterAttached(
        "Step", typeof(double), typeof(LiveRegion), new PropertyMetadata(25d));

    private static readonly DependencyProperty WatchedTextProperty = DependencyProperty.RegisterAttached(
        "WatchedText", typeof(string), typeof(LiveRegion), new PropertyMetadata(null, OnWatchedChanged));

    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(RegionState), typeof(LiveRegion), new PropertyMetadata(null));

    [ThreadStatic] private static Action<AutomationPeer>? _raiseOverride;

    /// <summary>Test seam: receives each announcement's peer instead of UI Automation, on the element's thread.</summary>
    internal static Action<AutomationPeer>? RaiseOverride
    {
        get => _raiseOverride;
        set => _raiseOverride = value;
    }

    public static bool GetAnnounce(DependencyObject element) => (bool)element.GetValue(AnnounceProperty);
    public static void SetAnnounce(DependencyObject element, bool value) => element.SetValue(AnnounceProperty, value);
    public static double GetPercent(DependencyObject element) => (double)element.GetValue(PercentProperty);
    public static void SetPercent(DependencyObject element, double value) => element.SetValue(PercentProperty, value);
    public static double GetStep(DependencyObject element) => (double)element.GetValue(StepProperty);
    public static void SetStep(DependencyObject element, double value) => element.SetValue(StepProperty, value);

    private sealed class RegionState
    {
        public bool Primed;
        public bool Pending;
        public string? LastText;
        public int? LastStep;
    }

    private static void OnAnnounceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text)
            return;

        if ((bool)e.NewValue)
        {
            // A binding or style in the XAML (an error status set to Assertive) keeps its say.
            if (DependencyPropertyHelper.GetValueSource(text, AutomationProperties.LiveSettingProperty).BaseValueSource
                == BaseValueSource.Default)
                text.SetCurrentValue(AutomationProperties.LiveSettingProperty, AutomationLiveSetting.Polite);

            text.SetValue(StateProperty, new RegionState());
            BindingOperations.SetBinding(text, WatchedTextProperty,
                new Binding(nameof(TextBlock.Text)) { Source = text, Mode = BindingMode.OneWay });
        }
        else
        {
            BindingOperations.ClearBinding(text, WatchedTextProperty);
            text.ClearValue(StateProperty);
        }
    }

    private static void OnWatchedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock text || text.GetValue(StateProperty) is not RegionState state || state.Pending)
            return;

        state.Pending = true;
        text.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            state.Pending = false;
            Flush(text, state);
        });
    }

    private static void Flush(TextBlock text, RegionState state)
    {
        var current = text.Text ?? "";

        // The first value is whatever the view starts with, not a change worth speaking.
        if (!state.Primed)
        {
            state.Primed = true;
            state.LastText = current;
            var startPercent = GetPercent(text);
            state.LastStep = double.IsNaN(startPercent) ? null : StepOf(text, startPercent);
            return;
        }

        var percent = GetPercent(text);
        if (!double.IsNaN(percent))
        {
            var step = StepOf(text, percent);
            state.LastText = current;
            if (step == state.LastStep)
                return;
            state.LastStep = step;
        }
        else
        {
            state.LastStep = null;
            if (current == state.LastText)
                return;
            state.LastText = current;
        }

        if (string.IsNullOrWhiteSpace(current) || !IsShown(text))
            return;

        Raise(text);
    }

    private static int StepOf(TextBlock text, double percent)
    {
        var step = GetStep(text);
        if (double.IsNaN(step) || step < 1)
            step = 25;
        return (int)Math.Floor(Math.Clamp(percent, 0, 100) / step);
    }

    /// <summary>False when the element or any parent is hidden or collapsed, as the busy overlays are between jobs.</summary>
    private static bool IsShown(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null;
             node = (node is Visual ? VisualTreeHelper.GetParent(node) : null) ?? LogicalTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: not Visibility.Visible })
                return false;
        }
        return true;
    }

    private static void Raise(TextBlock text)
    {
        var hook = RaiseOverride;
        if (hook is null && !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
            return;

        var peer = UIElementAutomationPeer.FromElement(text) ?? UIElementAutomationPeer.CreatePeerForElement(text);
        if (peer is null)
            return;

        if (hook is not null)
            hook(peer);
        else
            peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}

/// <summary>Speaks an error status at once (Assertive) and anything else when the reader is free (Polite).</summary>
public sealed class StatusSeverityToLiveSettingConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => value is StatusSeverity.Error ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
        => throw new NotSupportedException();
}
