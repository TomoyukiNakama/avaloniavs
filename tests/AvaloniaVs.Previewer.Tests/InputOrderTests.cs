using System.Collections.Concurrent;
using System.Text;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>
/// Input that arrives in a burst while the host is busy rendering (as from Visual Studio, which sends a click on its
/// selection frame as press + release at once) must still click. In Visual Studio such clicks were lost every time
/// until the host handled its messages strictly in order (HostServer.Drain: Avalonia.Headless' input methods run the
/// dispatcher's pending jobs). Note: this test did not reproduce that failure outside Visual Studio (it passes without
/// the fix too); it guards the burst case in general.
/// </summary>
[Collection("designer host")]
public class InputOrderTests
{
    private readonly ITestOutputHelper _out;
    public InputOrderTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task PressAndReleaseInABurst_WhileRendering_StillClick()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent!;
        var bin = Path.Combine(dir.FullName, "samples", "SampleApp", "bin", "Debug", "net8.0");
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia", "12.2.0", "tools", "net8.0", "designer", "Avalonia.Designer.HostApp.dll");
        if (!File.Exists(Path.Combine(bin, "SampleApp.dll")) || !File.Exists(compiler)) { _out.WriteLine("SKIPPED: build samples/SampleApp first."); return; }
        var p = new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore, PreviewerPath = compiler,
            TargetDir = bin + Path.DirectorySeparatorChar, TargetName = "SampleApp", TargetPath = Path.Combine(bin, "SampleApp.dll"),
            XamlAssemblyPath = Path.Combine(bin, "SampleApp.dll"), WorkingDirectory = bin,
        };
        // A CheckBox, an endless animation (the host renders all the time) and a lot to render.
        var busy = new StringBuilder();
        for (var i = 0; i < 1500; i++) busy.Append("<TextBlock Text=\"busy\" />");
        var xaml = "<UserControl xmlns=\"https://github.com/avaloniaui\" Width=\"800\" Height=\"600\">"
                   + "<StackPanel><CheckBox Content=\"Check me\" /><ProgressBar IsIndeterminate=\"True\" />"
                   + "<WrapPanel>" + busy + "</WrapPanel></StackPanel></UserControl>";

        using var session = new PreviewerSession(p, l => _out.WriteLine("[host] " + l));
        var frames = new BlockingCollection<FrameMessage>();
        session.SessionStarted += s => { _ = session.SendDpiAsync(96); _ = session.UpdateXamlAsync(xaml, "/Busy.axaml"); };
        session.FrameReceived += f => frames.Add(f);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);
        FrameMessage frame;
        do Assert.True(frames.TryTake(out frame!, TimeSpan.FromSeconds(60)), "no frame"); while (frame.Width == 0);

        var checkBox = (await session.HitTestAsync(10, 10)).Hit;
        Assert.Equal("CheckBox", checkBox?.TypeName);
        await session.SendAsync(new PointerMovedEventMessage { X = 700, Y = 590 }); // last seen elsewhere

        // Six clicks, each sent as press + release without waiting, each one must change the CheckBox's pixels
        // (checked / unchecked). The pointer goes away in between so that only the check mark differs.
        await Task.Delay(500);
        var lost = 0;
        for (var i = 0; i < 6; i++)
        {
            var before = Crop(LatestFrame(frames, frame), 0, 0, 30, 30);
            _ = session.SendAsync(new PointerPressedEventMessage { X = 10, Y = 10, Button = MouseButton.Left });
            _ = session.SendAsync(new PointerReleasedEventMessage { X = 10, Y = 10, Button = MouseButton.Left });
            await session.SendAsync(new PointerMovedEventMessage { X = 700, Y = 590 });
            var changed = false;
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!changed && DateTime.UtcNow < deadline)
            {
                if (frames.TryTake(out var f, TimeSpan.FromMilliseconds(200)))
                {
                    frame = f;
                    changed = !before.AsSpan().SequenceEqual(Crop(f, 0, 0, 30, 30));
                }
            }
            if (!changed) lost++;
            await Task.Delay(300); // let the hover/pressed animations settle before the next "before"
            frame = LatestFrame(frames, frame);
        }
        cts.Cancel();
        await run;
        Assert.Equal(0, lost);
    }

    private static FrameMessage LatestFrame(BlockingCollection<FrameMessage> frames, FrameMessage last)
    {
        while (frames.TryTake(out var f)) last = f;
        return last;
    }

    private static byte[] Crop(FrameMessage f, int x, int y, int w, int h)
    {
        var result = new byte[w * h * 4];
        for (var row = 0; row < h; row++)
            Array.Copy(f.Data, (y + row) * f.Stride + x * 4, result, row * w * 4, w * 4);
        return result;
    }
}
