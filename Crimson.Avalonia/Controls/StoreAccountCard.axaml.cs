using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TKCode.Arc;

namespace Crimson.Avalonia.Controls;

/// <summary>One store with the action its account allows: sign in, or import once connected.</summary>
public partial class StoreAccountCard : UserControl
{
    public static readonly StyledProperty<bool> CanImportProperty =
        AvaloniaProperty.Register<StoreAccountCard, bool>(nameof(CanImport));

    public StoreAccountCard()
    {
        InitializeComponent();
    }

    /// <summary>Whether a connected store offers its import here.</summary>
    public bool CanImport
    {
        get => GetValue(CanImportProperty);
        set => SetValue(CanImportProperty, value);
    }

    public event EventHandler? ActionRequested;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Where stores can import, importing is the main action and signing in only leads to it.
        if (change.Property == CanImportProperty)
            SignInButton.Variant = CanImport ? ButtonVariant.Secondary : ButtonVariant.Primary;
    }

    private void ActionButton_Click(object? sender, RoutedEventArgs e) => ActionRequested?.Invoke(this, EventArgs.Empty);
}
