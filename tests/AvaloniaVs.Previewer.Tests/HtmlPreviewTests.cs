using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>The HTML previewer method: the real host serves the preview as a web page and announces its URL.</summary>
public class HtmlPreviewTests
{
    private readonly ITestOutputHelper _out;
    public HtmlPreviewTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task HtmlMethod_ServesThePreview()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "Directory.Build.props"))) repo = repo.Parent!;
        var props = await MsBuildPropertyReader.ReadAsync(Path.Combine(repo.FullName, "samples", "SampleApp", "SampleApp.csproj"),
            new[] { "AvaloniaPreviewerNetCoreToolPath", "TargetDir", "TargetName", "TargetPath" });
        var parameters = new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore, PreviewerPath = Path.GetFullPath(props["AvaloniaPreviewerNetCoreToolPath"]),
            TargetDir = props["TargetDir"], TargetName = props["TargetName"], TargetPath = props["TargetPath"],
            XamlAssemblyPath = props["TargetPath"], WorkingDirectory = props["TargetDir"],
            Method = PreviewerMethod.Html,
        };
        Assert.Contains("html", PreviewerProcess.GetCommandLine(parameters, 1).Arguments);

        using var session = new PreviewerSession(parameters, l => _out.WriteLine("[host] " + l));
        var html = new TaskCompletionSource<HtmlTransportStartedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<UpdateXamlResultMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var xaml = File.ReadAllText(Path.Combine(repo.FullName, "samples", "SampleApp", "Views", "MainWindow.axaml"));
        session.HtmlTransportStarted += m => html.TrySetResult(m);
        session.SessionStarted += s => _ = session.UpdateXamlAsync(xaml, "/Views/MainWindow.axaml");
        session.XamlResultReceived += r => result.TrySetResult(r);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = session.RunAsync(cts.Token);

        var started = await html.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _out.WriteLine("HTML preview at " + started.Uri);
        Assert.StartsWith("http://127.0.0.1:", started.Uri);
        Assert.Null((await result.Task.WaitAsync(TimeSpan.FromSeconds(30))).Error);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var page = await http.GetStringAsync(started.Uri);
        _out.WriteLine(page.Length + " chars: " + page[..Math.Min(200, page.Length)]);
        Assert.Contains("<html", page, StringComparison.OrdinalIgnoreCase);

        cts.Cancel();
        await run;
    }
}
