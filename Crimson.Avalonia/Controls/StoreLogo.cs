using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Crimson.Avalonia.Stores;

namespace Crimson.Avalonia.Controls;

/// <summary>A store's bare mark. A single-colour mark takes the text colour, so it shows in both themes.</summary>
public sealed class StoreLogo : Control
{
    public static readonly StyledProperty<StoreFrontend?> StoreProperty =
        AvaloniaProperty.Register<StoreLogo, StoreFrontend?>(nameof(Store));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<StoreLogo>();

    static StoreLogo() => AffectsRender<StoreLogo>(StoreProperty, ForegroundProperty);

    public StoreFrontend? Store
    {
        get => GetValue(StoreProperty);
        set => SetValue(StoreProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Store is not { } store) return;

        var bounds = new Rect(Bounds.Size);
        if (store.LogoMask is null)
        {
            context.DrawImage(store.Logo, bounds);
            return;
        }

        using (context.PushOpacityMask(store.LogoMask, bounds))
            context.FillRectangle(Foreground ?? Brushes.White, bounds);
    }
}
