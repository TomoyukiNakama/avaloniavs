using System.Collections.Concurrent;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>
/// Avalonia 11 applications, on .NET (net8.0) and .NET Framework (net48): samples/SampleApp11 previewed through the
/// Avalonia 11 hosts (PreviewHost\a11-netcore, PreviewHost\a11-netfx). Build samples/SampleApp11 first.
/// </summary>
[Collection("designer host")]
public class Avalonia11PreviewTests
{
    private const string AvaloniaVersion = "11.3.23";
    private readonly ITestOutputHelper _out;
    public Avalonia11PreviewTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    private static PreviewerParameters? Parameters(string tfm)
    {
        var dir = Path.Combine(RepoRoot, "samples", "SampleApp11", "bin", "Debug", tfm);
        var netfx = tfm.StartsWith("net4", StringComparison.Ordinal);
        var app = Path.Combine(dir, netfx ? "SampleApp11.exe" : "SampleApp11.dll");
        var tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia", AvaloniaVersion, "tools");
        var compiler = netfx
            ? Path.Combine(tools, "net461", "designer", "Avalonia.Designer.HostApp.exe")
            : Path.Combine(tools, "netstandard2.0", "designer", "Avalonia.Designer.HostApp.dll");
        if (!File.Exists(app) || !File.Exists(compiler)) return null;
        return new PreviewerParameters
        {
            Runtime = netfx ? PreviewerRuntime.NetFramework : PreviewerRuntime.NetCore,
            PreviewerPath = compiler,
            TargetDir = dir + Path.DirectorySeparatorChar,
            TargetName = "SampleApp11",
            TargetPath = app,
            XamlAssemblyPath = app,
            WorkingDirectory = dir,
        };
    }

    [Theory]
    [InlineData("net8.0", "a11-netcore")]
    [InlineData("net48", "a11-netfx")]
    public async Task Avalonia11_Renders_ReportsErrors_HitTests_AndClicks(string tfm, string hostFolder)
    {
        if (!OperatingSystem.IsWindows() && tfm == "net48") return;
        var parameters = Parameters(tfm);
        if (parameters == null)
        {
            _out.WriteLine($"SKIPPED: build samples/SampleApp11 ({tfm}) first.");
            return;
        }
        Assert.Empty(parameters.Validate());
        var (hostPath, _, error) = parameters.ResolvePreviewHost();
        Assert.Null(error);
        Assert.Equal(hostFolder, Path.GetFileName(Path.GetDirectoryName(hostPath)));

        var xaml = File.ReadAllText(Path.Combine(RepoRoot, "samples", "SampleApp11", "Views", "MainWindow.axaml"));
        using var session = new PreviewerSession(parameters, line => _out.WriteLine("[host] " + line));
        var frames = new BlockingCollection<FrameMessage>();
        var results = new BlockingCollection<UpdateXamlResultMessage>();
        session.SessionStarted += started =>
        {
            _ = session.SendDpiAsync(96);
            _ = session.UpdateXamlAsync(xaml, "/Views/MainWindow.axaml");
        };
        session.FrameReceived += f => frames.Add(f);
        session.XamlResultReceived += r => results.Add(r);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var run = session.RunAsync(cts.Token);

        // Renders at the design size.
        FrameMessage frame;
        do
        {
            Assert.True(frames.TryTake(out frame!, TimeSpan.FromSeconds(120)), "no frame: " + (run.IsCompleted ? run.Result.Output : "timeout"));
        } while (frame.Width == 0);
        Assert.Equal(480, frame.Width);
        Assert.Equal(320, frame.Height);
        Assert.True(results.TryTake(out var ok, TimeSpan.FromSeconds(30)));
        Assert.Null(ok!.Error);

        // Ctrl+Click: source positions (Avalonia 11.1 and later).
        var hit = await session.HitTestAsync(40, 35);
        _out.WriteLine($"hit: {hit.Hit?.TypeName} {hit.Hit?.Line}:{hit.Hit?.Column} [{hit.Hit?.X},{hit.Hit?.Y},{hit.Hit?.Width}x{hit.Hit?.Height}] {hit.Error}");
        Assert.True(hit.Hit != null, hit.Error);
        Assert.Equal("TextBlock", hit.Hit!.TypeName);
        Assert.Equal(9, hit.Hit.Line);

        // Pointer input reaches the application: clicking the CheckBox changes the picture.
        await Task.Delay(500);
        while (frames.TryTake(out var f)) frame = f;
        var checkBox = (await session.HitTestAsync(40, 125)).Hit;
        Assert.Equal("CheckBox", checkBox?.TypeName);
        await session.SendAsync(new PointerMovedEventMessage { X = 40, Y = 125 });
        await session.SendAsync(new PointerPressedEventMessage { X = 40, Y = 125, Button = MouseButton.Left });
        await session.SendAsync(new PointerReleasedEventMessage { X = 40, Y = 125, Button = MouseButton.Left });
        await session.SendAsync(new PointerMovedEventMessage { X = 470, Y = 310 });
        var changed = false;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!changed && DateTime.UtcNow < deadline)
            if (frames.TryTake(out var f, TimeSpan.FromSeconds(1))) changed = !f.Data.AsSpan().SequenceEqual(frame.Data);
        Assert.True(changed, "the click did not change the preview");

        // Errors carry their position.
        await session.UpdateXamlAsync(xaml.Replace("<CheckBox", "<NoSuchControl"), "/Views/MainWindow.axaml");
        UpdateXamlResultMessage bad = null!;
        while (results.TryTake(out var r, TimeSpan.FromSeconds(30)))
            if (r.Error != null) { bad = r; break; }
        Assert.NotNull(bad);
        _out.WriteLine(bad.Exception!.ToString());
        Assert.Equal(11, bad.Exception.GetLocation()?.Line);

        cts.Cancel();
        var exit = await run;
        Assert.True(exit.Connected);
    }

    [Fact]
    public void HostSelection_ByAvaloniaVersionAndRuntime()
    {
        var p12 = new PreviewerParameters { TargetDir = Path.Combine(RepoRoot, "samples", "SampleApp", "bin", "Debug", "net8.0") };
        if (p12.ReadAvaloniaVersion() is Version v12)
        {
            Assert.Equal(12, v12.Major);
            Assert.Equal(p12.PreviewHostPath, p12.ResolvePreviewHost().Path);
            p12.Runtime = PreviewerRuntime.NetFramework;
            Assert.NotNull(p12.ResolvePreviewHost().Error); // Avalonia 12 has no .NET Framework build
        }
    }
}
