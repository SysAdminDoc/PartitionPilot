using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace PartitionPilot;

/// <summary>
/// Gives a <see cref="GridView"/>'s last column the width the list has left after the other columns, so the
/// column with the longest text grows with the window. GridView has no star widths of its own.
/// <para>
/// Set <c>LastColumnMinWidth</c> on the <see cref="ListView"/>; the last column never gets narrower than that,
/// and the list scrolls sideways below it. The column follows the list's size and the other columns' widths,
/// so dragging a column divider gives or takes the space from the last one.
/// </para>
/// </summary>
public static class GridViewFill
{
    /// <summary>Room for the vertical scroll bar plus the list's border and row padding, kept whether or not
    /// the bar shows so the column doesn't jump when it appears.</summary>
    internal static double ChromeWidth => SystemParameters.VerticalScrollBarWidth + 10;

    public static readonly DependencyProperty LastColumnMinWidthProperty = DependencyProperty.RegisterAttached(
        "LastColumnMinWidth", typeof(double), typeof(GridViewFill), new PropertyMetadata(double.NaN, OnMinWidthChanged));

    private static readonly DependencyProperty FillerProperty = DependencyProperty.RegisterAttached(
        "Filler", typeof(Filler), typeof(GridViewFill), new PropertyMetadata(null));

    public static double GetLastColumnMinWidth(DependencyObject element) => (double)element.GetValue(LastColumnMinWidthProperty);
    public static void SetLastColumnMinWidth(DependencyObject element, double value) => element.SetValue(LastColumnMinWidthProperty, value);

    private static void OnMinWidthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListView list || list.GetValue(FillerProperty) is not null)
            return;
        list.SetValue(FillerProperty, new Filler(list));
    }

    /// <summary>Sets the last column for a list <paramref name="listWidth"/> wide.</summary>
    internal static void Fill(ListView list, double listWidth)
    {
        if (list.View is not GridView { Columns.Count: > 0 } view || listWidth <= 0)
            return;

        double others = 0;
        for (var i = 0; i < view.Columns.Count - 1; i++)
        {
            var column = view.Columns[i];
            others += double.IsNaN(column.Width) ? column.ActualWidth : column.Width;
        }

        var minWidth = GetLastColumnMinWidth(list);
        if (double.IsNaN(minWidth) || minWidth < 0)
            minWidth = 0;
        var width = Math.Max(minWidth, Math.Floor(listWidth - others - ChromeWidth));
        var last = view.Columns[^1];
        if (Math.Abs(last.Width - width) >= 1 || double.IsNaN(last.Width))
            last.Width = width;
    }

    private sealed class Filler
    {
        private readonly ListView _list;
        private GridView? _hooked;

        public Filler(ListView list)
        {
            _list = list;
            list.SizeChanged += (_, e) => Fill(_list, e.NewSize.Width);
            list.Loaded += (_, _) => Hook();
        }

        private void Hook()
        {
            if (_list.View is GridView view && !ReferenceEquals(view, _hooked))
            {
                _hooked = view;
                for (var i = 0; i < view.Columns.Count - 1; i++)
                    ((INotifyPropertyChanged)view.Columns[i]).PropertyChanged += OnColumnChanged;
            }
            Fill(_list, _list.ActualWidth);
        }

        private void OnColumnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(GridViewColumn.ActualWidth))
                Fill(_list, _list.ActualWidth);
        }
    }
}
