using Xunit;

namespace AvaloniaVs.Previewer.Tests;

public class ThemeInjectionTests
{
    private static ThemeInjectionSettings Dark => new() { Theme = PreviewerTheme.Dark, DarkThemeStyle = "<STYLE/>" };

    [Fact]
    public void InjectsAfterRootStartTag()
    {
        const string xaml = "<?xml version=\"1.0\"?>\n<!-- <Window> -->\n<Window xmlns=\"x\" Title=\"a > b\">\n  <Grid/>\n</Window>";
        var result = ThemeInjection.InjectIfNeeded(xaml, Dark);
        Assert.Equal("<?xml version=\"1.0\"?>\n<!-- <Window> -->\n<Window xmlns=\"x\" Title=\"a > b\">\n<STYLE/>\n\n  <Grid/>\n</Window>", result);
    }

    [Fact]
    public void HandlesPrefixedRoot() =>
        Assert.Contains("<STYLE/>", ThemeInjection.InjectIfNeeded("<av:UserControl xmlns:av=\"x\"></av:UserControl>", Dark));

    [Theory]
    [InlineData("<ResourceDictionary xmlns=\"x\"></ResourceDictionary>")] // not an applicable tag
    [InlineData("<Window xmlns=\"x\" />")] // self-closing
    [InlineData("<Window")] // malformed
    [InlineData("")]
    public void LeavesOtherDocumentsAlone(string xaml) => Assert.Equal(xaml, ThemeInjection.InjectIfNeeded(xaml, Dark));

    [Fact]
    public void NoThemeMeansNoChange() =>
        Assert.Equal("<Window></Window>", ThemeInjection.InjectIfNeeded("<Window></Window>", new ThemeInjectionSettings()));
}

public class CommandLineTests
{
    [Theory]
    [InlineData("simple", "simple")]
    [InlineData(@"C:\Program Files\x.dll", "\"C:\\Program Files\\x.dll\"")]
    [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("", "\"\"")]
    public void QuotesArguments(string input, string expected) => Assert.Equal(expected, PreviewerProcess.QuoteArgument(input));

    [Fact]
    public void NetCoreCommandLineUsesDotnetExec()
    {
        if (!OperatingSystem.IsWindows()) return; // the expected command line uses Windows paths
        var p = new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore, PreviewerPath = @"C:\nuget\designer\Avalonia.Designer.HostApp.dll",
            TargetDir = @"C:\app\bin\", TargetName = "App", TargetPath = @"C:\app\bin\App.dll", DotNetHostPath = "dotnet.exe",
            PreviewHostPath = @"C:\ext\PreviewHost\AvaloniaVs.PreviewHost.dll",
        };
        var (file, args) = PreviewerProcess.GetCommandLine(p, "pipe1");
        Assert.Equal("dotnet.exe", file);
        // The app's runtimeconfig/deps.json with avaloniavs' own host; a named pipe, no TCP port.
        Assert.Equal(new[]
        {
            "exec", "--runtimeconfig", @"C:\app\bin\App.runtimeconfig.json", "--depsfile", @"C:\app\bin\App.deps.json",
            @"C:\ext\PreviewHost\AvaloniaVs.PreviewHost.dll",
            "--pipe", "pipe1", "--app", @"C:\app\bin\App.dll", "--xaml-compiler", @"C:\nuget\designer\Avalonia.Designer.HostApp.dll",
        }, args);
    }

    [Theory]
    [InlineData(".NETFramework", null, PreviewerRuntime.NetFramework)]
    [InlineData(".NETCoreApp", null, PreviewerRuntime.NetCore)]
    [InlineData(null, "net472", PreviewerRuntime.NetFramework)]
    [InlineData(null, "net8.0", PreviewerRuntime.NetCore)]
    [InlineData(null, "net10.0-windows", PreviewerRuntime.NetCore)]
    public void DetectsRuntime(string id, string tfm, PreviewerRuntime expected) =>
        Assert.Equal(expected, PreviewerParameters.DetectRuntime(id, tfm));
}
