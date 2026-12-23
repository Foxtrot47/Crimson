using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Crimson.Avalonia.Controls;

/// <summary>One cache usage row: colour swatch, name, size and a Clear button when it can be cleared.</summary>
public partial class CacheCategoryRow : UserControl
{
    public static readonly StyledProperty<IBrush?> SwatchProperty =
        AvaloniaProperty.Register<CacheCategoryRow, IBrush?>(nameof(Swatch));

    public static readonly StyledProperty<ICommand?> ClearCommandProperty =
        AvaloniaProperty.Register<CacheCategoryRow, ICommand?>(nameof(ClearCommand));

    public CacheCategoryRow()
    {
        InitializeComponent();
    }

    public IBrush? Swatch
    {
        get => GetValue(SwatchProperty);
        set => SetValue(SwatchProperty, value);
    }

    public ICommand? ClearCommand
    {
        get => GetValue(ClearCommandProperty);
        set => SetValue(ClearCommandProperty, value);
    }
}
