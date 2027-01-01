using System;
using System.Linq;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using playroom.Models;

namespace playroom.ViewModels;

/// <summary>The local member's name color, picked next to the username in Settings.</summary>
public partial class MainWindowViewModel
{
    private ICommand? _selectNameColorCommand;
    private NameColorOption[]? _nameColorOptions;

    public NameColorOption[] NameColorOptions => _nameColorOptions ??= NameColors.All
        .Select(color => new NameColorOption(color) { IsSelected = color == NameColor })
        .ToArray();

    public ICommand SelectNameColorCommand => _selectNameColorCommand ??=
        new RelayCommand<NameColorOption>(option => NameColor = option?.Color ?? NameColor);

    public NameColor NameColor
    {
        get => _settings.NameColor;
        set
        {
            if (value == _settings.NameColor || !Enum.IsDefined(value)) return;
            SaveSettings(_settings with { NameColor = value });
            foreach (var option in NameColorOptions) option.IsSelected = option.Color == value;
            if (_session is not null)
            {
                _session.Request(new(RoomAction.SetColor, Color: value));
            }
            else if (CurrentRoom?.LocalMember is { } localMember)
            {
                localMember.Color = value;
            }

            OnPropertyChanged(nameof(NameColor));
            OnPropertyChanged(nameof(ShownNameColor));
        }
    }

    // in a room this is what others see, including an automatic pick
    public NameColor ShownNameColor => CurrentRoom?.LocalMember?.Color ?? NameColor;
}

/// <summary>One circle in the name color picker.</summary>
public sealed class NameColorOption(NameColor color) : ViewModelBase
{
    private bool _isSelected;

    public NameColor Color { get; } = color;

    public bool IsAuto => Color == NameColor.Auto;

    public string Label => IsAuto ? "Automatic: a color nobody else in the room has" : Color.ToString();

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}
