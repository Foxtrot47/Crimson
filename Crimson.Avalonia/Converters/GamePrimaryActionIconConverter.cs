using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Crimson.ViewModels;
using TKCode.Arc.Icons.Lucide;

namespace Crimson.Avalonia.Converters;

/// <summary>Maps the game's primary action to the Lucide icon shown next to its label.</summary>
public sealed class GamePrimaryActionIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            GamePrimaryAction.Install => LucideIconKind.Download,
            GamePrimaryAction.Play => LucideIconKind.Play,
            GamePrimaryAction.Update => LucideIconKind.RefreshCw,
            GamePrimaryAction.Repair => LucideIconKind.Wrench,
            _ => LucideIconKind.Circle
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
