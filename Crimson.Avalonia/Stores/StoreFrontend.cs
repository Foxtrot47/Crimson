using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Crimson.Avalonia.Views;
using Crimson.Providers;
using Crimson.Providers.Epic;
using Crimson.Providers.Ubisoft;

namespace Crimson.Avalonia.Stores;

/// <summary>A store's sign-in page; <see cref="Stop"/> runs when its dialog closes, signed in or not.</summary>
public interface IStoreSignInView
{
    /// <summary>For browser pages, which have no natural height; a form sizes to its content.</summary>
    double? PreferredHeight { get; }
    void Stop();
}

/// <summary>A store's embedded storefront, hosted by <see cref="StorePage"/>.</summary>
public interface IStoreView
{
    StoreBrowser Browser { get; }
    void Open(Uri uri);
    void Close();
}

/// <summary>What the shell needs to present one registered provider.</summary>
public sealed class StoreFrontend
{
    private static readonly StoreFrontend[] All =
    [
        new(EpicLauncherProvider.ProviderId, "epic", false,
            () => new EpicSignInView(), () => new EpicStoreView(), window => window.ShowEpicImportAsync()),
        new(UbisoftLauncherProvider.ProviderId, "ubisoft", true,
            () => new UbisoftSignInView(), () => new UbisoftStoreView(),
            window => window.ShowGameImportAsync(UbisoftLauncherProvider.ProviderId))
    ];

    private readonly Lazy<Bitmap> _logo;
    private readonly Lazy<IBrush?> _logoMask;

    private StoreFrontend(string providerId, string logo, bool singleColorLogo, Func<Control> createSignInView,
        Func<Control> createStoreView, Func<MainWindow, Task> import)
    {
        ProviderId = providerId;
        CreateSignInView = createSignInView;
        CreateStoreView = createStoreView;
        Import = import;
        _logo = new Lazy<Bitmap>(() =>
            new Bitmap(AssetLoader.Open(new Uri($"avares://Crimson.Avalonia/Assets/Providers/{logo}.png"))));
        _logoMask = new Lazy<IBrush?>(() => singleColorLogo ? new ImageBrush(Logo) : null);
    }

    public string ProviderId { get; }
    public Bitmap Logo => _logo.Value;

    /// <summary>The shape of a single-colour logo, to be filled with any colour; null for a full-colour one.</summary>
    public IBrush? LogoMask => _logoMask.Value;
    public Func<Control> CreateSignInView { get; }
    public Func<Control> CreateStoreView { get; }

    /// <summary>Imports games the store finds already installed.</summary>
    public Func<MainWindow, Task> Import { get; }

    public static StoreFrontend Get(string providerId) => All.First(frontend => frontend.ProviderId == providerId);
}

/// <summary>An account row paired with its store's mark.</summary>
public sealed class StoreAccountItem(LauncherAccount account)
{
    public LauncherAccount Account { get; } = account;
    public StoreFrontend Store { get; } = StoreFrontend.Get(account.ProviderId);

    public static IReadOnlyList<StoreAccountItem> Create(IEnumerable<LauncherAccount> accounts) =>
        accounts.Select(account => new StoreAccountItem(account)).ToList();
}
