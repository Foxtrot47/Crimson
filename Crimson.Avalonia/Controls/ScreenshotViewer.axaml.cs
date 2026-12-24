using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Crimson.Models;
using Crimson.Resources;

namespace Crimson.Avalonia.Controls;

/// <summary>Shows one store screenshot over the whole window.</summary>
public partial class ScreenshotViewer : UserControl
{
    public ScreenshotViewer()
    {
        InitializeComponent();
        Picture.Failed += (_, _) => ErrorText.IsVisible = true;
    }

    public void Open(StoreProductImage screenshot)
    {
        ErrorText.IsVisible = false;
        AutomationProperties.SetName(Picture,
            string.IsNullOrWhiteSpace(screenshot.AltText) ? UiStrings.GameScreenshot : screenshot.AltText);
        IsVisible = true;
        Picture.Source = screenshot.Url;
        // Focus is refused until the newly shown button has been laid out.
        Dispatcher.UIThread.Post(() => CloseButton.Focus(), DispatcherPriority.Input);
    }

    public void Close()
    {
        IsVisible = false;
        Picture.Source = null;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void CloseButton_Click(object? sender, RoutedEventArgs e) => Close();

    private void Backdrop_PointerPressed(object? sender, PointerPressedEventArgs e) => Close();

    private void Stage_PointerPressed(object? sender, PointerPressedEventArgs e) => e.Handled = true;
}
