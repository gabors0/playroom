using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Markup.Xaml.MarkupExtensions;
using playroom.Models;

namespace playroom.Views;

/// <summary>Paints text or a shape in a member's name color, following the current theme.</summary>
public static class NameColorBrush
{
    public static readonly AttachedProperty<NameColor> ColorProperty =
        AvaloniaProperty.RegisterAttached<Control, NameColor>("Color", typeof(NameColorBrush));

    // video overlays stay dark in every theme
    public static readonly AttachedProperty<bool> OnDarkProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("OnDark", typeof(NameColorBrush));

    private static readonly AttachedProperty<IDisposable?> BindingProperty =
        AvaloniaProperty.RegisterAttached<Control, IDisposable?>("Binding", typeof(NameColorBrush));

    static NameColorBrush()
    {
        ColorProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));
        OnDarkProperty.Changed.AddClassHandler<Control>((control, _) => Update(control));
    }

    public static NameColor GetColor(Control control) => control.GetValue(ColorProperty);
    public static void SetColor(Control control, NameColor value) => control.SetValue(ColorProperty, value);
    public static bool GetOnDark(Control control) => control.GetValue(OnDarkProperty);
    public static void SetOnDark(Control control, bool value) => control.SetValue(OnDarkProperty, value);

    internal static string ResourceKey(NameColor color, bool onDark = false) =>
        $"PlayroomName{color}{(onDark ? "OnDark" : "")}";

    private static void Update(Control control)
    {
        control.GetValue(BindingProperty)?.Dispose();
        control.ClearValue(BindingProperty);

        // no color, or one from a newer version, keeps the normal text color
        var color = GetColor(control);
        if (color == NameColor.Auto || !Enum.IsDefined(color)) return;

        AvaloniaProperty target = control is Shape ? Shape.FillProperty : TextBlock.ForegroundProperty;
        control.SetValue(BindingProperty,
            control.Bind(target, new DynamicResourceExtension(ResourceKey(color, GetOnDark(control)))));
    }
}
