using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace Crimson.Providers.Ea;

public sealed class EaFrontend : ILauncherFrontend
{
    public string ProviderId => EaLauncherProvider.ProviderId;
    public ILauncherSignInView CreateSignInView() => new EaLoginPage();
    public Type? StorePageType => typeof(EaStorePage);
    public string? StoreLogo => "ms-appx:///Assets/Providers/ea.png";
    public Color? StoreTileColor => Color.FromArgb(255, 255, 71, 76);
    public Func<Task>? Import => () =>
        ((App)Application.Current).GetWindow() is Views.MainWindow window
            ? window.ShowGameImportAsync(ProviderId) : Task.CompletedTask;
}
