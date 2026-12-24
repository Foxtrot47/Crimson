using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Crimson.Avalonia.Stores;
using Crimson.Interfaces;
using Crimson.Providers;

namespace Crimson.Avalonia.Views;

/// <summary>Hosts one store's storefront; the shell opens a new page for another store.</summary>
public sealed class StorePage : UserControl, INavigationAware
{
    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<StorePage, bool>(nameof(IsLoading));

    private IStoreView? _view;

    public string? ProviderId { get; private set; }

    /// <summary>Shown by the shell: the browser is a native window that covers anything on top of it.</summary>
    public bool IsLoading
    {
        get => GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public Task OnNavigatedTo(object parameter)
    {
        var destination = (StoreDestination)parameter;
        ProviderId = destination.ProviderId;
        var view = StoreFrontend.Get(ProviderId).CreateStoreView();
        _view = (IStoreView)view;
        Bind(IsLoadingProperty, _view.Browser.GetObservable(StoreBrowser.IsLoadingProperty));
        Content = view;
        Open(destination);
        return Task.CompletedTask;
    }

    public void OnNavigatedFrom()
    {
        _view?.Close();
        _view = null;
        Content = null;
    }

    public bool TryGoBack()
    {
        if (_view is not { Browser.WebView: { CanGoBack: true } webView }) return false;
        webView.GoBack();
        return true;
    }

    /// <summary>Opens another page of the store this page hosts.</summary>
    public void Open(StoreDestination destination) => _view?.Open(destination.Uri);
}
