using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Crimson.Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Stores;
using Crimson.Interfaces;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.Utils;
using Crimson.ViewModels;
using Serilog;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using ArcSearchSubmittedEventArgs = TKCode.Arc.SearchSubmittedEventArgs;

namespace Crimson.Avalonia.Views;

public partial class LibraryPage : UserControl, INavigationAware, IPersistentPage
{
    // A card and its margins, as laid out by the grid's item template.
    private const double CardWidth = 196;

    private readonly LauncherStores _stores = CrimsonServices.Get<LauncherStores>();
    private readonly LauncherLibrary _library = CrimsonServices.Get<LauncherLibrary>();
    private readonly ILogger _log = CrimsonServices.Get<ILogger>();
    private IReadOnlyList<SearchSuggestion> _suggestions = [];
    private CancellationTokenSource? _storeSearchCancellation;
    private bool _updatingSearch;

    public LibraryViewModel ViewModel { get; }

    public LibraryPage()
    {
        InitializeComponent();
        ViewModel = CrimsonServices.Get<LibraryViewModel>();
        DataContext = ViewModel;

        ViewMode.ItemsSource = new[]
        {
            new SegmentedOption
            {
                Value = "grid",
                Label = UiStrings.GridView,
                Accessory = new LucideIcon { Kind = LucideIconKind.LayoutGrid, Size = 16 }
            },
            new SegmentedOption
            {
                Value = "list",
                Label = UiStrings.ListView,
                Accessory = new LucideIcon { Kind = LucideIconKind.List, Size = 16 }
            }
        };
        ViewMode.SelectedIndex = 0;
        StoreAccounts.ItemsSource = StoreAccountItem.Create(CrimsonServices.Get<LauncherAuthentication>().Accounts);
        ApplyViewMode();
    }

    public Task OnNavigatedTo(object parameter)
    {
        ViewModel.ShowInstallDialogRequested -= ShowInstallDialogAsync;
        ViewModel.ShowInstallDialogRequested += ShowInstallDialogAsync;
        return ViewModel.OnNavigatedTo(parameter);
    }

    public void OnNavigatedFrom()
    {
        ViewModel.ShowInstallDialogRequested -= ShowInstallDialogAsync;
        CancelStoreSearch();
        HideSearchSuggestions();
        ViewModel.OnNavigatedFrom();
    }

    private void Game_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: LibraryItem item }) return;
        if (TopLevel.GetTopLevel(this) is not MainWindow window) return;

        window.NavigateToGame(item.Name);
    }

    private void ViewMode_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.IsListView = ViewMode.SelectedIndex == 1;
        ApplyViewMode();
    }

    // The grid is as wide as the columns that fit, so the columns stay centred and cards fill them
    // from the left however few there are.
    private void Items_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var available = e.NewSize.Width - GridItems.Margin.Left - GridItems.Margin.Right;
        GridItems.Width = Math.Max(1, Math.Floor(available / CardWidth)) * CardWidth;
    }

    // Only the visible view gets items; a hidden ItemsControl still realizes every card and
    // decodes every image.
    private void ApplyViewMode()
    {
        var binding = new global::Avalonia.Data.Binding(nameof(LibraryViewModel.GamesList));
        var (active, inactive) = ViewModel.IsListView ? (ListItems, GridItems) : (GridItems, ListItems);
        inactive.ClearValue(ItemsControl.ItemsSourceProperty);
        active.Bind(ItemsControl.ItemsSourceProperty, binding);
    }

    private async Task ShowInstallDialogAsync(LauncherGame game)
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow owner) return;

        var dialog = new AppInstallDialog();
        try
        {
            await dialog.ShowAsync(game, owner);
        }
        finally
        {
            dialog.Cleanup();
        }
    }

    private void ImportButton_Click(object? sender, RoutedEventArgs e)
    {
        ViewModel.ActionErrorMessage = string.Empty;
        _ = (TopLevel.GetTopLevel(this) as MainWindow)?.ShowImportAsync();
    }

    private void StoreAccount_ActionRequested(object? sender, EventArgs e) =>
        ((sender as Control)?.DataContext as StoreAccountItem)?.Account.ConnectCommand.Execute(null);

    private void ManageAccountsButton_Click(object? sender, RoutedEventArgs e) =>
        (TopLevel.GetTopLevel(this) as MainWindow)?.NavigateToSettings();

    private void SearchField_TextChanged(object? sender, TextChangedEventArgs args)
    {
        if (_updatingSearch)
            return;

        BeginSearch(SearchField.Text ?? string.Empty);
    }

    private void SearchField_KeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Down && SearchSuggestionsPanel.IsVisible)
            MoveSuggestionFocus(1);
        else if (args.Key == Key.Escape)
            HideSearchSuggestions();
        else
            return;

        args.Handled = true;
    }

    private void SearchSuggestionsList_KeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            HideSearchSuggestions();
            SearchField.Focus();
        }
        else if (args.Key is Key.Down or Key.Up)
            MoveSuggestionFocus(args.Key == Key.Down ? 1 : -1);
        else
            return;

        args.Handled = true;
    }

    /// <summary>Moves through the suggestions; moving above the first returns to the search field.</summary>
    private void MoveSuggestionFocus(int step)
    {
        var rows = SearchSuggestionsList.GetVisualDescendants().OfType<global::Avalonia.Controls.Button>().ToList();
        var next = rows.FindIndex(row => row.IsFocused) + step;
        if (next < 0) SearchField.Focus();
        else if (next < rows.Count) rows[next].Focus(NavigationMethod.Directional);
    }

    private void SearchField_SearchSubmitted(object? sender, ArcSearchSubmittedEventArgs e)
    {
        // The first library match, or else the store's search; a single store product is only opened when picked.
        var suggestion = _suggestions.FirstOrDefault(item => item.AppName is not null || item.IsStoreSearch);
        if (suggestion is not null)
            AcceptSuggestion(suggestion);
    }

    private void Suggestion_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: SearchSuggestion suggestion })
            AcceptSuggestion(suggestion);
    }

    private void AcceptSuggestion(SearchSuggestion suggestion)
    {
        if (suggestion.IsLoading)
            return;

        if (TopLevel.GetTopLevel(this) is not MainWindow window)
            return;

        ClearSearch();

        if (suggestion.AppName is { } appName)
        {
            window.NavigateToGame(appName);
            return;
        }

        if (suggestion.Store is { } destination)
            window.NavigateToStore(destination);
    }

    private void SearchDismissLayer_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        HideSearchSuggestions();
        e.Handled = true;
    }

    private void ShowSearchSuggestions()
    {
        SearchSuggestionsPanel.IsVisible = true;
        SearchDismissLayer.IsVisible = true;
    }

    private void HideSearchSuggestions()
    {
        SearchSuggestionsPanel.IsVisible = false;
        SearchDismissLayer.IsVisible = false;
    }

    private void ClearSearch()
    {
        CancelStoreSearch();
        _updatingSearch = true;
        SearchField.Text = string.Empty;
        _updatingSearch = false;
        _suggestions = [];
        SearchSuggestionsList.ItemsSource = null;
        HideSearchSuggestions();
    }

    private void BeginSearch(string value)
    {
        CancelStoreSearch();

        var query = NormalizeSearchQuery(value);
        var shouldSearchStore = query.Length >= 2;
        UpdateSearchSuggestions(query, showStoreLoading: shouldSearchStore);
        if (!shouldSearchStore)
            return;

        var cancellation = new CancellationTokenSource();
        _storeSearchCancellation = cancellation;
        _ = LoadStoreSearchSuggestionsAsync(query, cancellation);
    }

    private async Task LoadStoreSearchSuggestionsAsync(string query, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(400), cancellation.Token);
            var results = await _stores.SearchStore(query, cancellation.Token);
            if (ReferenceEquals(_storeSearchCancellation, cancellation) &&
                string.Equals(NormalizeSearchQuery(SearchField.Text ?? string.Empty), query, StringComparison.Ordinal))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ReferenceEquals(_storeSearchCancellation, cancellation))
                        UpdateSearchSuggestions(query, results);
                });
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _log.Warning(exception, "LibraryPage: store search failed");
        }
        finally
        {
            if (ReferenceEquals(_storeSearchCancellation, cancellation))
                _storeSearchCancellation = null;
            cancellation.Dispose();
        }
    }

    private void UpdateSearchSuggestions(
        string query,
        IReadOnlyList<StoreProduct>? storeResults = null,
        bool showStoreLoading = false)
    {
        if (query.Length == 0)
        {
            _suggestions = [];
            SearchSuggestionsList.ItemsSource = null;
            HideSearchSuggestions();
            return;
        }

        var suggestions = GetLocalSearchSuggestions(query);
        if (storeResults is not null)
        {
            suggestions.AddRange(storeResults.Select(result => new SearchSuggestion
            {
                DisplayText = result.Title,
                Subtitle = _stores.DisplayName(result.ProviderId),
                Store = _stores.ProductDestination(result),
                ThumbnailUrl = result.ImageUrl
            }));
        }
        else if (showStoreLoading)
        {
            for (var index = 0; index < 3; index++)
                suggestions.Add(new SearchSuggestion { IsLoading = true });
        }

        suggestions.Add(new SearchSuggestion
        {
            DisplayText = UiStrings.Format(UiStrings.SearchStoresForQueryFormat, query),
            Subtitle = UiStrings.ViewAllStoreResults,
            IsStoreSearch = true,
            Store = new StoreDestination(_stores.Providers[0].Id, _stores.Providers[0].Store!.CreateSearchUri(query))
        });

        _suggestions = suggestions;
        SearchSuggestionsList.ItemsSource = suggestions;
        if (SearchField.IsKeyboardFocusWithin)
            ShowSearchSuggestions();
    }

    // Searches everything owned, not the page's list, which the installed-only filter shortens.
    private List<SearchSuggestion> GetLocalSearchSuggestions(string query) => _library.CachedGames
        .Where(game => !game.IsDlc() && MatchesQuery(game, query))
        .OrderBy(game => game.AppTitle?.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) == true ? 0 : 1)
        .ThenBy(game => game.AppTitle, StringComparer.CurrentCultureIgnoreCase)
        .Take(5)
        .Select(game => new SearchSuggestion
        {
            DisplayText = string.IsNullOrWhiteSpace(game.AppTitle) ? game.AppName : game.AppTitle,
            Subtitle = $"{UiStrings.InYourLibrary} · {_stores.DisplayName(game.Id.ProviderId)}",
            AppName = game.AppName,
            ThumbnailUrl = game.CoverImageUrl ?? game.LandscapeImageUrl
        })
        .ToList();

    private static bool MatchesQuery(LauncherGame game, string query) =>
        game.AppTitle?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true ||
        game.AppName.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string NormalizeSearchQuery(string value)
    {
        var query = value.Trim();
        return query.Length > 100 ? query[..100] : query;
    }

    private void CancelStoreSearch()
    {
        var cancellation = _storeSearchCancellation;
        _storeSearchCancellation = null;
        cancellation?.Cancel();
    }
}
