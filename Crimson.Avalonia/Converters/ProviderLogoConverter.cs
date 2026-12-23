using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Crimson.Avalonia.Stores;
using Crimson.Providers;

namespace Crimson.Avalonia.Converters;

/// <summary>Maps a qualified game ID to its store's mark.</summary>
public sealed class ProviderLogoConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string { Length: > 0 } appName ? StoreFrontend.Get(GameId.Parse(appName).ProviderId).Logo : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
