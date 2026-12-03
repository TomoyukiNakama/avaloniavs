using System;
using Avalonia;
using XamlPaneCrossTemplate;

namespace XamlPaneCrossTemplate.Desktop;

internal static class Program
{
    // Avalonia configuration: don't remove, the visual designer (previewer) uses it too.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    [STAThread]
    public static void Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
}
