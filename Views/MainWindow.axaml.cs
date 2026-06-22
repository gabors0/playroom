using Avalonia.Controls;

namespace playroom.Views;

public partial class MainWindow : Window
{
    private const double WideLayoutBreakpoint = 800;

    public MainWindow()
    {
        InitializeComponent();
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var useWideLayout = e.NewSize.Width >= WideLayoutBreakpoint;

        WideMainContent.IsVisible = useWideLayout;
        CompactMainContent.IsVisible = !useWideLayout;
    }
}
