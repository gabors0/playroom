using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using playroom.Services;

namespace playroom.Views;

/// <summary>playroom's own title bar: app icon, window title and the system's window buttons.</summary>
public partial class TitleBar : UserControl
{
    private WindowButtonShapes? _shapes;
    private Button? _maximize;
    private bool _isMaximized;

    public TitleBar()
    {
        InitializeComponent();
        if (OperatingSystem.IsWindows())
        {
            // windows then handles dragging, double-clicks, snapping and the window menu itself
            WindowDecorationProperties.SetElementRole(Bar, WindowDecorationsElementRole.TitleBar);
        }
        else
        {
            Bar.PointerPressed += OnBarPressed;
            if (OperatingSystem.IsLinux()) Bar.ContextRequested += OnBarContextRequested;
        }
    }

    internal string? ButtonSource => _shapes?.Source;

    // finds the buttons on first use, then again once the desktop portal has answered
    internal async void LoadSystemButtons()
    {
        if (_shapes is not null) return;
        if (!OperatingSystem.IsLinux())
        {
            ShowButtons(WindowButtonLayout.Default, WindowButtonShapes.Load(null));
            return;
        }

        var files = LinuxDesktopSettings.ReadFiles(LinuxDesktopSettings.ConfigFolder);
        Show(files);
        var portal = await LinuxDesktopSettings.ReadPortalAsync(files).ConfigureAwait(false);
        if (portal != files) Dispatcher.UIThread.Post(() => Show(portal));

        void Show(LinuxDesktopSettings settings) =>
            ShowButtons(WindowButtonLayout.Parse(settings.ButtonLayout), WindowButtonShapes.Load(settings.IconTheme));
    }

    internal void ShowButtons(WindowButtonLayout layout, WindowButtonShapes shapes)
    {
        _shapes = shapes;
        _maximize = null;
        Fill(LeftButtons, layout.Left);
        Fill(RightButtons, layout.Right);
    }

    internal void ShowState(bool isActive, bool isMaximized)
    {
        Bar.Classes.Set("inactive", !isActive);
        if (_isMaximized == isMaximized) return;
        _isMaximized = isMaximized;
        if (_maximize is null) return;
        _maximize.Content = CreateIcon(MaximizeShape);
        AutomationProperties.SetName(_maximize, MaximizeShape.ToString());
    }

    private WindowShape MaximizeShape => _isMaximized ? WindowShape.Restore : WindowShape.Maximize;

    private void Fill(StackPanel panel, IEnumerable<WindowButtonKind> kinds)
    {
        panel.Children.Clear();
        panel.Children.AddRange(kinds.Select(CreateButton));
    }

    private Button CreateButton(WindowButtonKind kind)
    {
        var (shape, role) = kind switch
        {
            WindowButtonKind.Minimize => (WindowShape.Minimize, WindowDecorationsElementRole.MinimizeButton),
            WindowButtonKind.Maximize => (MaximizeShape, WindowDecorationsElementRole.MaximizeButton),
            _ => (WindowShape.Close, WindowDecorationsElementRole.CloseButton),
        };
        var button = new Button { Name = kind + "WindowButton", Content = CreateIcon(shape) };
        button.Classes.Add("window");
        button.Classes.Set("close", kind == WindowButtonKind.Close);
        button.Classes.Set("windows", OperatingSystem.IsWindows());
        // lets Windows offer its snap layouts on the maximize button
        WindowDecorationProperties.SetElementRole(button, role);
        AutomationProperties.SetName(button, shape.ToString());
        button.Click += (_, _) => Press(kind);
        if (kind == WindowButtonKind.Maximize) _maximize = button;
        return button;
    }

    private Control CreateIcon(WindowShape shape)
    {
        var glyph = _shapes!.Glyphs[shape];
        return glyph.Character is { } character
            ? new TextBlock { Text = character, FontFamily = new FontFamily(WindowButtonShapes.WindowsFonts), FontSize = _shapes.Size }
            : new WindowGlyphIcon(glyph, _shapes.Size);
    }

    private void Press(WindowButtonKind kind)
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        switch (kind)
        {
            case WindowButtonKind.Minimize: window.WindowState = WindowState.Minimized; break;
            case WindowButtonKind.Maximize: ToggleMaximized(window); break;
            default: window.Close(); break;
        }
    }

    private void OnBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || TopLevel.GetTopLevel(this) is not Window window) return;
        if (e.ClickCount == 2) ToggleMaximized(window);
        else window.BeginMoveDrag(e);
        e.Handled = true;
    }

    private void OnBarContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.TryGetPlatformHandle() is { HandleDescriptor: "XID" } handle &&
            e.TryGetPosition(Bar, out var point))
        {
            e.Handled = X11WindowMenu.TryShow(handle.Handle, Bar.PointToScreen(point));
        }
    }

    private static void ToggleMaximized(Window window) =>
        window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}
