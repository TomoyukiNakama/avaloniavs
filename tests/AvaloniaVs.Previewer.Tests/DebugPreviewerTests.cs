using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>
/// "Debug previewer": with WaitForDebuggerSeconds the startup hook holds the host before any app code runs, giving the
/// IDE time to attach its debugger. Without a debugger it must carry on once the time is up.
/// </summary>
[Collection("designer host")] // these launch the real host and measure time: never in parallel
public class DebugPreviewerTests
{
    private readonly ITestOutputHelper _out;
    public DebugPreviewerTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent!;
            return dir.FullName;
        }
    }

    private async Task<(TimeSpan StartToSession, int? Pid)> Measure(int waitSeconds)
    {
        var props = await MsBuildPropertyReader.ReadAsync(Path.Combine(RepoRoot, "samples", "SampleApp", "SampleApp.csproj"),
            new[] { "AvaloniaPreviewerNetCoreToolPath", "TargetDir", "TargetName", "TargetPath" });
        var parameters = new PreviewerParameters
        {
            Runtime = PreviewerRuntime.NetCore, PreviewerPath = Path.GetFullPath(props["AvaloniaPreviewerNetCoreToolPath"]),
            TargetDir = props["TargetDir"], TargetName = props["TargetName"], TargetPath = props["TargetPath"],
            XamlAssemblyPath = props["TargetPath"], WorkingDirectory = props["TargetDir"],
            DesignerHookPath = Path.Combine(RepoRoot, "src", "AvaloniaVs.DesignerHook", "bin", "Debug", "netstandard2.1", ElementInspector.HookFileName),
            WaitForDebuggerSeconds = waitSeconds,
        };
        Assert.True(File.Exists(parameters.DesignerHookPath), "build src/AvaloniaVs.DesignerHook first");

        using var session = new PreviewerSession(parameters);
        var stopwatch = new Stopwatch();
        int? pid = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ProcessStarted += id => { pid = id; stopwatch.Start(); };
        session.SessionStarted += s => { stopwatch.Stop(); started.TrySetResult(); };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var run = session.RunAsync(cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(80));
        cts.Cancel();
        await run;
        return (stopwatch.Elapsed, pid);
    }

    [Fact]
    public async Task Host_WaitsForADebugger_ThenCarriesOn()
    {
        var normal = await Measure(0);
        var waiting = await Measure(4);
        _out.WriteLine($"process start -> session: normal {normal.StartToSession}, waiting for debugger {waiting.StartToSession}");
        Assert.NotNull(waiting.Pid);
        Assert.True(waiting.StartToSession >= TimeSpan.FromSeconds(4), waiting.StartToSession.ToString());
        Assert.True(waiting.StartToSession - normal.StartToSession >= TimeSpan.FromSeconds(3));
    }
}
