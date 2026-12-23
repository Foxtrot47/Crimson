using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Crimson.Avalonia.Stores;

/// <summary>The embedded browser of a storefront with its loading and error states.</summary>
public partial class StoreBrowser : UserControl
{
    public static readonly StyledProperty<bool> IsLoadingProperty =
        AvaloniaProperty.Register<StoreBrowser, bool>(nameof(IsLoading));

    private Uri? _target;

    public StoreBrowser()
    {
        InitializeComponent();
    }

    public NativeWebView WebView => Browser;

    public string Title
    {
        set => ErrorTitle.Text = value;
    }

    public bool IsLoading
    {
        get => GetValue(IsLoadingProperty);
        set => SetValue(IsLoadingProperty, value);
    }

    public void Navigate(Uri uri)
    {
        _target = uri;
        ErrorPanel.IsVisible = false;
        Browser.IsVisible = true;
        Browser.Source = uri;
    }

    public void ShowError(string message)
    {
        IsLoading = false;
        ErrorMessage.Text = message;
        ErrorPanel.IsVisible = true;
        // The browser is a separate native window and would cover the message.
        Browser.IsVisible = false;
    }

    private void RetryButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_target is null) return;
        ErrorPanel.IsVisible = false;
        Browser.IsVisible = true;
        // Assigning the same address again does not navigate.
        Browser.Navigate(_target);
    }
}
