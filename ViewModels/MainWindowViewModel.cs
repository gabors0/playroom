using System;
using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;
using playroom.Services;

namespace playroom.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    // tracks queued songs
    public ObservableCollection<QueueTrackViewModel> Queue { get; } = new()
    {
        new QueueTrackViewModel("✓", "song1.flac", "user1", "2:37"),
        new QueueTrackViewModel("⟳", "very_long_filename_until_metadata_is_implemented_and_this_should_scroll_or_trim.mp3", "user2", "5:18"),
    };

    // holds messages shown in chat
    public ObservableCollection<ChatMessageViewModel> ChatMessages { get; } = new();

    // stores and applies the selected theme
    private ThemePreference _themePreference;

    public ThemePreference ThemePreference
    {
        get => _themePreference;
        set
        {
            if (SetProperty(ref _themePreference, value))
            {
                SaveSettings(_settings with { Theme = value });
                ApplyTheme(value);
            }
        }
    }
    
    // provides each theme choice to the combo box
    public ThemePreference[] ThemePreferences { get; } =
        Enum.GetValues<ThemePreference>();

    // controls the room join screen
    private bool _isUserInRoom = false;

    public bool IsUserInRoom
    {
        get => _isUserInRoom;
        set => SetProperty(ref _isUserInRoom, value);
    }
    
    // holds the message currently being typed
    private string _chatDraft = string.Empty;
    public string ChatDraft
    {
        get => _chatDraft;
        set => SetProperty(ref _chatDraft, value);
    }

    // stores the local display name
    private string _userName;
    public string UserName
    {
        get => _userName;
        set
        {
            var trimmedName = (value ?? string.Empty).Trim();

            if (SetProperty(ref _userName, trimmedName))
            {
                SaveSettings(_settings with { UserName = trimmedName });
            }
        }
    }

    // holds an unsaved username typed in settings
    private string _userNameDraft = string.Empty;

    public string UserNameDraft
    {
        get => _userNameDraft;
        set => SetProperty(ref _userNameDraft, value);
    }

    // commands used by the window
    // public ICommand ExitCommand { get; }
    // unused ^^^

    public ICommand SendChatMessageCommand { get; }

    public ICommand SaveUserNameCommand { get; }

    public MainWindowViewModel()
        : this(static () => { })
    {
    }

    // loads saved settings when the window starts
    public MainWindowViewModel(Action exitApp)
    {
        _settingsService = new JsonSettingsService();
        _settings = _settingsService.Load();
        _userName = string.IsNullOrWhiteSpace(_settings.UserName) ? "Guest" : _settings.UserName;
        _settings = _settings with { UserName = _userName };
        _themePreference = _settings.Theme;
        ApplyTheme(_themePreference);

        // ExitCommand = new RelayCommand(exitApp);
        SendChatMessageCommand = new RelayCommand(SendChatMessage);
        SaveUserNameCommand = new RelayCommand(SaveUserName);
    }

    private readonly JsonSettingsService _settingsService;
    private AppSettings _settings = new();

    // saves all local settings in one file
    private void SaveSettings(AppSettings settings)
    {
        _settings = settings;
        _settingsService.Save(settings);
    }

    // switches avalonia between system, light, and dark themes
    private static void ApplyTheme(ThemePreference preference)
    {
        if (Application.Current is null)
        {
            return;
        }

        Application.Current.RequestedThemeVariant = preference switch
        {
            ThemePreference.Light => ThemeVariant.Light,
            ThemePreference.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    // saves the username currently typed in settings
    private void SaveUserName()
    {
        var userName = UserNameDraft.Trim();

        if (userName.Length == 0)
        {
            return;
        }

        UserName = userName;
        UserNameDraft = string.Empty;
    }

    // adds the current draft to chat
    private void SendChatMessage()
    {
        var message = ChatDraft.Trim();

        if (message.Length == 0)
        {
            return;
        }

        ChatMessages.Add(new ChatMessageViewModel(UserName, message, DateTime.Now.ToShortTimeString()));
        ChatDraft = string.Empty;
    }
}

public sealed class QueueTrackViewModel : ViewModelBase
{
    // stores display data for one queued song
    public QueueTrackViewModel(string statusSymbol, string title, string addedBy, string durationText)
    {
        StatusSymbol = statusSymbol;
        Title = title;
        AddedBy = addedBy;
        DurationText = durationText;
    }

    public string StatusSymbol { get; }

    public string Title { get; }

    public string AddedBy { get; }

    public string DurationText { get; }
}

public sealed class ChatMessageViewModel : ViewModelBase
{
    // stores display data for one chat message
    public ChatMessageViewModel(string senderName, string body, string sentAtText)
    {
        SenderName = senderName;
        Body = body;
        SentAtText = sentAtText;
    }

    public string SenderName { get; }

    public string Body { get; }

    public string SentAtText { get; }
}
