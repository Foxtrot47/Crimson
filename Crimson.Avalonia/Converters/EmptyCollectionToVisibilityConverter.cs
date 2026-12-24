using System;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Crimson.Avalonia.Converters;

/// <summary>True when an integer count is zero, for empty-list placeholders.</summary>
public sealed class EmptyCollectionToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count && count == 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
