using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Crimson.Avalonia.Services;
using Crimson.Avalonia.Stores;
using Crimson.Avalonia.Views;
using Crimson.Core;
using Crimson.Providers;
using Crimson.Resources;

namespace Crimson.Avalonia.Controls;

/// <summary>
/// Chooses whose installed games to import. The dialog host shows one dialog at a time, so the chosen import
/// or sign-in runs after this one has closed.
/// </summary>
public partial class ImportSourceDialog : UserControl
{
    private readonly MainWindow _owner;
    private StoreAccountItem? _chosen;

    public ImportSourceDialog(MainWindow owner)
    {
        InitializeComponent();
        _owner = owner;
        Sources.ItemsSource = StoreAccountItem.Create(CrimsonServices.Get<LauncherAuthentication>().Accounts);
    }

    public async Task RunAsync()
    {
        await CrimsonServices.Get<DialogCoordinator>().ShowAsync(
            () => _owner.ShowModalAsync(UiStrings.ImportGames, this));
        if (_chosen is not { } chosen) return;
        if (chosen.Account.IsConnected) await chosen.Store.Import(_owner);
        else chosen.Account.ConnectCommand.Execute(null);
    }

    private void Source_ActionRequested(object? sender, EventArgs e)
    {
        _chosen = (sender as Control)?.DataContext as StoreAccountItem;
        _owner.CloseModal();
    }
}
