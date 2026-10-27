namespace Crimson.Avalonia.Views;

/// <summary>A library or store item shown in the title-bar search dropdown.</summary>
public sealed class SearchSuggestion
{
    public string DisplayText { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string? AppName { get; init; }
    public string? StoreQuery { get; init; }
    public string? StoreProductSlug { get; init; }
    public string? ThumbnailUrl { get; init; }
    public bool IsLoading { get; init; }
}
