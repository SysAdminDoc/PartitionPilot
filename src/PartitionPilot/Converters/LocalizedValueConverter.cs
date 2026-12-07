using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace PartitionPilot;

/// <summary>
/// Shows a model value in the interface language: a yes/no flag as Yes or No, and an enum member through the
/// resource of the same name.
/// <para>
/// The first binding carries the value. Any further binding exists only to re-run the conversion when the
/// language changes, so views pair the value with an indexer binding on <see cref="LocalizationSource"/>,
/// which raises a change for every key at once.
/// </para>
/// </summary>
public sealed class LocalizedValueConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 0 ? "" : Translate(values[0]);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public static string Translate(object? value) => value switch
    {
        bool flag => LocExtension.Get(flag ? "Yes" : "No"),
        Enum member => LocExtension.Get(member.ToString()),
        null => "",
        _ when value == DependencyProperty.UnsetValue => "",
        _ => value.ToString() ?? ""
    };
}
