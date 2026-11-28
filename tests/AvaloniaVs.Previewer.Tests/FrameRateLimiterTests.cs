using System.Diagnostics;
using System.Text.Json;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

public class FrameRateLimiterTests
{
    private readonly ITestOutputHelper _out;
    public FrameRateLimiterTests(ITestOutputHelper output) => _out = output;

    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Unlimited_NeverDelays()
    {
        var limiter = new FrameRateLimiter();
        limiter.MarkPresented(T0);
        Assert.Equal(TimeSpan.Zero, limiter.GetDelay(T0));
    }

    [Fact]
    public void Limited_SpacesFramesByTheInterval()
    {
        var limiter = new FrameRateLimiter { FramesPerSecond = 10 };
        Assert.Equal(TimeSpan.Zero, limiter.GetDelay(T0)); // first frame shows immediately
        limiter.MarkPresented(T0);
        Assert.Equal(TimeSpan.FromMilliseconds(70), limiter.GetDelay(T0.AddMilliseconds(30)));
        Assert.Equal(TimeSpan.Zero, limiter.GetDelay(T0.AddMilliseconds(150)));
        limiter.Reset();
        Assert.Equal(TimeSpan.Zero, limiter.GetDelay(T0.AddMilliseconds(1)));
    }

    /// <summary>
    /// The premise of the FPS limit: the host only renders after an acknowledgement, so holding acks back throttles it.
    /// Uses an endlessly animating ProgressBar and counts frames received in a fixed window.
    /// </summary>
    [Fact]
    public async Task HoldingAcknowledgements_ThrottlesTheRealHost()
    {
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "Directory.Build.props"))) repo = repo.Parent!;
        var project = Path.Combine(repo.FullName, "samples", "SampleApp", "SampleApp.csproj");
        var props = await MsBuildPropertyReader.ReadAsync(project, new[] { "AvaloniaPreviewerNetCoreToolPath", "TargetDir", "TargetName", "TargetPath" });
        if (!File.Exists(props["TargetPath"])) { _out.WriteLine("SKIPPED: build samples/SampleApp first"); return; }
        var parameters = new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore, PreviewerPath = Path.GetFullPath(props["AvaloniaPreviewerNetCoreToolPath"]),
            TargetDir = props["TargetDir"], TargetName = props["TargetName"], TargetPath = props["TargetPath"],
            XamlAssemblyPath = props["TargetPath"], WorkingDirectory = props["TargetDir"],
        };
        const string animated = """
            <UserControl xmlns="https://github.com/avaloniaui" Width="200" Height="40">
              <ProgressBar IsIndeterminate="True" />
            </UserControl>
            """;

        async Task<int> CountFrames(int fps)
        {
            var limiter = new FrameRateLimiter { FramesPerSecond = fps };
            var count = 0;
            var counting = false;
            using var session = new PreviewerSession(parameters);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.SessionStarted += s => { _ = session.UpdateXamlAsync(animated, "/Animated.axaml"); started.TrySetResult(); };
            session.FrameReceived += f => _ = Task.Run(async () =>
            {
                var delay = limiter.GetDelay(DateTime.UtcNow);
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
                limiter.MarkPresented(DateTime.UtcNow);
                if (Volatile.Read(ref counting)) Interlocked.Increment(ref count);
                await session.AcknowledgeFrameAsync(f);
            });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var run = session.RunAsync(cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(1500); // let the first layout settle
            Volatile.Write(ref counting, true);
            await Task.Delay(3000);
            Volatile.Write(ref counting, false);
            cts.Cancel();
            await run;
            return count;
        }

        var unlimited = await CountFrames(0);
        var limited = await CountFrames(5);
        _out.WriteLine($"frames in 3 s: unlimited={unlimited}, limited to 5 fps={limited}");
        Assert.InRange(limited, 1, 17);          // ~15 expected
        Assert.True(unlimited > limited * 2, $"unlimited={unlimited}, limited={limited}");
    }
}
