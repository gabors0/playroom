using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using playroom.Services;
using playroom.ViewModels;

namespace playroom.Views;

public partial class MainWindow : Window
{
    private const double WideLayoutBreakpoint = 800;
    private const double SeekStepSeconds = 5;
    private const double VolumeStep = 5;
    private const double AutoScrollThreshold = 80;

    private MainWindowViewModel? _viewModel;
    private bool? _isWideLayout;
    private WindowState _preFullscreenWindowState = WindowState.Normal;
    private readonly DispatcherTimer _fullscreenIdle = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private static readonly Cursor HiddenCursor = new(StandardCursorType.None);
    private IPointer? _fullscreenPointer;
    private KeyEventArgs? _handledInWindowKeyDown;
    private int _openVideoTrackFlyouts;
    private FlyoutBase? _activeTrackFlyout;

    // configurable in headless tests so idle overlay checks do not wait the full 2.5 s per key
    internal TimeSpan FullscreenIdleTimeout
    {
        get => _fullscreenIdle.Interval;
        set => _fullscreenIdle.Interval = value;
    }

    public MainWindow()
    {
        InitializeComponent();
        InitializeStudio();

        _fullscreenIdle.Tick += OnFullscreenIdle;
        FullscreenVideoOverlay.AddHandler(PointerMovedEvent, OnFullscreenInput, RoutingStrategies.Tunnel, true);
        FullscreenVideoOverlay.AddHandler(PointerPressedEvent, OnFullscreenInput, RoutingStrategies.Tunnel, true);
        FullscreenVideoOverlay.AddHandler(PointerReleasedEvent, OnFullscreenInput, RoutingStrategies.Tunnel, true);
        FullscreenVideoOverlay.AddHandler(PointerWheelChangedEvent, OnFullscreenInput, RoutingStrategies.Tunnel, true);
        FullscreenControls.AddHandler(KeyDownEvent, OnFullscreenControlKeyDown, RoutingStrategies.Bubble, handledEventsToo: true);

        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel);

        SeekBarContainer.AddHandler(PointerWheelChangedEvent, OnSeekPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        VolumeBarContainer.AddHandler(PointerWheelChangedEvent, OnVolumePointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        FullscreenSeekBarContainer.AddHandler(PointerWheelChangedEvent, OnSeekPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        FullscreenVolumeBarContainer.AddHandler(PointerWheelChangedEvent, OnVolumePointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);

        SeekSlider.AddHandler(PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekSlider.AddHandler(PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, OnSeekPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);

        FullscreenSeekSlider.AddHandler(PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        FullscreenSeekSlider.AddHandler(PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        FullscreenSeekSlider.AddHandler(PointerCaptureLostEvent, OnSeekPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);

        PropertyChanged += OnWindowPropertyChanged;
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        ApplyLayout(ClientSize.Width >= WideLayoutBreakpoint);
        AttachOsMedia();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime)
        {
            _viewModel?.CheckForUpdatesOnStartup();
        }
    }

    private void AttachOsMedia()
    {
        if (_viewModel is null)
        {
            return;
        }

        var handle = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        _viewModel.AttachOsMediaWindow(handle, RaiseWindowFromOs);
    }

    private void RaiseWindowFromOs()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (!IsVisible)
        {
            Show();
        }

        Activate();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _fullscreenIdle.Stop();
        _handledInWindowKeyDown = null;
        DetachViewModel();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachViewModel();

        if (DataContext is MainWindowViewModel vm)
        {
            _viewModel = vm;
            ApplyPalette();
            ApplyTitleBarSetting();
            UpdateTitleBar();
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            _viewModel.ChatMessages.CollectionChanged += OnChatMessagesChanged;
            _viewModel.Player.PropertyChanged += OnPlayerPropertyChanged;
            _viewModel.PlaybackActivityShown += ShowFullscreenControls;

            if (_isWideLayout is not null)
            {
                ApplyLayout(ClientSize.Width >= WideLayoutBreakpoint, localModeChanged: true);
                AttachOsMedia();
            }
            else
            {
                UpdateChatTabOpenState();
            }
        }
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.ChatMessages.CollectionChanged -= OnChatMessagesChanged;
        _viewModel.Player.PropertyChanged -= OnPlayerPropertyChanged;
        _viewModel.PlaybackActivityShown -= ShowFullscreenControls;
        _viewModel.SyncDetails.Close();
        _viewModel.Player.Stop();
        _viewModel = null;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsClearQueuePending) && _viewModel?.IsClearQueuePending == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel?.IsClearQueuePending == true) CancelClearQueueButton.Focus();
            }, DispatcherPriority.Input);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsLocalModePending) && _viewModel?.IsLocalModePending == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel?.IsLocalModePending == true) CancelLocalModeButton.Focus();
            }, DispatcherPriority.Input);
        }

        if (e.PropertyName == nameof(MainWindowViewModel.IsRestartPending) && _viewModel?.IsRestartPending == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_viewModel?.IsRestartPending == true) CancelRestartButton.Focus();
            }, DispatcherPriority.Input);
        }

        if (e.PropertyName is nameof(MainWindowViewModel.Preset)
            or nameof(MainWindowViewModel.ThemePreference)
            or nameof(MainWindowViewModel.AccentMode)
            or nameof(MainWindowViewModel.CustomAccent)
            or nameof(MainWindowViewModel.SelectedDokiTheme)
            or nameof(MainWindowViewModel.Background)
            or nameof(MainWindowViewModel.HasWindowBackgroundImage)
            or nameof(MainWindowViewModel.BackgroundOpacity))
        {
            ApplyPalette();
        }
        if (e.PropertyName == nameof(MainWindowViewModel.UseSystemTitleBar)) ApplyTitleBarSetting();
        if (e.PropertyName == nameof(MainWindowViewModel.ShowVideoLarge)) UpdateTitleBar();
        if (e.PropertyName == nameof(MainWindowViewModel.IsLocalMode))
        {
            ApplyLayout(ClientSize.Width >= WideLayoutBreakpoint, localModeChanged: true);
        }
        if (e.PropertyName == nameof(MainWindowViewModel.DiscoverOpen) && _viewModel is { DiscoverOpen: true })
        {
            Dispatcher.UIThread.Post(() =>
            {
                DiscoverySearchBox.Focus();
                DiscoverySearchBox.SelectAll();
            }, DispatcherPriority.Input);
        }
        if (e.PropertyName == nameof(MainWindowViewModel.VideoViewMode))
        {
            SyncVideoViewMode(_viewModel?.VideoViewMode ?? VideoViewMode.Inline);
        }
    }

    // keeps window fullscreen state and overlay controls aligned with inline, in-window and fullscreen video modes
    private void SyncVideoViewMode(VideoViewMode mode)
    {
        if (mode == VideoViewMode.Fullscreen)
        {
            if (WindowState != WindowState.FullScreen)
            {
                _preFullscreenWindowState = WindowState;
                WindowState = WindowState.FullScreen;
            }

            FocusFullscreenOverlay();
            ShowFullscreenControls();
            return;
        }

        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _preFullscreenWindowState;
        }

        if (mode == VideoViewMode.Window)
        {
            FocusFullscreenOverlay();
            ShowFullscreenControls();
        }
        else
        {
            _fullscreenIdle.Stop();
            _fullscreenPointer = null;
            FullscreenVideoOverlay.Cursor = null;
        }
    }

    // VideoViewMode notifies before ShowVideoLarge updates IsVisible, so defer focus until the overlay is visible
    private void FocusFullscreenOverlay()
    {
        if (FullscreenVideoOverlay.Focus())
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.ShowVideoLarge == true && !FullscreenVideoOverlay.IsKeyboardFocusWithin)
            {
                FullscreenVideoOverlay.Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void OnFullscreenInput(object? sender, PointerEventArgs e)
    {
        _fullscreenPointer = e.Pointer;
        ShowFullscreenControls();
    }

    // keeps visible fullscreen controls alive when a focused slider, combo box or button consumes a key
    private void OnFullscreenControlKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled && !ReferenceEquals(e, _handledInWindowKeyDown))
        {
            ShowFullscreenControls();
        }
    }

    private void ShowFullscreenControls()
    {
        if (_viewModel?.ShowVideoLarge != true) return;
        _fullscreenIdle.Stop();
        FullscreenVideoOverlay.Cursor = null;
        FullscreenControls.IsVisible = true;
        _fullscreenIdle.Start();
    }

    private void OnFullscreenIdle(object? sender, EventArgs e)
    {
        // keep an active drag, quality popup or track flyout usable even when the pointer is stationary
        if (FullscreenQuality.IsDropDownOpen ||
            _openVideoTrackFlyouts > 0 ||
            _fullscreenPointer?.Captured is Visual captured && FullscreenControls.IsVisualAncestorOf(captured))
            return;

        _fullscreenIdle.Stop();
        if (FullscreenControls.IsKeyboardFocusWithin) FullscreenVideoOverlay.Focus();
        foreach (var control in FullscreenControls.GetVisualDescendants().OfType<Control>())
        {
            if (ToolTip.GetIsOpen(control)) ToolTip.SetIsOpen(control, false);
        }
        FullscreenControls.IsVisible = false;
        FullscreenVideoOverlay.Cursor = HiddenCursor;
    }

    private void OnVideoTrackFlyoutOpened(object? sender, EventArgs e)
    {
        _openVideoTrackFlyouts++;
        _activeTrackFlyout = sender as FlyoutBase;
        if (_viewModel?.ShowVideoLarge == true) ShowFullscreenControls();
    }

    private void OnVideoTrackFlyoutClosed(object? sender, EventArgs e)
    {
        _openVideoTrackFlyouts = Math.Max(0, _openVideoTrackFlyouts - 1);
        if (ReferenceEquals(_activeTrackFlyout, sender))
        {
            _activeTrackFlyout = null;
        }

        if (_viewModel?.ShowVideoLarge == true && _openVideoTrackFlyouts == 0)
        {
            FocusFullscreenOverlay();
        }
    }

    // clear focus from text inputs when clicking non-text controls (such as the inline video or transport buttons)
    // so Space immediately toggles playback instead of typing into the previously focused input
    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsTextInputFocused())
        {
            return;
        }

        if (e.Source is Visual source &&
            (source.FindAncestorOfType<TextBox>(includeSelf: true) is not null ||
             source.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) is not null ||
             source.FindAncestorOfType<NumericUpDown>(includeSelf: true) is not null))
        {
            return;
        }

        FocusManager?.Focus(null);
    }

    private void OnTrackChoiceClick(object? sender, RoutedEventArgs e)
    {
        var flyout = _activeTrackFlyout;
        if (flyout is not null)
        {
            // hide after Button.OnClick finishes executing Command, otherwise detaching the flyout clears the binding
            Dispatcher.UIThread.Post(flyout.Hide);
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        OnTitleBarPropertyChanged(e);
        if (e.Property == WindowStateProperty &&
            e.OldValue is WindowState.FullScreen &&
            e.NewValue is not WindowState.FullScreen &&
            _viewModel?.IsVideoFullscreen == true)
        {
            _viewModel.VideoViewMode = VideoViewMode.Inline;
        }
    }

    private void OnVideoDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel is null || !_viewModel.Player.HasVideo || e.Source is not Visual source)
        {
            return;
        }

        // ignore double-clicks originating on interactive overlay controls
        if (source.FindAncestorOfType<Button>(includeSelf: true) is not null ||
            source.FindAncestorOfType<Slider>(includeSelf: true) is not null ||
            source.FindAncestorOfType<ComboBox>(includeSelf: true) is not null ||
            source.FindAncestorOfType<Thumb>(includeSelf: true) is not null)
        {
            return;
        }

        _viewModel.TheaterCommand.Execute(null);
        e.Handled = true;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyLayout(e.NewSize.Width >= WideLayoutBreakpoint);
    }

    // switches between side-by-side and tabbed layouts while keeping the active tab in sync
    private void ApplyLayout(bool isWideWindow, bool localModeChanged = false)
    {
        var isLocalMode = _viewModel?.IsLocalMode == true;
        var useWideLayout = isWideWindow && !isLocalMode;

        if (_isWideLayout != useWideLayout)
        {
            if (_isWideLayout == null && !useWideLayout && !isLocalMode)
                CompactTabControl.SelectedItem = CompactRoomTab;
            if (_isWideLayout is not null)
            {
                if (useWideLayout)
                {
                    if (ReferenceEquals(CompactTabControl.SelectedItem, CompactSettingsTab))
                    {
                        WideTabControl.SelectedItem = WideSettingsTab;
                    }
                    else if (ReferenceEquals(CompactTabControl.SelectedItem, CompactChatTab))
                    {
                        WideTabControl.SelectedItem = WideChatTab;
                    }
                    else if (ReferenceEquals(CompactTabControl.SelectedItem, CompactRoomTab) || localModeChanged)
                    {
                        WideTabControl.SelectedItem = WideRoomTab;
                    }
                }
                else
                {
                    if (ReferenceEquals(WideTabControl.SelectedItem, WideSettingsTab))
                    {
                        CompactTabControl.SelectedItem = CompactSettingsTab;
                    }
                    else if (isLocalMode || _viewModel?.Player.HasVideo == true)
                    {
                        CompactTabControl.SelectedItem = CompactQueueTab;
                    }
                    else if (ReferenceEquals(WideTabControl.SelectedItem, WideChatTab))
                    {
                        CompactTabControl.SelectedItem = CompactChatTab;
                    }
                    else
                    {
                        CompactTabControl.SelectedItem = CompactRoomTab;
                    }
                }
            }

            _isWideLayout = useWideLayout;
            WideMainContent.IsVisible = useWideLayout;
            CompactTabControl.IsVisible = !useWideLayout;
        }

        if (localModeChanged && !useWideLayout)
        {
            if (isLocalMode)
            {
                // never leave a hidden room or chat tab selected in local mode
                if (ReferenceEquals(CompactTabControl.SelectedItem, CompactRoomTab) ||
                    ReferenceEquals(CompactTabControl.SelectedItem, CompactChatTab))
                {
                    CompactTabControl.SelectedItem = CompactQueueTab;
                }
            }
            else if (ReferenceEquals(CompactTabControl.SelectedItem, CompactQueueTab))
            {
                // exiting local mode from the queue tab lands on the room join screen
                CompactTabControl.SelectedItem = CompactRoomTab;
            }
        }
        UpdateChatTabOpenState();
    }

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender) || sender is not TabControl tabs)
        {
            return;
        }

        UpdateChatTabOpenState();

        var isChatSelected = ReferenceEquals(tabs.SelectedItem, WideChatTab) ||
                             ReferenceEquals(tabs.SelectedItem, CompactChatTab);

        if (isChatSelected)
        {
            Dispatcher.UIThread.Post(() => ScrollChatToBottom(force: true), DispatcherPriority.Background);
            return;
        }

        if (ReferenceEquals(tabs.SelectedItem, CompactQueueTab) &&
            _viewModel?.Player.CurrentTrack is { } track)
        {
            Dispatcher.UIThread.Post(() => ScrollQueueToTrack(track), DispatcherPriority.Background);
        }
    }

    private bool IsChatTabSelected =>
        (WideMainContent.IsVisible && ReferenceEquals(WideTabControl.SelectedItem, WideChatTab)) ||
        (CompactTabControl.IsVisible && ReferenceEquals(CompactTabControl.SelectedItem, CompactChatTab));

    private void UpdateChatTabOpenState()
    {
        if (_viewModel is not null)
        {
            _viewModel.IsChatTabOpen = IsChatTabSelected;
        }
    }

    private Control ActiveContentRoot => WideMainContent.IsVisible ? WideMainContent : CompactTabControl;

    private TabControl ActiveTabControl => WideMainContent.IsVisible ? WideTabControl : CompactTabControl;

    private void OnChatMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add)
        {
            return;
        }

        var forceScroll = IsChatInputFocused();

        Dispatcher.UIThread.Post(() => ScrollChatToBottom(forceScroll), DispatcherPriority.Background);
    }

    private void ScrollChatToBottom(bool force)
    {
        foreach (var scrollViewer in this.GetVisualDescendants().OfType<ScrollViewer>().Where(sv => sv.Name == "ChatScrollViewer"))
        {
            var nearBottom = scrollViewer.ScrollBarMaximum.Y <= 0 ||
                             scrollViewer.Offset.Y >= scrollViewer.ScrollBarMaximum.Y - AutoScrollThreshold;

            if (force || nearBottom)
            {
                scrollViewer.ScrollToEnd();
            }
        }
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack) or nameof(PlayerViewModel.IsPlaying))
            ShowFullscreenControls();

        if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack) && _viewModel?.Player.CurrentTrack is { } track)
        {
            Dispatcher.UIThread.Post(() => ScrollQueueToTrack(track), DispatcherPriority.Background);
        }
    }

    private void ScrollQueueToTrack(QueueTrackViewModel track)
    {
        foreach (var listBox in this.GetVisualDescendants().OfType<ListBox>().Where(lb => lb.Name == "QueueListBox"))
        {
            listBox.ScrollIntoView(track);
        }
    }

    private void OnSeekPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is null || !_viewModel.CanSeek)
        {
            return;
        }

        if (e.Pointer.Type == PointerType.Mouse &&
            e.GetCurrentPoint(sender as Visual).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
        {
            return;
        }

        _viewModel.Player.BeginSeek();
    }

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Mouse && e.InitialPressMouseButton != MouseButton.Left)
        {
            return;
        }

        _viewModel?.Player.EndSeek();
    }

    private void OnSeekPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _viewModel?.Player.EndSeek();
    }

    private void OnSeekPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        // dismiss any open hover label so it cannot linger over the slider while scrolling
        ToolTip.SetIsOpen(SeekSlider, false);
        ToolTip.SetIsOpen(FullscreenSeekSlider, false);

        if (_viewModel is null || !_viewModel.CanSeek || e.Delta.Y == 0)
        {
            return;
        }

        _viewModel.SeekBy(Math.Sign(e.Delta.Y) * SeekStepSeconds);
        e.Handled = true;
    }

    private void OnVolumePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        // dismiss any open hover label so it cannot linger over the slider while scrolling
        ToolTip.SetIsOpen(VolumeSlider, false);
        ToolTip.SetIsOpen(FullscreenVolumeSlider, false);

        if (_viewModel is null || e.Delta.Y == 0)
        {
            return;
        }

        _viewModel.Player.AdjustVolume(Math.Sign(e.Delta.Y) * VolumeStep);
        e.Handled = true;
    }

    private void OnQueueDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_viewModel is null || e.Source is not Visual source)
        {
            return;
        }

        var item = source.FindAncestorOfType<ListBoxItem>(includeSelf: true);

        if (item?.DataContext is QueueTrackViewModel track)
        {
            _viewModel.PlayTrackCommand.Execute(track);
            e.Handled = true;
        }
    }

    private void OnQueueKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null || sender is not ListBox { SelectedItem: QueueTrackViewModel track })
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            _viewModel.PlayTrackCommand.Execute(track);
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Delete or Key.Back && _viewModel.CanEditQueue)
        {
            _viewModel.RemoveTrackCommand.Execute(track);
            e.Handled = true;
        }
    }

    private void OnQueueMenuOpening(object? sender, CancelEventArgs e)
    {
        if (_viewModel is null || sender is not ContextMenu menu ||
            (menu.DataContext ?? menu.PlacementTarget?.DataContext) is not QueueTrackViewModel track)
        {
            e.Cancel = true;
            return;
        }

        var canPlay = _viewModel.CanControlPlayback;
        var canEdit = _viewModel.CanEditQueue;
        var showSyncNow = _viewModel.IsInNetworkedRoom;
        var canSyncNow = showSyncNow && _viewModel.CanSyncTrack(track);
        var hasTopItems = canPlay || canEdit;
        var hasVisibleItem = false;

        foreach (var item in menu.Items)
        {
            if (item is MenuItem menuItem)
            {
                switch (menuItem.Tag as string)
                {
                    case "Play":
                        menuItem.IsVisible = canPlay;
                        break;
                    case "MoveUp":
                    case "MoveDown":
                    case "Remove":
                        menuItem.IsVisible = canEdit;
                        break;
                    case "SyncNow":
                        menuItem.IsVisible = showSyncNow;
                        menuItem.IsEnabled = canSyncNow;
                        break;
                    case "SyncDetails":
                        menuItem.IsVisible = showSyncNow;
                        menuItem.IsEnabled = showSyncNow;
                        break;
                }

                if (menuItem.IsVisible)
                {
                    hasVisibleItem = true;
                }
            }
            else if (item is Separator { Tag: "SyncSeparator" } separator)
            {
                separator.IsVisible = hasTopItems && showSyncNow;
            }
        }

        e.Cancel = !hasVisibleItem;
    }

    private void OnQueueItemPlayClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel.PlayTrackCommand.Execute(track);
        }
    }

    private void OnQueueItemMoveUpClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel?.MoveTrack(track, up: true);
        }
    }

    private void OnQueueItemMoveDownClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel?.MoveTrack(track, up: false);
        }
    }

    private void OnQueueItemRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel.RemoveTrackCommand.Execute(track);
        }
    }

    private void OnQueueItemSyncNowClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel.SyncTrackNow(track);
        }
    }

    private void OnQueueItemSyncDetailsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel.OpenSyncDetails(track);
        }
    }

    private async void OnCopySyncDetailsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && await TryCopyTextAsync(_viewModel.SyncDetails.BuildReportText()))
        {
            _viewModel.SyncDetails.NotifyCopied();
        }
    }

    private async void OnAddFilesClick(object? sender, RoutedEventArgs e)
    {
        await PickAndAddAudioFilesAsync();
    }

    private async Task PickAndAddAudioFilesAsync()
    {
        if (_viewModel is not { IsUserInRoom: true, CanAddMedia: true })
        {
            return;
        }

        var storageProvider = TopLevel.GetTopLevel(this)?.StorageProvider;

        if (storageProvider is null || !storageProvider.CanOpen)
        {
            return;
        }

        var audioFileType = new FilePickerFileType("Media files")
        {
            Patterns = AudioMetadataReader.SupportedExtensions.Select(ext => $"*{ext}").ToArray(),
        };

        var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add media",
            AllowMultiple = true,
            FileTypeFilter = [audioFileType, FilePickerFileTypes.All],
        });

        if (files.Count == 0)
        {
            return;
        }

        var paths = new List<string>(files.Count);

        foreach (var file in files)
        {
            var localPath = file.TryGetLocalPath();

            if (!string.IsNullOrEmpty(localPath))
            {
                paths.Add(localPath);
            }
        }

        if (paths.Count > 0)
        {
            await _viewModel.AddLocalFilesAsync(paths);
        }
    }

    private async void OnCopyJoinCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.CurrentRoom is not { HasJoinCode: true } room)
        {
            return;
        }

        if (await TryCopyTextAsync(room.JoinCode))
        {
            _viewModel.NotifyJoinCodeCopied();
        }
    }

    private async void OnCopyInternetCodeClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { HasInternetCode: true } vm && await TryCopyTextAsync(vm.InternetCode))
        {
            vm.NotifyInternetCodeCopied();
        }
    }

    private async void OnCopyLanAddressClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.CurrentRoom is not { HasLanAddress: true } room)
        {
            return;
        }

        if (await TryCopyTextAsync(room.LanAddress))
        {
            _viewModel.NotifyLanAddressCopied();
        }
    }

    private async System.Threading.Tasks.Task<bool> TryCopyTextAsync(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;

            if (clipboard is null)
            {
                return false;
            }

            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void OnCancelClearQueue(object? sender, PointerPressedEventArgs e)
    {
        _viewModel?.CancelClearQueueCommand.Execute(null);
        e.Handled = true;
    }

    private void OnCancelLocalMode(object? sender, PointerPressedEventArgs e)
    {
        _viewModel?.CancelLocalModeCommand.Execute(null);
        e.Handled = true;
    }

    private void OnCancelRestart(object? sender, PointerPressedEventArgs e)
    {
        _viewModel?.CancelRestartCommand.Execute(null);
        e.Handled = true;
    }

    private void OnLocalModeToggleChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch toggle || _viewModel is null)
        {
            return;
        }

        var desired = toggle.IsChecked == true;
        if (desired == _viewModel.IsLocalMode)
        {
            return;
        }

        _viewModel.IsLocalMode = desired;
        if (toggle.IsChecked != _viewModel.IsLocalMode)
        {
            toggle.SetCurrentValue(ToggleSwitch.IsCheckedProperty, _viewModel.IsLocalMode);
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        _handledInWindowKeyDown = null;

        if (_viewModel is null)
        {
            return;
        }

        var acted = HandleWindowKeyDown(e);

        if (e.Handled)
        {
            _handledInWindowKeyDown = e;
        }

        if (acted && _viewModel.ShowVideoLarge)
        {
            ShowFullscreenControls();
        }
    }

    // returns true only when the keypress performed an action (so unbound keys do not reveal fullscreen controls)
    private bool HandleWindowKeyDown(KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return false;
        }

        if (_viewModel.IsClearQueuePending)
        {
            if (e.Key == Key.Escape)
            {
                _viewModel.CancelClearQueueCommand.Execute(null);
                e.Handled = true;
            }
            return false;
        }

        if (_viewModel.IsLocalModePending)
        {
            if (e.Key == Key.Escape)
            {
                _viewModel.CancelLocalModeCommand.Execute(null);
                e.Handled = true;
            }
            return false;
        }

        if (_viewModel.IsRestartPending)
        {
            if (e.Key == Key.Escape)
            {
                _viewModel.CancelRestartCommand.Execute(null);
                e.Handled = true;
            }
            return false;
        }

        // hardware media and volume keys work anywhere
        if (e.Key == Key.Escape && (_viewModel.DiscoverOpen || _viewModel.ShowVideoLarge))
        {
            if (_viewModel.DiscoverOpen) _viewModel.DiscoverOpen = false;
            else if (_viewModel.SyncDetails.IsOpen) _viewModel.SyncDetails.Close();
            else _viewModel.VideoViewMode = VideoViewMode.Inline;
            e.Handled = true;
            return true;
        }
        // on Windows, SMTC handles global media keys even while the window is focused
        var osHandlesMediaKeys = OperatingSystem.IsWindows() && _viewModel.IsOsMediaActive;
        switch (e.Key)
        {
            case Key.MediaPlayPause when !osHandlesMediaKeys:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PlayPauseCommand.Execute(null);
                    return true;
                }

                return false;

            case Key.MediaStop when !osHandlesMediaKeys:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    if (_viewModel.Player.Session is not null)
                    {
                        _viewModel.Player.Pause();
                    }
                    else
                    {
                        _viewModel.Player.Stop();
                    }

                    return true;
                }

                return false;

            case Key.MediaNextTrack when !osHandlesMediaKeys:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.NextCommand.Execute(null);
                    return true;
                }

                return false;

            case Key.MediaPreviousTrack when !osHandlesMediaKeys:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PreviousCommand.Execute(null);
                    return true;
                }

                return false;

            case Key.VolumeMute:
                _viewModel.Player.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                return true;

            case Key.VolumeUp:
                _viewModel.Player.AdjustVolume(VolumeStep);
                e.Handled = true;
                return true;

            case Key.VolumeDown:
                _viewModel.Player.AdjustVolume(-VolumeStep);
                e.Handled = true;
                return true;
        }

        var isTextInput = IsTextInputFocused();

        // space always toggles playback outside text inputs, never clicking focused controls
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && !isTextInput)
        {
            e.Handled = true;
            if (_viewModel.CanControlPlayback)
            {
                _viewModel.Player.PlayPauseCommand.Execute(null);
                return true;
            }

            return false;
        }

        if (_viewModel.DiscoverOpen) return false;
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var hasPrimaryMod = (e.KeyModifiers & primaryMod) == primaryMod;
        var hasAlt = (e.KeyModifiers & KeyModifiers.Alt) != 0;
        var hasShift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

        // escape clears focus from text boxes, closes sync details and dismisses status errors
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            var handled = false;

            if (_viewModel.SyncDetails.IsOpen)
            {
                _viewModel.SyncDetails.Close();
                handled = true;
            }

            if (_viewModel.HasStatusError)
            {
                _viewModel.ClearStatusError();
                handled = true;
            }

            if (isTextInput)
            {
                FocusManager?.Focus(null);
                handled = true;
            }

            if (handled)
            {
                e.Handled = true;
            }

            return handled;
        }

        // ctrl / cmd shortcuts
        if (hasPrimaryMod && !hasAlt)
        {
            if (e.Key == Key.Tab)
            {
                e.Handled = true;
                if (!_viewModel.ShowVideoLarge)
                {
                    CycleActiveTab(hasShift ? -1 : 1);
                    return true;
                }

                return false;
            }

            if (!hasShift)
            {
                switch (e.Key)
                {
                    case Key.Q:
                        _viewModel.ExitCommand.Execute(null);
                        e.Handled = true;
                        return true;

                    case Key.O:
                        if (!_viewModel.ShowVideoLarge && _viewModel.IsUserInRoom && _viewModel.CanAddMedia)
                        {
                            _ = PickAndAddAudioFilesAsync();
                            e.Handled = true;
                            return true;
                        }

                        return false;

                    case Key.D1:
                    case Key.NumPad1:
                        e.Handled = true;
                        if (!_viewModel.ShowVideoLarge)
                        {
                            FocusQueue();
                            return true;
                        }

                        return false;

                    case Key.D2:
                    case Key.NumPad2:
                        e.Handled = true;
                        if (!_viewModel.ShowVideoLarge && !_viewModel.IsLocalMode)
                        {
                            SelectSection(Section.Room);
                            return true;
                        }

                        return false;

                    case Key.D3:
                    case Key.NumPad3:
                        e.Handled = true;
                        if (!_viewModel.ShowVideoLarge && !_viewModel.IsLocalMode)
                        {
                            SelectSection(Section.Chat);
                            FocusChatInput();
                            return true;
                        }

                        return false;

                    case Key.D4:
                    case Key.NumPad4:
                    case Key.OemComma:
                        e.Handled = true;
                        if (!_viewModel.ShowVideoLarge)
                        {
                            SelectSection(Section.Settings);
                            return true;
                        }

                        return false;

                    case Key.Up:
                        _viewModel.Player.AdjustVolume(VolumeStep);
                        e.Handled = true;
                        return true;

                    case Key.Down:
                        _viewModel.Player.AdjustVolume(-VolumeStep);
                        e.Handled = true;
                        return true;

                    case Key.Right when !isTextInput:
                        e.Handled = true;
                        if (_viewModel.CanControlPlayback)
                        {
                            _viewModel.Player.NextCommand.Execute(null);
                            return true;
                        }

                        return false;

                    case Key.Left when !isTextInput:
                        e.Handled = true;
                        if (_viewModel.CanControlPlayback)
                        {
                            _viewModel.Player.PreviousCommand.Execute(null);
                            return true;
                        }

                        return false;
                }
            }

            return false;
        }

        // single-key shortcuts: never intercept while typing
        if (e.KeyModifiers != KeyModifiers.None || isTextInput)
        {
            return false;
        }

        switch (e.Key)
        {
            case Key.K:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PlayPauseCommand.Execute(null);
                    return true;
                }

                return false;

            case Key.J:
                e.Handled = true;
                if (_viewModel.CanSeek)
                {
                    _viewModel.SeekBy(-SeekStepSeconds);
                    return true;
                }

                return false;

            case Key.Left when !IsArrowConsumedByFocusedControl():
                if (_viewModel.CanSeek)
                {
                    _viewModel.SeekBy(-SeekStepSeconds);
                    e.Handled = true;
                    return true;
                }

                return false;

            case Key.L:
                e.Handled = true;
                if (_viewModel.CanSeek)
                {
                    _viewModel.SeekBy(SeekStepSeconds);
                    return true;
                }

                return false;

            case Key.Right when !IsArrowConsumedByFocusedControl():
                if (_viewModel.CanSeek)
                {
                    _viewModel.SeekBy(SeekStepSeconds);
                    e.Handled = true;
                    return true;
                }

                return false;

            case Key.P:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PreviousCommand.Execute(null);
                    return true;
                }

                return false;

            case Key.N:
                e.Handled = true;
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.NextCommand.Execute(null);
                    return true;
                }

                return false;

            case Key.M:
                _viewModel.Player.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                return true;

            case Key.F:
                if (_viewModel.Player.HasVideo)
                {
                    _viewModel.TheaterCommand.Execute(null);
                    e.Handled = true;
                    return true;
                }

                return false;

            case Key.T:
                if (_viewModel.Player.HasVideo)
                {
                    _viewModel.MaximizeVideoCommand.Execute(null);
                    e.Handled = true;
                    return true;
                }

                return false;

            case Key.C:
                if (_viewModel.Player.HasSubtitleTracks)
                {
                    _viewModel.Player.ToggleSubtitlesCommand.Execute(null);
                    e.Handled = true;
                    return true;
                }

                return false;

            case Key.OemQuestion:
                if (_viewModel.ShowVideoLarge)
                {
                    e.Handled = true;
                    return false;
                }

                if (_viewModel.IsUserInRoom && !_viewModel.IsLocalMode)
                {
                    SelectSection(Section.Chat);
                    FocusChatInput();
                    e.Handled = true;
                    return true;
                }

                return false;
        }

        return false;
    }

    // prevent focused buttons or toggles from synthesizing a click on space release
    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        if (!_viewModel.HasPendingConfirmation && e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && !IsTextInputFocused())
        {
            e.Handled = true;
        }
    }

    private enum Section
    {
        Room,
        Chat,
        Settings,
    }

    private void SelectSection(Section section)
    {
        if (_viewModel?.ShowVideoLarge == true ||
            (_viewModel?.IsLocalMode == true && section is Section.Room or Section.Chat))
        {
            return;
        }

        if (WideMainContent.IsVisible)
        {
            WideTabControl.SelectedItem = section switch
            {
                Section.Room => WideRoomTab,
                Section.Chat => WideChatTab,
                _ => WideSettingsTab,
            };
        }
        else
        {
            CompactTabControl.SelectedItem = section switch
            {
                Section.Room => CompactRoomTab,
                Section.Chat => CompactChatTab,
                _ => CompactSettingsTab,
            };
        }
    }

    private void FocusQueue()
    {
        if (_viewModel?.ShowVideoLarge == true)
        {
            return;
        }

        if (!WideMainContent.IsVisible)
        {
            CompactTabControl.SelectedItem = CompactQueueTab;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.ShowVideoLarge == true)
            {
                return;
            }

            var queueList = ActiveContentRoot
                .GetVisualDescendants()
                .OfType<ListBox>()
                .FirstOrDefault(lb => lb.Name == "QueueListBox" && lb.IsEffectivelyVisible);

            queueList?.Focus();
        }, DispatcherPriority.Input);
    }

    private void FocusChatInput()
    {
        if (_viewModel is not { IsUserInRoom: true, IsLocalMode: false, ShowVideoLarge: false })
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_viewModel?.ShowVideoLarge == true)
            {
                return;
            }

            var chatBox = ActiveContentRoot
                .GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(tb => tb.Name == "ChatInputBox" && tb.IsEffectivelyVisible);

            chatBox?.Focus();
        }, DispatcherPriority.Input);
    }

    private void CycleActiveTab(int delta)
    {
        if (_viewModel?.ShowVideoLarge == true)
        {
            return;
        }
        var tabs = ActiveTabControl;
        var visibleTabs = tabs.Items.OfType<TabItem>().Where(tab => tab.IsVisible).ToList();

        if (visibleTabs.Count <= 1)
        {
            return;
        }

        var currentIndex = tabs.SelectedItem is TabItem selected ? visibleTabs.IndexOf(selected) : -1;
        var nextIndex = currentIndex < 0
            ? 0
            : (currentIndex + delta + visibleTabs.Count) % visibleTabs.Count;

        tabs.SelectedItem = visibleTabs[nextIndex];
    }

    private bool IsTextInputFocused()
    {
        var focused = FocusManager?.GetFocusedElement();

        if (focused is TextBox or TextPresenter or AutoCompleteBox or NumericUpDown)
        {
            return true;
        }

        return focused is Visual visual &&
               (visual.FindAncestorOfType<TextBox>() is not null ||
                visual.FindAncestorOfType<AutoCompleteBox>() is not null ||
                visual.FindAncestorOfType<NumericUpDown>() is not null);
    }

    private bool IsChatInputFocused()
    {
        var focused = FocusManager?.GetFocusedElement();

        if (focused is TextBox { Name: "ChatInputBox" })
        {
            return true;
        }

        return focused is Visual visual &&
               visual.FindAncestorOfType<TextBox>() is { Name: "ChatInputBox" };
    }

    private bool IsArrowConsumedByFocusedControl()
    {
        var focused = FocusManager?.GetFocusedElement();

        if (focused is Slider or Thumb or ComboBox or ComboBoxItem or TabItem or TabStrip
            or RadioButton or SelectableTextBlock)
        {
            return true;
        }

        return focused is Visual visual &&
               (visual.FindAncestorOfType<RadioButton>() is not null ||
                visual.FindAncestorOfType<SelectableTextBlock>() is not null);
    }
}
