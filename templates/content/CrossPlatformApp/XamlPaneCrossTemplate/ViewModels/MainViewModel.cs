using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace XamlPaneCrossTemplate.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    public string Greeting { get; } = "Hello, world!";

    [ObservableProperty]
    private int _count;

    [RelayCommand]
    private void Increment() => Count++;
}
