using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Browser;
using XamlPaneCrossTemplate;

[assembly: SupportedOSPlatform("browser")]

internal sealed partial class Program
{
    // "out" is the id of the element in wwwroot/index.html the app is rendered into.
    private static Task Main(string[] args) => BuildAvaloniaApp().WithInterFont().StartBrowserAppAsync("out");

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>();
}
