using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace playroom.Views;

/// <summary>Small info button that keeps a longer explanation in a tooltip for mouse, touch and keyboard.</summary>
public sealed class InfoTip : Button
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<InfoTip, string?>(nameof(Text));

    public InfoTip()
    {
        // styles match Button's style key, so the look hangs off a class
        Classes.Add("infoTip");
        // the default follows the pointer, which puts keyboard-opened tips in the window corner
        ToolTip.SetPlacement(this, PlacementMode.Bottom);
        Content = new PathIcon
        {
            Width = 12,
            Height = 12,
            [!PathIcon.DataProperty] = new DynamicResourceExtension("InfoRegular"),
        };
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(Button);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            ToolTip.SetTip(this, Text);
            AutomationProperties.SetName(this, "More information");
            AutomationProperties.SetHelpText(this, Text);
        }
    }

    // hover already opens the tooltip; clicks, taps and keyboard focus need to open it here
    protected override void OnClick()
    {
        base.OnClick();
        ToolTip.SetIsOpen(this, true);
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional)
        {
            ToolTip.SetIsOpen(this, true);
        }
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        ToolTip.SetIsOpen(this, false);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        ToolTip.SetIsOpen(this, false);
    }
}
