using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Stores;
using Crimson.Interfaces;
using Crimson.Providers;
using TKCode.Arc;

namespace Crimson.Avalonia.Views;

/// <summary>Hosts one store's storefront at a time and switches between the registered stores.</summary>
public partial class StorePage : UserControl, INavigationAware
{
    private static string? _lastProviderId;

    private readonly LauncherStores _stores = CrimsonServices.Get<LauncherStores>();
    private IDisposable? _loadingBinding;
    private string? _providerId;
    private bool _updatingPicker;

    public StorePage()
    {
        InitializeComponent();
        StorePicker.ItemsSource = _stores.Providers
            .Select(provider => new SegmentedOption
            {
                Value = provider.Id,
                Label = provider.Store!.DisplayName,
                Accessory = new Image
                {
                    Source = StoreFrontend.Get(provider.Id).Logo,
                    Width = 16,
                    Height = 16,
                    Stretch = Stretch.Uniform
                }
            })
            .ToArray();
    }

    public Task OnNavigatedTo(object parameter)
    {
        Open(parameter as StoreDestination ?? Home(_lastProviderId ?? _stores.Providers[0].Id));
        return Task.CompletedTask;
    }

    public void OnNavigatedFrom() => CloseStore();

    public bool TryGoBack()
    {
        if (StoreHost.Content is not IStoreView { Browser.WebView: { CanGoBack: true } webView }) return false;
        webView.GoBack();
        return true;
    }

    public void Open(StoreDestination destination)
    {
        if (destination.ProviderId != _providerId)
        {
            CloseStore();
            _lastProviderId = _providerId = destination.ProviderId;
            var view = StoreFrontend.Get(destination.ProviderId).CreateStoreView();
            StoreHost.Content = view;
            _loadingBinding = Loading.Bind(IsVisibleProperty,
                ((IStoreView)view).Browser.GetObservable(StoreBrowser.IsLoadingProperty));
            _updatingPicker = true;
            StorePicker.SelectedIndex = _stores.Providers.ToList().FindIndex(provider => provider.Id == _providerId);
            _updatingPicker = false;
        }

        ((IStoreView)StoreHost.Content!).Open(destination.Uri);
    }

    private StoreDestination Home(string providerId) =>
        new(providerId, _stores.Providers.First(provider => provider.Id == providerId).Store!.HomeUri);

    private void CloseStore()
    {
        _loadingBinding?.Dispose();
        _loadingBinding = null;
        (StoreHost.Content as IStoreView)?.Close();
        StoreHost.Content = null;
        _providerId = null;
    }

    private void StorePicker_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_updatingPicker || StorePicker.SelectedIndex < 0) return;
        var providerId = _stores.Providers[StorePicker.SelectedIndex].Id;
        if (providerId != _providerId) Open(Home(providerId));
    }
}
