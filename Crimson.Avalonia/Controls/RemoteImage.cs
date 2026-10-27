using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crimson.Core;

namespace Crimson.Avalonia.Controls;

/// <summary>
/// Loads an Epic-hosted image by URL. Avalonia's <see cref="Image"/> has no URL-backed source, so
/// this control validates the URL with <see cref="EpicEndpointPolicy"/>, downloads and caches the
/// bytes, and fades the bitmap in when ready.
/// </summary>
public sealed class RemoteImage : UserControl
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<RemoteImage, string?>(nameof(Source));

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static readonly StyledProperty<int> DecodeWidthProperty =
        AvaloniaProperty.Register<RemoteImage, int>(nameof(DecodeWidth), 480);

    // Bitmaps are decoded at display size; full-resolution store art is several MB per image.
    private const int CacheLimit = 128;

    // Store art downloads land on the large object heap; loading a whole library at once
    // otherwise holds every response buffer at the same time and inflates the committed heap.
    private static readonly System.Threading.SemaphoreSlim DownloadGate = new(4, 4);
    private static readonly ConcurrentDictionary<string, Bitmap> Cache = new(StringComparer.Ordinal);

    private readonly Image _image = new() { Stretch = Stretch.UniformToFill };
    private int _generation;

    public RemoteImage()
    {
        ClipToBounds = true;

        _image.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(200)
            }
        };

        Content = _image;
    }

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    /// <summary>Pixel width the image is decoded to; keep it near the largest displayed width.</summary>
    public int DecodeWidth
    {
        get => GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceProperty)
            _ = LoadAsync(change.GetNewValue<string?>());
    }

    private async Task LoadAsync(string? value)
    {
        var generation = ++_generation;
        _image.Opacity = 0;

        if (!EpicEndpointPolicy.TryGetContentUri(value, out var uri))
        {
            _image.Source = null;
            return;
        }

        var decodeWidth = Math.Max(1, DecodeWidth);
        var key = $"{decodeWidth}|{uri.AbsoluteUri}";
        if (Cache.TryGetValue(key, out var cached))
        {
            Show(cached, generation);
            return;
        }

        try
        {
            Bitmap bitmap;
            await DownloadGate.WaitAsync();
            try
            {
                if (generation != _generation) return;
                if (Cache.TryGetValue(key, out cached))
                {
                    Show(cached, generation);
                    return;
                }

                var bytes = await Http.GetByteArrayAsync(uri);
                bitmap = await Task.Run(() =>
                {
                    using var stream = new MemoryStream(bytes);
                    return Bitmap.DecodeToWidth(stream, decodeWidth, BitmapInterpolationMode.MediumQuality);
                });
            }
            finally
            {
                DownloadGate.Release();
            }

            // Evicted bitmaps are not disposed: visible images may still reference them.
            if (Cache.Count >= CacheLimit)
                Cache.Clear();
            Cache[key] = bitmap;
            Show(bitmap, generation);
        }
        catch (Exception)
        {
            if (generation == _generation)
                _image.Source = null;
        }
    }

    private void Show(Bitmap bitmap, int generation)
    {
        if (generation != _generation) return;
        _image.Source = bitmap;
        _image.Opacity = 1;
    }
}
