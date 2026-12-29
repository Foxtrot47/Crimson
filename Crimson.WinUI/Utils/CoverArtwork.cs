using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Crimson.Utils;

/// <summary>Frames cover art identically on library cards and the game page.</summary>
public static class CoverArtwork
{
    /// <summary>Shows a layer only while the image it belongs to exists, including on recycled cards.</summary>
    public static Visibility VisibleWhenSet(string? imageUrl) =>
        string.IsNullOrEmpty(imageUrl) ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Shows the placeholder only while there is no image to cover it.</summary>
    public static Visibility VisibleWhenMissing(string? imageUrl) =>
        string.IsNullOrEmpty(imageUrl) ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Portrait art fills the frame, cropped evenly around its centre by the image's own alignment;
    /// square and landscape art is fitted whole over a blurred copy of itself.
    /// </summary>
    public static void Frame(Image image, UIElement backdrop)
    {
        if (image.Source is not BitmapImage { PixelHeight: > 0 } bitmap) return;
        // Stores publish portrait covers from 9:16 up to about 0.9, so any image taller than it is wide fills the frame.
        var portrait = bitmap.PixelWidth < bitmap.PixelHeight;
        image.Stretch = portrait ? Stretch.UniformToFill : Stretch.Uniform;
        backdrop.Visibility = portrait ? Visibility.Collapsed : Visibility.Visible;
    }
}
