using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using XamlPaneCrossTemplate.ViewModels;
using XamlPaneCrossTemplate.Views;

namespace XamlPaneCrossTemplate;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        var viewModel = new MainViewModel();
        // Desktop: a window. Browser and mobile: a single view.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new MainWindow { DataContext = viewModel };
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
            singleView.MainView = new MainView { DataContext = viewModel };
        base.OnFrameworkInitializationCompleted();
    }
}
