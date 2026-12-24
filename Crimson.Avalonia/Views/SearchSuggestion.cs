using Crimson.Providers;

namespace Crimson.Avalonia.Views;

/// <summary>A library or store item shown in the library search dropdown.</summary>
public sealed class SearchSuggestion
{
    public string DisplayText { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string? AppName { get; init; }
    public StoreDestination? Store { get; init; }
    public string? ThumbnailUrl { get; init; }
    public bool IsLoading { get; init; }

    /// <summary>Opens the store's own search instead of one product.</summary>
    public bool IsStoreSearch { get; init; }
}
