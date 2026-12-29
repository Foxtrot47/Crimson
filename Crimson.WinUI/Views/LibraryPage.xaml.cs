using Crimson.Controls;
using Crimson.Core;
using Crimson.Models;
using Crimson.Providers;
using Crimson.Resources;
using Crimson.ViewModels;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
namespace Crimson.Views;

/// <summary>
/// Library Page which shows list of currently installed games
/// </summary>
public sealed partial class LibraryPage : Page
{
    private const float CardHoverScale = 1.04f;
    private static readonly TimeSpan CardHoverDuration = TimeSpan.FromMilliseconds(150);
    private FrameworkElement? _pointerCard;
    private FrameworkElement? _keyboardCard;
    private FrameworkElement? _menuCard;

    private readonly Utils.GamePrimaryActionGlyphConverter _actionGlyphs = new();

    public LibraryViewModel ViewModel => (LibraryViewModel)DataContext;

    public IReadOnlyList<StoreAccountItem> StoreAccounts { get; }

    /// <summary>Stores whose installed games can be imported; the Import button hides when none can.</summary>
    public IReadOnlyList<StoreAccountItem> ImportSources { get; }
    public bool HasImportSources => ImportSources.Count > 0;

    public LibraryPage()
    {
        StoreAccounts = StoreAccountItem.Create(
            App.GetService<LauncherAuthentication>().Accounts, App.GetService<LauncherFrontendRegistry>());
        ImportSources = StoreAccounts.Where(source => source.Import is not null).ToList();
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Enabled;
        DataContext = App.GetService<LibraryViewModel>();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        ViewModel.ShowInstallDialogRequested -= ShowInstallDialog;
        ViewModel.ShowInstallDialogRequested += ShowInstallDialog;
        await ViewModel.OnNavigatedTo(e.Parameter);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        ViewModel.ShowInstallDialogRequested -= ShowInstallDialog;
        ViewModel.OnNavigatedFrom();
        base.OnNavigatedFrom(e);
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            ViewModel.ActionErrorMessage = string.Empty;
            await new ImportSourceDialog(ImportSources) { XamlRoot = XamlRoot }.RunAsync();
        }
        catch (Exception error)
        {
            App.GetService<Serilog.ILogger>().Error("Import dialog failed: {ErrorType}", error.GetType().Name);
            ViewModel.ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat,
                UiStrings.TheImportWindowCouldNotBeOpened, UiStrings.TryAgainOrRestartCrimson);
        }
    }

    private void CardArtwork_ImageOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not Image { Parent: Panel panel } image) return;
        var backdrop = panel.Children.OfType<Grid>().First(child => child.Tag is "Backdrop");
        var copy = backdrop.Children.OfType<Image>().First();
        // Bound to the artwork itself so a recycled card never shows another game. x:Bind cannot name an element inside a template.
        if (copy.GetBindingExpression(Image.SourceProperty) is null)
            copy.SetBinding(Image.SourceProperty, new Binding { Source = image, Path = new PropertyPath(nameof(Image.Source)) });
        Utils.CoverArtwork.Frame(image, backdrop);
    }

    private void GameButton_Click(object sender, RoutedEventArgs e)
    {
        var clickedButton = (Button)sender;
        var game = (LibraryItem)clickedButton.DataContext;
        var navControl = FindParentFrame(this);

        if (navControl == null)
            return;

        navControl.Navigate(typeof(GameInfoPage), game.Name);
    }

    private void ManageAccounts_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(SettingsPage));

    private void GameCard_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerCard = (FrameworkElement)sender;
        UpdateCard(_pointerCard);
    }

    private void GameCard_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(_pointerCard, sender)) _pointerCard = null;
        UpdateCard((FrameworkElement)sender);
    }

    // Focus events bubble from the card's action button too. Clicking also focuses a card, so only the keyboard reveals it.
    private void GameCard_GotFocus(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Control { FocusState: FocusState.Keyboard }) return;
        _keyboardCard = (FrameworkElement)sender;
        UpdateCard(_keyboardCard);
    }

    private void GameCard_LostFocus(object sender, RoutedEventArgs e)
    {
        var card = (FrameworkElement)sender;
        // Collapsing the action button while focus moves onto it would throw that focus away.
        for (var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; focused is not null;
             focused = VisualTreeHelper.GetParent(focused))
            if (ReferenceEquals(focused, card)) return;
        if (ReferenceEquals(_keyboardCard, card)) _keyboardCard = null;
        UpdateCard(card);
    }

    private void UpdateCard(FrameworkElement card) =>
        RevealCard(card, ReferenceEquals(card, _pointerCard) || ReferenceEquals(card, _keyboardCard) ||
            ReferenceEquals(card, _menuCard));

    private static void RevealCard(FrameworkElement card, bool revealed)
    {
        var visual = ElementCompositionPreview.GetElementVisual(card);
        visual.CenterPoint = new Vector3((float)card.ActualWidth / 2f, (float)card.ActualHeight / 2f, 0f);
        var scale = visual.Compositor.CreateVector3KeyFrameAnimation();
        var factor = revealed ? CardHoverScale : 1f;
        scale.InsertKeyFrame(1f, new Vector3(factor, factor, 1f));
        scale.Duration = CardHoverDuration;
        visual.StartAnimation("Scale", scale);

        if (card.FindName("CardOverlay") is not FrameworkElement overlay ||
            card.FindName("CardDetails") is not FrameworkElement details ||
            card.FindName("CardStore") is not FrameworkElement store ||
            card.FindName("CardAction") is not FrameworkElement action ||
            card.FindName("CardMore") is not FrameworkElement more ||
            card.FindName("CardActionButton") is not FrameworkElement actionButton ||
            card.FindName("CardActionLabel") is not FrameworkElement actionLabel ||
            card.FindName("PlaceholderTitle") is not FrameworkElement placeholderTitle) return;
        FadeOnVisibilityChange(overlay);
        FadeOnVisibilityChange(details);
        FadeOnVisibilityChange(store);
        FadeOnVisibilityChange(action);
        // Visibility, not opacity: an overlay laid out at zero opacity never rasterizes its
        // text, so the title stayed blank until some later repaint.
        overlay.Visibility = details.Visibility = more.Visibility = actionLabel.Visibility = Show(revealed);
        actionButton.HorizontalAlignment = revealed ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        action.Visibility = Show(revealed || card.DataContext is LibraryItem { CanManage: true });
        store.Visibility = Show(revealed || card.DataContext is LibraryItem { IsOwnedOnSeveralStores: true });
        // The details repeat the title, so a card without artwork would show it twice.
        placeholderTitle.Visibility = Show(!revealed);

        static Visibility Show(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void FadeOnVisibilityChange(UIElement element)
    {
        var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
        ElementCompositionPreview.SetImplicitShowAnimation(element, Fade(0f, 1f));
        ElementCompositionPreview.SetImplicitHideAnimation(element, Fade(1f, 0f));

        ScalarKeyFrameAnimation Fade(float from, float to)
        {
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.InsertKeyFrame(0f, from);
            fade.InsertKeyFrame(1f, to);
            fade.Duration = CardHoverDuration;
            return fade;
        }
    }

    private void Game_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: LibraryItem item } element) return;
        args.Handled = true;
        var menu = CreateMenu(item);
        if (menu.Items.Count == 0) return;
        // The keyboard asks for the menu without a position.
        if (args.TryGetPosition(sender, out var position))
            menu.ShowAt(sender, new FlyoutShowOptions { Position = position });
        else
            menu.ShowAt(element);
    }

    private void CardMore_Click(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        DependencyObject parent = button;
        do parent = VisualTreeHelper.GetParent(parent);
        while (parent is not Button);
        var card = (Button)parent;
        var focus = button.FocusState == FocusState.Unfocused ? FocusState.Programmatic : button.FocusState;

        var menu = CreateMenu((LibraryItem)card.DataContext);
        menu.Placement = FlyoutPlacementMode.TopEdgeAlignedRight;
        // As wide as the buttons below it, so the menu stays inside the card.
        var width = ((FrameworkElement)card.FindName("CardAction")).ActualWidth * CardHoverScale;
        menu.MenuFlyoutPresenterStyle = new Style(typeof(MenuFlyoutPresenter))
        {
            BasedOn = (Style)Application.Current.Resources["DefaultMenuFlyoutPresenterStyle"],
            Setters = { new Setter(MinWidthProperty, width), new Setter(MaxWidthProperty, width) }
        };
        menu.Opened += (_, _) =>
        {
            foreach (var entry in menu.Items) TrimText(entry);
        };
        // The menu takes the pointer and the focus, and the card must keep its button until the menu closes.
        _menuCard = card;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menuCard, card)) _menuCard = null;
            // Hiding the button while it has the focus would send the focus to the search box.
            card.Focus(focus);
            UpdateCard(card);
        };
        menu.ShowAt(button);
    }

    // The item's template clips text that does not fit.
    private static void TrimText(DependencyObject element)
    {
        if (element is TextBlock text) text.TextTrimming = TextTrimming.CharacterEllipsis;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            TrimText(VisualTreeHelper.GetChild(element, i));
    }

    private MenuFlyout CreateMenu(LibraryItem item)
    {
        var menu = new MenuFlyout();
        if (item.HasPrimaryAction)
            Add(item.PrimaryActionText, (string)_actionGlyphs.Convert(item.PrimaryAction, typeof(string), string.Empty, string.Empty),
                () => item.PrimaryActionCommand?.Execute(null), item.IsPrimaryActionEnabled);
        if (item.CanManage)
        {
            var installer = App.GetService<LauncherInstaller>();
            Add(UiStrings.BrowseFiles, "\uE838", () => OpenInstallFolder(item));
            if (installer.SupportsShortcutsFor(item.Name))
                Add(UiStrings.CreateDesktopShortcut, "\uE8A7", () => _ = CreateDesktopShortcutAsync(item));
            Add(UiStrings.Properties, "\uE713", () => Manage(uninstall: false));
            if (installer.Supports(item.Name, ActionType.Uninstall))
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                MarkDestructive(Add(UiStrings.Uninstall, "\uE74D", () => Manage(uninstall: true)));
            }
        }
        return menu;

        void Manage(bool uninstall) => Frame.Navigate(typeof(GameInfoPage), new ManageGameRequest(item.Name, uninstall));

        MenuFlyoutItem Add(string text, string glyph, Action run, bool enabled = true)
        {
            var entry = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { Glyph = glyph },
                IsEnabled = enabled,
                FontSize = 14
            };
            entry.Click += (_, _) => run();
            menu.Items.Add(entry);
            return entry;
        }
    }

    private static void MarkDestructive(MenuFlyoutItem entry)
    {
        var red = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"];
        entry.Foreground = red;
        // The item's template replaces its foreground while it is pointed at or pressed.
        entry.Resources["MenuFlyoutItemForegroundPointerOver"] = red;
        entry.Resources["MenuFlyoutItemForegroundPressed"] = red;
    }

    private async Task CreateDesktopShortcutAsync(LibraryItem item)
    {
        ViewModel.ActionErrorMessage = string.Empty;
        try
        {
            if (App.GetService<LauncherLibrary>().GetGameInfo(item.Name) is { } game)
                await App.GetService<IGameShortcutManager>().CreateAsync(game, GameShortcutLocation.Desktop);
        }
        catch (Exception error)
        {
            App.GetService<Serilog.ILogger>().Warning("Failed to create desktop shortcut for {AppName}: {ErrorType}",
                item.Name, error.GetType().Name);
            ViewModel.ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat,
                UiStrings.TheDesktopShortcutCouldNotBeCreated, UiStrings.TryCreatingItAgainFromGameProperties);
        }
    }

    private void OpenInstallFolder(LibraryItem item)
    {
        ViewModel.ActionErrorMessage = string.Empty;
        try
        {
            var path = App.GetService<LauncherLibrary>().GetGameInfo(item.Name)?.LocalAppState?.InstallPath;
            if (Directory.Exists(path))
            {
                App.GetService<IFolderLauncher>().Open(path);
                return;
            }
            ShowFolderError(UiStrings.TheInstallationFolderCouldNotBeFound);
        }
        catch (Exception error)
        {
            App.GetService<Serilog.ILogger>().Warning("Failed to open installation folder for {AppName}: {ErrorType}",
                item.Name, error.GetType().Name);
            ShowFolderError(UiStrings.TheInstallationFolderCouldNotBeOpened);
        }
    }

    private void ShowFolderError(string message) =>
        ViewModel.ActionErrorMessage = UiStrings.Format(UiStrings.MessageSuggestionFormat, message,
            UiStrings.CheckThatTheInstallationFolderIsAvailableAndTryAgain);

    private async Task ShowInstallDialog(LauncherGame game)
    {
        InstallDialog.XamlRoot = XamlRoot;
        await InstallDialog.ShowAsync(game);
    }

    private static Frame FindParentFrame(DependencyObject child)
    {
        var parent = VisualTreeHelper.GetParent(child);

        while (parent != null && parent is not Microsoft.UI.Xaml.Controls.Frame)
        {
            parent = VisualTreeHelper.GetParent(parent);
        }

        return parent as Frame;
    }
}
