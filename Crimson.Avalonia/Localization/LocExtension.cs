using System;
using Avalonia.Markup.Xaml;
using Crimson.Resources;

namespace Crimson.Avalonia.Localization;

/// <summary>
/// Resolves a key from the shared <see cref="UiStrings"/> catalog, replacing the WinUI
/// <c>{x:Bind strings:UiStrings.Key}</c> pattern. Culture is fixed for the process lifetime, so the
/// value does not need to be observable.
/// </summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key) => Key = key;

    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var property = typeof(UiStrings).GetProperty(Key);
        return property?.GetValue(null) ?? $"[{Key}]";
    }
}
