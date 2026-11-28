using System.Diagnostics;
using System.Text.Json;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

public class XamlSourceMapTests
{
    private const string Xaml = "<Window>\n  <StackPanel>\n    <Button />\n  </StackPanel>\n</Window>";

    [Fact]
    public void Identity_MapsElementNamePositionToTagStart()
    {
        var map = XamlSourceMap.Identity(Xaml);
        // XML line info points at the element name: line 3, column 6 ("Button").
        Assert.Equal(Xaml.IndexOf("<Button", StringComparison.Ordinal), map.ToOriginalOffset(3, 6));
        Assert.Equal(Xaml.IndexOf("<Button", StringComparison.Ordinal), map.ToOriginalOffset(3, 5));
        Assert.Equal(0, map.ToOriginalOffset(1, 2));
        Assert.Null(map.ToOriginalOffset(99, 1));
    }

    [Fact]
    public void ThemeInjection_ShiftsPositionsBack()
    {
        var sent = ThemeInjection.InjectIfNeeded(Xaml, new ThemeInjectionSettings { Theme = PreviewerTheme.Dark }, out var map);
        Assert.NotEqual(Xaml, sent);
        Assert.Equal(sent, map.SentText);
        var sentLines = sent.Split('\n');
        var buttonLine = Array.FindIndex(sentLines, l => l.Contains("<Button")) + 1;
        Assert.True(buttonLine > 3);
        Assert.Equal(Xaml.IndexOf("<Button", StringComparison.Ordinal), map.ToOriginalOffset(buttonLine, 6));
        // Inside the injected style: no mapping.
        var styleLine = Array.FindIndex(sentLines, l => l.Contains("<Style")) + 1;
        Assert.Null(map.ToOriginalOffset(styleLine, 6));
    }
}

/// <summary>
/// End-to-end: the real designer host with the AvaloniaVs.DesignerHook startup hook (samples/SampleApp and the hook
/// must be built).
/// </summary>
[Collection("designer host")] // these launch the real host and measure time: never in parallel
public class ElementInspectorIntegrationTests
{
    private readonly ITestOutputHelper _out;
    public ElementInspectorIntegrationTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    [Fact]
    public async Task CtrlClick_FindsElementSourcePositions()
    {
        var sample = Path.Combine(RepoRoot, "samples", "SampleApp", "SampleApp.csproj");
        var hook = Path.Combine(RepoRoot, "src", "AvaloniaVs.DesignerHook", "bin", "Debug", "netstandard2.1", ElementInspector.HookFileName);
        var parameters = GetParameters(sample);
        if (!File.Exists(parameters.TargetPath) || !File.Exists(hook))
        {
            _out.WriteLine("SKIPPED: build samples/SampleApp and src/AvaloniaVs.DesignerHook first.");
            return;
        }
        parameters.DesignerHookPath = hook;

        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "samples", "SampleApp", "Views", "MainWindow.axaml"));
        // Dark theme injection shifts the lines the designer sees: the map must undo that.
        var sent = ThemeInjection.InjectIfNeeded(xaml, new ThemeInjectionSettings { Theme = PreviewerTheme.Dark }, out var map);

        using var session = new PreviewerSession(parameters, line => _out.WriteLine("[host] " + line));
        var results = new System.Collections.Concurrent.BlockingCollection<UpdateXamlResultMessage>();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.SessionStarted += started =>
        {
            _ = session.SendDpiAsync(96);
            _ = session.UpdateXamlAsync(sent, "/Views/MainWindow.axaml");
        };
        session.FrameReceived += f => _ = session.AcknowledgeFrameAsync(f);
        session.XamlResultReceived += r => results.Add(r);
        session.InspectorReady += () =>
        {
            _ = session.UpdateXamlAsync(sent, "/Views/MainWindow.axaml");
            ready.TrySetResult(true);
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var run = session.RunAsync(cts.Token);
        var first = await Task.WhenAny(ready.Task, run, Task.Delay(TimeSpan.FromSeconds(60)));
        Assert.True(first == ready.Task, "inspector never became ready: " + (run.IsCompleted ? run.Result.Output : "timeout"));

        // Wait for a successful load done after the hook was installed.
        UpdateXamlResultMessage ok = null;
        while (results.TryTake(out var r, TimeSpan.FromSeconds(30))) { ok = r; if (results.Count == 0) break; }
        Assert.NotNull(ok);
        Assert.Null(ok.Error);
        await Task.Delay(500); // layout

        async Task<string> ElementAt(double x, double y)
        {
            var result = await session.HitTestAsync(x, y);
            Assert.True(result.Hit != null, $"({x}, {y}): {result.Error}");
            var hit = result.Hit;
            var offset = map.ToOriginalOffset(hit.Line, hit.Column);
            Assert.NotNull(offset);
            var tag = xaml.Substring(offset.Value, Math.Min(12, xaml.Length - offset.Value));
            _out.WriteLine($"({x}, {y}) → {hit.TypeName} at {hit.Line}:{hit.Column} [{hit.X}, {hit.Y}, {hit.Width}x{hit.Height}] \"{tag}\"");
            return tag;
        }

        Assert.StartsWith("<Window", await ElementAt(5, 5));          // window margin
        Assert.StartsWith("<TextBlock", await ElementAt(40, 35));    // first line of the StackPanel
        Assert.StartsWith("<Button", await ElementAt(40, 82));       // inside the button template → the Button
        Assert.StartsWith("<StackPanel", await ElementAt(400, 250)); // empty part of the panel

        cts.Cancel();
        await run;
    }

    private static PreviewerParameters GetParameters(string project)
    {
        var psi = new ProcessStartInfo("dotnet",
            $"msbuild \"{project}\" -getProperty:AvaloniaPreviewerNetCoreToolPath -getProperty:TargetPath -getProperty:TargetDir -getProperty:TargetName")
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        };
        using var process = Process.Start(psi)!;
        var json = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        var props = JsonDocument.Parse(json).RootElement.GetProperty("Properties");
        string Get(string n) => props.GetProperty(n).GetString()!;
        return new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore,
            PreviewerPath = Path.GetFullPath(Get("AvaloniaPreviewerNetCoreToolPath")),
            TargetDir = Get("TargetDir"),
            TargetName = Get("TargetName"),
            TargetPath = Get("TargetPath"),
            XamlAssemblyPath = Get("TargetPath"),
            WorkingDirectory = Get("TargetDir"),
        };
    }
}

public class XamlPreprocessorTests
{
    private const string Xaml =
        "<Window xmlns=\"https://github.com/avaloniaui\"\n" +
        "        xmlns:d=\"http://schemas.microsoft.com/expression/blend/2008\"\n" +
        "        d:DesignWidth=\"480\" d:DesignHeight=\"320\">\n" +
        "  <Button />\n" +
        "</Window>";

    [Fact]
    public void DesignSize_ReplacesExistingDesignSize_WithoutMovingLines()
    {
        var map = XamlPreprocessor.Prepare(Xaml, new ThemeInjectionSettings(), new DesignSize(390, 844));
        Assert.DoesNotContain("DesignWidth", map.SentText);
        Assert.Contains("Design.Width=\"390\" Design.Height=\"844\">", map.SentText);
        Assert.Equal(Xaml.Split('\n').Length, map.SentText.Split('\n').Length);
        Assert.Equal(Xaml.IndexOf("<Button", StringComparison.Ordinal), map.ToOriginalOffset(4, 4));
    }

    [Fact]
    public void DesignSize_AndTheme_BothMapBack()
    {
        var map = XamlPreprocessor.Prepare(Xaml, new ThemeInjectionSettings { Theme = PreviewerTheme.Dark }, new DesignSize(390, 844));
        var lines = map.SentText.Split('\n');
        var buttonLine = Array.FindIndex(lines, l => l.Contains("<Button")) + 1;
        Assert.Equal(Xaml.IndexOf("<Button", StringComparison.Ordinal), map.ToOriginalOffset(buttonLine, lines[buttonLine - 1].IndexOf("Button", StringComparison.Ordinal) + 1));
    }

    [Fact]
    public void DesignSize_UsesTheAvaloniaPrefix()
    {
        const string prefixed = "<av:UserControl xmlns:av=\"https://github.com/avaloniaui\"/>";
        var map = XamlPreprocessor.Prepare(prefixed, new ThemeInjectionSettings(), new DesignSize(100, 200));
        Assert.Equal("<av:UserControl xmlns:av=\"https://github.com/avaloniaui\" av:Design.Width=\"100\" av:Design.Height=\"200\"/>", map.SentText);
    }
}
