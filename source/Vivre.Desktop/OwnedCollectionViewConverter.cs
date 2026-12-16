using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Data;

namespace Vivre.Desktop;

/// <summary>
/// Gives a control its own <see cref="ListCollectionView"/> over a bound list instead of the list's
/// shared default view, so a filter set on it (the Updates dock's KB/title filter) never leaks into
/// other bindings of the same list, such as the Details window. One view per list instance, held
/// in a weak table so it lives exactly as long as the list.
/// </summary>
public sealed class OwnedCollectionViewConverter : IValueConverter
{
    private static readonly ConditionalWeakTable<IList, ListCollectionView> Views = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is IList list ? Views.GetValue(list, static l => new ListCollectionView(l)) : value;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
