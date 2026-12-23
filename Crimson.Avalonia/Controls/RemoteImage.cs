using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Crimson.Utils;
using Serilog;

namespace Crimson.Avalonia.Controls;

/// <summary>
/// Loads store artwork by URL. Avalonia's <see cref="Image"/> has no URL-backed source, so this
/// control resolves the URL through the shared <see cref="IArtworkCache"/>, which only fetches from
/// hosts a provider trusts, and fades the decoded bitmap in when ready. File URIs the cache already
/// handed to a view model load directly.
/// </summary>
public sealed class RemoteImage : UserControl
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<RemoteImage, string?>(nameof(Source));

    public static readonly StyledProperty<int> DecodeWidthProperty =
        AvaloniaProperty.Register<RemoteImage, int>(nameof(DecodeWidth), 480);

    // Bitmaps are decoded at display size; full-resolution store art is several MB per image.
    private const int CacheLimit = 128;

    // A whole library decoding at once would hold every full-resolution frame at the same time.
    private static readonly System.Threading.SemaphoreSlim DecodeGate = new(4, 4);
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

        if (string.IsNullOrEmpty(value))
        {
            _image.Source = null;
            return;
        }

        var decodeWidth = Math.Max(1, DecodeWidth);
        var key = $"{decodeWidth}|{value}";
        if (Cache.TryGetValue(key, out var cached))
        {
            Show(cached, generation);
            return;
        }

        try
        {
            var path = await ResolveFileAsync(value);
            if (generation != _generation) return;
            if (path is null)
            {
                _image.Source = null;
                return;
            }

            Bitmap bitmap;
            await DecodeGate.WaitAsync();
            try
            {
                if (generation != _generation) return;
                if (Cache.TryGetValue(key, out cached))
                {
                    Show(cached, generation);
                    return;
                }

                bitmap = await Task.Run(() => Decode(path, decodeWidth));
            }
            finally
            {
                DecodeGate.Release();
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

    private static async Task<string?> ResolveFileAsync(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (!uri.IsFile)
        {
            var cached = await CrimsonServices.Get<IArtworkCache>().GetImageUriAsync(value);
            if (cached is null) return null;
            uri = new Uri(cached);
        }

        return uri.LocalPath;
    }

    private static Bitmap Decode(string path, int width)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
        }
        catch (Exception exception) when (exception is not (IOException or UnauthorizedAccessException))
        {
            CrimsonServices.Get<ILogger>().Warning("Cached artwork could not be decoded and was removed ({ErrorType})",
                exception.GetType().Name);
            File.Delete(path);
            throw;
        }
    }

    private void Show(Bitmap bitmap, int generation)
    {
        if (generation != _generation) return;
        _image.Source = bitmap;
        _image.Opacity = 1;
    }
}
