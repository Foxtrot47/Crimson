using Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.ViewModels;

namespace Crimson.Avalonia.Controls;

public partial class CurrentDownloadControl : UserControl
{
    public CurrentDownloadControl()
    {
        InitializeComponent();
        DataContext = CrimsonServices.Get<DownloadsViewModel>();
    }
}
