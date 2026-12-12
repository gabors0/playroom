using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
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

    public MainWindow()
    {
        InitializeComponent();

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);

        SeekSlider.AddHandler(PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekSlider.AddHandler(PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekSlider.AddHandler(PointerCaptureLostEvent, OnSeekPointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);

        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        Closed += OnWindowClosed;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        ApplyLayout(ClientSize.Width >= WideLayoutBreakpoint);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        DetachViewModel();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachViewModel();

        if (DataContext is MainWindowViewModel vm)
        {
            _viewModel = vm;
            _viewModel.ChatMessages.CollectionChanged += OnChatMessagesChanged;
            _viewModel.Player.PropertyChanged += OnPlayerPropertyChanged;
        }
    }

    private void DetachViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.ChatMessages.CollectionChanged -= OnChatMessagesChanged;
        _viewModel.Player.PropertyChanged -= OnPlayerPropertyChanged;
        _viewModel.Player.Stop();
        _viewModel = null;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyLayout(e.NewSize.Width >= WideLayoutBreakpoint);
    }

    // switches between side-by-side and tabbed layouts while keeping the active tab in sync
    private void ApplyLayout(bool useWideLayout)
    {
        if (_isWideLayout == useWideLayout)
        {
            return;
        }

        if (_isWideLayout is not null)
        {
            if (useWideLayout)
            {
                if (CompactTabControl.SelectedIndex >= 1)
                {
                    WideTabControl.SelectedIndex = Math.Clamp(CompactTabControl.SelectedIndex - 1, 0, WideTabControl.ItemCount - 1);
                }
            }
            else
            {
                CompactTabControl.SelectedIndex = Math.Clamp(WideTabControl.SelectedIndex, 0, 2) + 1;
            }
        }

        _isWideLayout = useWideLayout;
        WideMainContent.IsVisible = useWideLayout;
        CompactTabControl.IsVisible = !useWideLayout;
    }

    private void OnTabSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender) || sender is not TabControl tabs)
        {
            return;
        }

        var isChatSelected = ReferenceEquals(tabs, WideTabControl)
            ? tabs.SelectedIndex == (int)Section.Chat
            : tabs.SelectedIndex == (int)Section.Chat + 1;

        if (isChatSelected)
        {
            Dispatcher.UIThread.Post(() => ScrollChatToBottom(force: true), DispatcherPriority.Background);
            return;
        }

        if (ReferenceEquals(tabs, CompactTabControl) &&
            tabs.SelectedIndex == 0 &&
            _viewModel?.Player.CurrentTrack is { } track)
        {
            Dispatcher.UIThread.Post(() => ScrollQueueToTrack(track), DispatcherPriority.Background);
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
        _viewModel?.Player.BeginSeek();
    }

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _viewModel?.Player.EndSeek();
    }

    private void OnSeekPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _viewModel?.Player.EndSeek();
    }

    private void OnSeekPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (_viewModel is null || !_viewModel.CanSeek || e.Delta.Y == 0)
        {
            return;
        }

        _viewModel.SeekBy(Math.Sign(e.Delta.Y) * SeekStepSeconds);
        e.Handled = true;
    }

    private void OnVolumePointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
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

    private void OnQueueItemPlayClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel.PlayTrackCommand.Execute(track);
        }
    }

    private void OnQueueItemRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { DataContext: QueueTrackViewModel track })
        {
            _viewModel.RemoveTrackCommand.Execute(track);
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

        var audioFileType = new FilePickerFileType("Audio files")
        {
            Patterns = AudioMetadataReader.SupportedExtensions.Select(ext => $"*{ext}").ToArray(),
        };

        var files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add audio files",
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

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        // hardware media and volume keys work anywhere
        switch (e.Key)
        {
            case Key.MediaPlayPause:
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PlayPauseCommand.Execute(null);
                }

                e.Handled = true;
                return;

            case Key.MediaNextTrack:
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.NextCommand.Execute(null);
                }

                e.Handled = true;
                return;

            case Key.MediaPreviousTrack:
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PreviousCommand.Execute(null);
                }

                e.Handled = true;
                return;

            case Key.VolumeMute:
                _viewModel.Player.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.VolumeUp:
                _viewModel.Player.AdjustVolume(VolumeStep);
                e.Handled = true;
                return;

            case Key.VolumeDown:
                _viewModel.Player.AdjustVolume(-VolumeStep);
                e.Handled = true;
                return;
        }

        var isTextInput = IsTextInputFocused();
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var hasPrimaryMod = (e.KeyModifiers & primaryMod) == primaryMod;
        var hasAlt = (e.KeyModifiers & KeyModifiers.Alt) != 0;
        var hasShift = (e.KeyModifiers & KeyModifiers.Shift) != 0;

        // escape clears focus from text boxes and dismisses status errors
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            var handled = false;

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

            return;
        }

        // ctrl / cmd shortcuts
        if (hasPrimaryMod && !hasAlt)
        {
            if (e.Key == Key.Tab)
            {
                CycleActiveTab(hasShift ? -1 : 1);
                e.Handled = true;
                return;
            }

            if (!hasShift)
            {
                switch (e.Key)
                {
                    case Key.Q:
                        _viewModel.ExitCommand.Execute(null);
                        e.Handled = true;
                        return;

                    case Key.O:
                        if (_viewModel.IsUserInRoom && _viewModel.CanAddMedia)
                        {
                            _ = PickAndAddAudioFilesAsync();
                            e.Handled = true;
                        }

                        return;

                    case Key.D1:
                    case Key.NumPad1:
                        FocusQueue();
                        e.Handled = true;
                        return;

                    case Key.D2:
                    case Key.NumPad2:
                        SelectSection(Section.Room);
                        e.Handled = true;
                        return;

                    case Key.D3:
                    case Key.NumPad3:
                        SelectSection(Section.Chat);
                        FocusChatInput();
                        e.Handled = true;
                        return;

                    case Key.D4:
                    case Key.NumPad4:
                    case Key.OemComma:
                        SelectSection(Section.Settings);
                        e.Handled = true;
                        return;

                    case Key.Up:
                        _viewModel.Player.AdjustVolume(VolumeStep);
                        e.Handled = true;
                        return;

                    case Key.Down:
                        _viewModel.Player.AdjustVolume(-VolumeStep);
                        e.Handled = true;
                        return;

                    case Key.Right when !isTextInput:
                        if (_viewModel.CanControlPlayback)
                        {
                            _viewModel.Player.NextCommand.Execute(null);
                        }

                        e.Handled = true;
                        return;

                    case Key.Left when !isTextInput:
                        if (_viewModel.CanControlPlayback)
                        {
                            _viewModel.Player.PreviousCommand.Execute(null);
                        }

                        e.Handled = true;
                        return;
                }
            }

            return;
        }

        // single-key shortcuts: never intercept while typing
        if (e.KeyModifiers != KeyModifiers.None || isTextInput)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Space when !IsSpaceConsumedByFocusedControl():
            case Key.K:
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PlayPauseCommand.Execute(null);
                }

                e.Handled = true;
                return;

            case Key.J:
            case Key.Left when !IsArrowConsumedByFocusedControl():
                if (_viewModel.CanSeek)
                {
                    _viewModel.SeekBy(-SeekStepSeconds);
                }

                e.Handled = true;
                return;

            case Key.L:
            case Key.Right when !IsArrowConsumedByFocusedControl():
                if (_viewModel.CanSeek)
                {
                    _viewModel.SeekBy(SeekStepSeconds);
                }

                e.Handled = true;
                return;

            case Key.P:
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.PreviousCommand.Execute(null);
                }

                e.Handled = true;
                return;

            case Key.N:
                if (_viewModel.CanControlPlayback)
                {
                    _viewModel.Player.NextCommand.Execute(null);
                }

                e.Handled = true;
                return;

            case Key.M:
                _viewModel.Player.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                return;

            case Key.OemQuestion:
                if (_viewModel.IsUserInRoom)
                {
                    SelectSection(Section.Chat);
                    FocusChatInput();
                    e.Handled = true;
                }

                return;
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
        var wideIndex = (int)section;

        if (WideMainContent.IsVisible)
        {
            WideTabControl.SelectedIndex = wideIndex;
        }
        else
        {
            CompactTabControl.SelectedIndex = wideIndex + 1;
        }
    }

    private void FocusQueue()
    {
        if (!WideMainContent.IsVisible)
        {
            CompactTabControl.SelectedIndex = 0;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var queueList = ActiveContentRoot
                .GetVisualDescendants()
                .OfType<ListBox>()
                .FirstOrDefault(lb => lb.Name == "QueueListBox" && lb.IsEffectivelyVisible);

            queueList?.Focus();
        }, DispatcherPriority.Input);
    }

    private void FocusChatInput()
    {
        if (_viewModel?.IsUserInRoom != true)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            var chatBox = ActiveContentRoot
                .GetVisualDescendants()
                .OfType<TextBox>()
                .FirstOrDefault(tb => tb.Name == "ChatInputBox" && tb.IsEffectivelyVisible);

            chatBox?.Focus();
        }, DispatcherPriority.Input);
    }

    private void CycleActiveTab(int delta)
    {
        var tabs = ActiveTabControl;
        var count = tabs.ItemCount;

        if (count <= 0)
        {
            return;
        }

        var next = (tabs.SelectedIndex + delta) % count;

        if (next < 0)
        {
            next += count;
        }

        tabs.SelectedIndex = next;
    }

    private bool IsTextInputFocused()
    {
        var focused = FocusManager?.GetFocusedElement();
        return focused is TextBox ||
               (focused is Visual visual && visual.FindAncestorOfType<TextBox>() is not null);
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

    private bool IsSpaceConsumedByFocusedControl()
    {
        var focused = FocusManager?.GetFocusedElement();

        return focused is Button or ComboBox or ComboBoxItem or TabItem or MenuItem;
    }

    private bool IsArrowConsumedByFocusedControl()
    {
        var focused = FocusManager?.GetFocusedElement();

        return focused is Slider or Thumb or ComboBox or ComboBoxItem or TabItem or TabStrip;
    }
}
