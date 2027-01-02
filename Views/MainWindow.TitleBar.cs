using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using playroom.ViewModels;

namespace playroom.Views;

/// <summary>Switches between playroom's title bar and the system's, and frames the window where the system doesn't.</summary>
public partial class MainWindow
{
    private const double TitleBarHeight = 32;

    private bool _drawsTitleBar;

    // the headless platform has no decorations to replace, so tests show the bar directly
    internal bool DrawsTitleBar
    {
        get => _drawsTitleBar;
        set
        {
            if (_drawsTitleBar == value) return;
            _drawsTitleBar = value;
            // the bar takes its height from the window, so the content keeps its size
            var change = value ? TitleBarHeight : -TitleBarHeight;
            MinHeight += change;
            if (WindowState == WindowState.Normal) Height += change;
            if (value) AppTitleBar.LoadSystemButtons();
            UpdateTitleBar();
        }
    }

    private void ApplyTitleBarSetting() =>
        ExtendClientAreaToDecorationsHint = _viewModel is { CanDrawTitleBar: true, UseSystemTitleBar: false };

    private void OnTitleBarPropertyChanged(AvaloniaPropertyChangedEventArgs e)
    {
        // follows what the platform did, not what was asked, so there is always exactly one title bar
        if (e.Property == IsExtendedIntoWindowDecorationsProperty) DrawsTitleBar = IsExtendedIntoWindowDecorations;
        else if (e.Property == WindowStateProperty || e.Property == IsActiveProperty) UpdateTitleBar();
    }

    private void UpdateTitleBar()
    {
        TitleBarArea.IsVisible = _drawsTitleBar && WindowState != WindowState.FullScreen;
        TitleBarArea.RequestedThemeVariant = _viewModel?.ShowVideoLarge == true ? ThemeVariant.Dark : null;
        AppTitleBar.ShowState(IsActive, WindowState == WindowState.Maximized);
        // windows keeps its own border, shadow and resize edges
        WindowFrame.IsVisible = ResizeEdges.IsVisible =
            _drawsTitleBar && OperatingSystem.IsLinux() && WindowState == WindowState.Normal;
    }
}
