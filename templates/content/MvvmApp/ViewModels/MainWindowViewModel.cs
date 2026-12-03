using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace XamlPaneMvvmTemplate.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    public string Greeting { get; } = "Hello, world!";

    [ObservableProperty]
    private int _count;

    [RelayCommand]
    private void Increment() => Count++;
}
