using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Crimson.Avalonia.Services;
using Crimson.Core;
using Crimson.Utils;
using Serilog;
using SkiaSharp;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Primitives;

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

    private readonly Panel _layers = new();
    private readonly Image _image = new() { Stretch = Stretch.UniformToFill };
    private LucideIcon? _placeholder;
    private ArcSpinner? _spinner;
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

        _layers.Children.Add(_image);
        Content = _layers;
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

    /// <summary>
    /// Blur strength in decoded pixels; none by default. The bitmap itself is blurred, so it costs
    /// nothing to draw; pair it with a small <see cref="DecodeWidth"/>.
    /// </summary>
    public float BlurSigma { get; set; }

    public Stretch Stretch
    {
        get => _image.Stretch;
        set => _image.Stretch = value;
    }

    /// <summary>Size of the icon shown where there is no artwork; none by default.</summary>
    public double PlaceholderSize
    {
        get => _placeholder?.Size ?? 0;
        set
        {
            _placeholder ??= AddBehind(new LucideIcon { Kind = LucideIconKind.Gamepad2, Opacity = 0.4 });
            _placeholder.Size = value;
        }
    }

    /// <summary>Size of the spinner shown while the artwork loads; none by default.</summary>
    public double SpinnerSize
    {
        get => _spinner?.Width ?? 0;
        set
        {
            _spinner ??= AddBehind(new ArcSpinner { IsVisible = false });
            _spinner.Width = _spinner.Height = value;
        }
    }

    /// <summary>Raised when the current source could not be shown.</summary>
    public event EventHandler? Failed;

    private T AddBehind<T>(T control) where T : Control
    {
        control.HorizontalAlignment = HorizontalAlignment.Center;
        control.VerticalAlignment = VerticalAlignment.Center;
        _layers.Children.Insert(0, control);
        return control;
    }

    private void ShowState(bool loading, bool loaded)
    {
        if (_spinner is not null) _spinner.IsVisible = loading;
        if (_placeholder is not null) _placeholder.IsVisible = !loaded && !(loading && _spinner is not null);
    }

    private void ShowNothing(bool failed)
    {
        _image.Source = null;
        ShowState(loading: false, loaded: false);
        if (failed) Failed?.Invoke(this, EventArgs.Empty);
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
            ShowNothing(failed: false);
            return;
        }

        var decodeWidth = Math.Max(1, DecodeWidth);
        var blurSigma = BlurSigma;
        var key = $"{decodeWidth}|{blurSigma}|{value}";
        if (Cache.TryGetValue(key, out var cached))
        {
            Show(cached, generation);
            return;
        }

        ShowState(loading: true, loaded: false);
        try
        {
            var path = await ResolveFileAsync(value);
            if (generation != _generation) return;
            if (path is null)
            {
                ShowNothing(failed: true);
                return;
            }

            if (await DecodeAndCacheAsync(path, key, decodeWidth, blurSigma, generation) is { } bitmap)
                Show(bitmap, generation);
        }
        catch (Exception)
        {
            if (generation == _generation)
                ShowNothing(failed: true);
        }
    }

    /// <summary>Returns null when another source was set while waiting for a turn to decode.</summary>
    private async Task<Bitmap?> DecodeAndCacheAsync(string path, string key, int decodeWidth, float blurSigma,
        int generation)
    {
        Bitmap bitmap;
        await DecodeGate.WaitAsync();
        try
        {
            if (generation != _generation) return null;
            if (Cache.TryGetValue(key, out var cached)) return cached;

            bitmap = await Task.Run(() =>
            {
                var decoded = Decode(path, decodeWidth);
                return blurSigma > 0 ? Blur(decoded, blurSigma) : decoded;
            });
        }
        finally
        {
            DecodeGate.Release();
        }

        // Evicted bitmaps are not disposed: visible images may still reference them.
        if (Cache.Count >= CacheLimit)
            Cache.Clear();
        Cache[key] = bitmap;
        return bitmap;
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

    private static Bitmap Blur(Bitmap source, float sigma)
    {
        using (source)
        {
            var size = source.PixelSize;
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var pixels = new SKBitmap(info);
            source.CopyPixels(new PixelRect(size), pixels.GetPixels(), pixels.ByteCount, pixels.RowBytes);

            // Clamping at the edges keeps them opaque instead of fading them out.
            using var filter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp, null, info.Rect);
            using var paint = new SKPaint { ImageFilter = filter };
            using var blurred = new SKBitmap(info);
            using (var canvas = new SKCanvas(blurred))
                canvas.DrawBitmap(pixels, 0, 0, paint);

            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, blurred.GetPixels(), size,
                new Vector(96, 96), blurred.RowBytes);
        }
    }

    private void Show(Bitmap bitmap, int generation)
    {
        if (generation != _generation) return;
        ShowState(loading: false, loaded: true);
        _image.Source = bitmap;
        _image.Opacity = 1;
    }
}
