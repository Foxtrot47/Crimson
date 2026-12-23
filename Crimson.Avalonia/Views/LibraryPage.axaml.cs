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

public partial class LibraryPage : UserControl, INavigationAware
{
    private readonly LauncherStores _stores = CrimsonServices.Get<LauncherStores>();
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

    private void GameCard_PointerEntered(object? sender, PointerEventArgs e) =>
        SetActionOverlay(sender, visible: true);

    private void GameCard_PointerExited(object? sender, PointerEventArgs e) =>
        SetActionOverlay(sender, visible: false);

    private static void SetActionOverlay(object? sender, bool visible)
    {
        if (sender is not Grid grid) return;

        grid.Classes.Set("hover", visible);

        foreach (var overlay in grid.GetVisualDescendants()
                     .OfType<Grid>()
                     .Where(candidate => candidate.Classes.Contains("actionOverlay")))
        {
            overlay.Opacity = visible ? 1 : 0;
            overlay.IsHitTestVisible = visible;
        }
    }

    private void GameCard_Tapped(object? sender, TappedEventArgs e)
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
        if (args.Key != Key.Escape)
            return;

        HideSearchSuggestions();
        args.Handled = true;
    }

    private void SearchField_SearchSubmitted(object? sender, ArcSearchSubmittedEventArgs e)
    {
        var suggestion = _suggestions.FirstOrDefault(item => !item.IsLoading);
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
            DisplayText = UiStrings.Format(UiStrings.SearchStoreForQueryFormat, query),
            Subtitle = UiStrings.ViewAllStoreResults,
            Store = new StoreDestination(_stores.Providers[0].Id, _stores.Providers[0].Store!.CreateSearchUri(query))
        });

        _suggestions = suggestions;
        SearchSuggestionsList.ItemsSource = suggestions;
        if (SearchField.IsKeyboardFocusWithin)
            ShowSearchSuggestions();
    }

    private List<SearchSuggestion> GetLocalSearchSuggestions(string query)
    {
        return ViewModel.GamesList
            .Where(item =>
                item.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                item.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item =>
                item.Title.StartsWith(query, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
            .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .Take(5)
            .Select(item => new SearchSuggestion
            {
                DisplayText = string.IsNullOrWhiteSpace(item.Title) ? item.Name : item.Title,
                Subtitle = item.PrimaryAction is GamePrimaryAction.Play
                    or GamePrimaryAction.Update
                    or GamePrimaryAction.Repair
                    ? UiStrings.Installed
                    : UiStrings.NotInstalled,
                AppName = item.Name,
                ThumbnailUrl = item.ImageUrl
            })
            .ToList();
    }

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
