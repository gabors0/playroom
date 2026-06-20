using System;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;

namespace playroom.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    public ICommand ExitCommand { get; }

    public MainWindowViewModel()
        : this(static () => { })
    {
    }

    public MainWindowViewModel(Action exitApp)
    {
        ExitCommand = new RelayCommand(exitApp);
    }
}
