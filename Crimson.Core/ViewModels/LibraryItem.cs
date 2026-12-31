using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Crimson.ViewModels;

public sealed partial class LibraryItem : ObservableObject
{
    public string Name { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string ProviderName { get; init; } = string.Empty;
    /// <summary>The title reduced to its letters and digits, because stores punctuate the same game differently.</summary>
    internal string TitleKey => field ??= string.Concat(Title.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    public string? SourceImageUrl { get; init; }
    public string? SourceLogoUrl { get; init; }

    // The artwork cache generation ImageUrl was resolved against; clearing the cache invalidates it.
    internal int ArtworkGeneration { get; init; }

    // Set while artwork is loading so overlapping refreshes do not request it twice.
    internal bool ArtworkLoading { get; set; }

    // Set once a load has been attempted; only library updates retry a failed one.
    internal bool ArtworkAttempted { get; set; }

    [ObservableProperty]
    private string? _imageUrl;

    [ObservableProperty]
    private string? _logoUrl;

    [ObservableProperty]
    private string _operationStatus = string.Empty;

    [ObservableProperty]
    private bool _hasActiveOperation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OperationProgressText))]
    private bool _isOperationIndeterminate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OperationProgressText))]
    private int _operationProgress;

    public string OperationProgressText => IsOperationIndeterminate
        ? string.Empty
        : (OperationProgress / 100d).ToString("P0", CultureInfo.CurrentCulture);

    [ObservableProperty]
    private GamePrimaryAction _primaryAction;

    [ObservableProperty]
    private string _primaryActionText = string.Empty;

    [ObservableProperty]
    private bool _hasPrimaryAction;

    [ObservableProperty]
    private bool _isPrimaryActionEnabled;

    [ObservableProperty]
    private bool _isComingSoon;

    /// <summary>The game is on this PC and neither running nor being changed, so its files can be managed.</summary>
    [ObservableProperty]
    private bool _canManage;

    /// <summary>Another store lists the same title, so the card names its store without being hovered.</summary>
    [ObservableProperty]
    private bool _isOwnedOnSeveralStores;

    public IAsyncRelayCommand? PrimaryActionCommand { get; set; }
}
