using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace SampleApp.Controls;

/// <summary>A small rounded label.</summary>
public class Badge : Border
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<Badge, string?>(nameof(Text));

    public static readonly AttachedProperty<int> LevelProperty =
        AvaloniaProperty.RegisterAttached<Badge, Control, int>("Level");

    /// <summary>The text shown in the badge.</summary>
    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public static int GetLevel(Control control) => control.GetValue(LevelProperty);
    public static void SetLevel(Control control, int value) => control.SetValue(LevelProperty, value);

    static Badge()
    {
        TextProperty.Changed.AddClassHandler<Badge>((badge, e) =>
            badge.Child = new TextBlock { Text = e.NewValue as string, Foreground = Brushes.White, Margin = new Thickness(6, 2) });
    }

    public Badge()
    {
        Background = Brushes.SteelBlue;
        CornerRadius = new CornerRadius(8);
        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
    }
}
