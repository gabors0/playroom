using System;
using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace playroom.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    public ObservableCollection<QueueTrackViewModel> Queue { get; } = new()
    {
        new QueueTrackViewModel("✓", "song1.flac", "user1", "2:37"),
        new QueueTrackViewModel("⟳", "very_long_filename_until_metadata_is_implemented_and_this_should_scroll_or_trim.mp3", "user2", "5:18"),
    };

    public ObservableCollection<ChatMessageViewModel> ChatMessages { get; } = new();

    private string _chatDraft = string.Empty;

    private bool _isUserInRoom = false;

    public bool IsUserInRoom
    {
        get => _isUserInRoom;
        set => SetProperty(ref _isUserInRoom, value);
    }
    
    public string ChatDraft
    {
        get => _chatDraft;
        set => SetProperty(ref _chatDraft, value);
    }

    public ICommand ExitCommand { get; }

    public ICommand SendChatMessageCommand { get; }

    public MainWindowViewModel()
        : this(static () => { })
    {
    }

    public MainWindowViewModel(Action exitApp)
    {
        ExitCommand = new RelayCommand(exitApp);
        SendChatMessageCommand = new RelayCommand(SendChatMessage);
    }

    private void SendChatMessage()
    {
        var message = ChatDraft.Trim();

        if (message.Length == 0)
        {
            return;
        }

        ChatMessages.Add(new ChatMessageViewModel("you", message, DateTime.Now.ToShortTimeString()));
        ChatDraft = string.Empty;
    }
}

public sealed class QueueTrackViewModel : ViewModelBase
{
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
