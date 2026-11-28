using System.Diagnostics;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>
/// An app built with PlatformTarget=x86 can't be loaded by the x64 dotnet.exe ("Could not load file or assembly").
/// The previewer must pick the x86 host on its own.
/// </summary>
public class X86PreviewIntegrationTests
{
    private readonly ITestOutputHelper _out;
    public X86PreviewIntegrationTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task X86App_IsPreviewedWithTheX86Host()
    {
        var x86Host = Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "", "dotnet", "dotnet.exe");
        if (!File.Exists(x86Host))
        {
            _out.WriteLine("SKIPPED: the x86 .NET runtime is not installed.");
            return;
        }

        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(repo.FullName, "Directory.Build.props"))) repo = repo.Parent!;
        var source = Path.Combine(repo.FullName, "samples", "SampleApp");
        var work = Path.Combine(Path.GetTempPath(), "avaloniavs-x86-test", Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, file);
                if (rel.Split(Path.DirectorySeparatorChar)[0] is "bin" or "obj" or ".vs") continue;
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, rel))!);
                File.Copy(file, Path.Combine(work, rel));
            }
            using (var build = Process.Start(new ProcessStartInfo("dotnet", $"build \"{work}\" -nologo -v q -p:PlatformTarget=x86")
                   { UseShellExecute = false, RedirectStandardOutput = true })!)
            {
                build.StandardOutput.ReadToEnd();
                build.WaitForExit();
                Assert.Equal(0, build.ExitCode);
            }

            var app = Directory.GetFiles(Path.Combine(work, "bin"), "SampleApp.dll", SearchOption.AllDirectories).Single();
            Assert.Equal(AssemblyPlatform.X86, DotNetHostLocator.ReadPlatform(app));
            var dir = Path.GetDirectoryName(app)!;
            var parameters = new PreviewerParameters
            {
                Runtime = PreviewerRuntime.NetCore,
                PreviewerPath = Directory.GetFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia"),
                        "Avalonia.Designer.HostApp.dll", SearchOption.AllDirectories)
                    .Single(p => p.Contains(Path.Combine("12.2.0", "tools", "net8.0"))),
                TargetDir = dir + Path.DirectorySeparatorChar, TargetName = "SampleApp", TargetPath = app, XamlAssemblyPath = app, WorkingDirectory = dir,
            };
            Assert.Equal(x86Host, PreviewerProcess.GetCommandLine(parameters, 1).FileName, ignoreCase: true);

            using var session = new PreviewerSession(parameters, l => _out.WriteLine("[host] " + l));
            var frame = new TaskCompletionSource<FrameMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var xaml = File.ReadAllText(Path.Combine(work, "Views", "MainWindow.axaml"));
            session.SessionStarted += started => _ = session.UpdateXamlAsync(xaml, "/Views/MainWindow.axaml");
            session.FrameReceived += f =>
            {
                _ = session.AcknowledgeFrameAsync(f);
                if (f.Width > 0) frame.TrySetResult(f);
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var run = session.RunAsync(cts.Token);
            var first = await Task.WhenAny(frame.Task, run);
            Assert.True(first == frame.Task, "previewer exited: " + (run.IsCompleted ? run.Result.Output : ""));
            Assert.Equal(480, frame.Task.Result.Width);
            cts.Cancel();
            await run;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* best effort */ }
        }
    }
}
