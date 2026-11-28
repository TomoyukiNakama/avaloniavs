using System.ComponentModel;
using AvaloniaVs.Previewer.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace AvaloniaVs.Previewer.Tests;

/// <summary>Settings and diagnostics for machines with AppLocker / WDAC / antivirus policies (docs/ENTERPRISE.md).</summary>
[Collection("designer host")] // launches the real host: never in parallel with the other host tests
public class LockedDownMachineTests
{
    private readonly ITestOutputHelper _out;
    public LockedDownMachineTests(ITestOutputHelper output) => _out = output;

    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
        }
    }

    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "avaloniavs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ShadowCopyRoot_DefaultsToTemp_AndExpandsVariables()
    {
        if (!OperatingSystem.IsWindows()) return; // %LOCALAPPDATA% and '\' paths
        Assert.Equal(ShadowCopy.DefaultRoot, ShadowCopy.ResolveRoot(null));
        Assert.Equal(ShadowCopy.DefaultRoot, ShadowCopy.ResolveRoot("  "));
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "avs-shadow");
        Assert.Equal(expected, ShadowCopy.ResolveRoot("%LOCALAPPDATA%\\avs-shadow"));
        Assert.Equal(expected, ShadowCopy.ResolveRoot("\"%LOCALAPPDATA%\\avs-shadow\""));
        Assert.Throws<ArgumentException>(() => ShadowCopy.ResolveRoot("relative\\folder"));
    }

    [Fact]
    public void ShadowCopy_UsesConfiguredRoot()
    {
        var output = NewTempDir();
        var root = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(output, "App.dll"), "x");
            var p = new PreviewerParameters
            {
                TargetDir = output + Path.DirectorySeparatorChar,
                TargetPath = Path.Combine(output, "App.dll"),
                XamlAssemblyPath = Path.Combine(output, "App.dll"),
                PreviewerPath = Path.Combine(output, "App.dll"),
                ShadowCopyRoot = root,
            };
            var copy = ShadowCopy.Create(p, out var shadowDir);
            Assert.StartsWith(root + Path.DirectorySeparatorChar, shadowDir, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(copy.TargetPath));
            Assert.StartsWith(shadowDir, copy.TargetPath, StringComparison.OrdinalIgnoreCase);
            ShadowCopy.TryDelete(shadowDir);
            Assert.False(Directory.Exists(shadowDir));
        }
        finally
        {
            Directory.Delete(output, true);
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(1260)] // ERROR_ACCESS_DISABLED_BY_POLICY (AppLocker / SRP)
    [InlineData(4551)] // ERROR_SYSTEM_INTEGRITY_POLICY_VIOLATION (WDAC)
    [InlineData(225)]  // ERROR_VIRUS_INFECTED
    public void ProcessStartFailures_FromPolicies_AreRecognised(int code) =>
        Assert.True(PolicyBlockDiagnostics.IsPolicyBlock(new Win32Exception(code)));

    [Fact]
    public void OtherFailures_AreNotPolicyBlocks()
    {
        Assert.False(PolicyBlockDiagnostics.IsPolicyBlock(new Win32Exception(2))); // file not found
        Assert.False(PolicyBlockDiagnostics.IsPolicyBlock("System.IO.FileNotFoundException: Could not load file or assembly 'Foo'."));
        Assert.False(PolicyBlockDiagnostics.IsPolicyBlock((string)null!));
    }

    [Fact]
    public void Explain_PointsAtTheHook_WhenTheHookWasBlocked()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows policies (AppLocker, WDAC) and a Windows path
        var p = new PreviewerParameters { DesignerHookPath = @"C:\ext\AvaloniaVs.DesignerHook.dll" };
        const string output = "Unhandled exception. System.IO.FileLoadException: Could not load file or assembly " +
                              "'AvaloniaVs.DesignerHook'. An Application Control policy has blocked this file. (0x800711C7)";
        Assert.True(PolicyBlockDiagnostics.IsPolicyBlock(output));
        var advice = PolicyBlockDiagnostics.Explain(p, output);
        Assert.Contains("Ctrl+Click helper", advice);
        Assert.Contains("Shadow copy folder", advice);

        var other = PolicyBlockDiagnostics.Explain(p, "This program is blocked by group policy. (0x800704EC)");
        Assert.DoesNotContain("Ctrl+Click helper", other);
    }

    /// <summary>
    /// A host that prints what .NET prints when WDAC refuses the startup hook: the session must flag the exit and put
    /// the advice in front of the output. (A real policy can't be set up without admin rights; a stand-in .cmd host
    /// exercises the same code path.)
    /// </summary>
    [Fact]
    public async Task Session_ReportsBlockedHost_WithAdvice()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = NewTempDir();
        try
        {
            var fakeHost = Path.Combine(dir, "fake-dotnet.cmd");
            File.WriteAllText(fakeHost,
                "@echo Unhandled exception. System.IO.FileLoadException: Could not load file or assembly 'AvaloniaVs.DesignerHook'. An Application Control policy has blocked this file. (0x800711C7)\r\n@exit /b 1\r\n");
            var hook = Path.Combine(dir, ElementInspector.HookFileName);
            File.WriteAllText(hook, "");
            var p = new PreviewerParameters
            {
                Runtime = PreviewerRuntime.NetCore,
                DotNetHostPath = fakeHost,
                PreviewerPath = Path.Combine(dir, "Avalonia.Designer.HostApp.dll"),
                TargetDir = dir + Path.DirectorySeparatorChar,
                TargetName = "App",
                TargetPath = Path.Combine(dir, "App.dll"),
                XamlAssemblyPath = Path.Combine(dir, "App.dll"),
                WorkingDirectory = dir,
                DesignerHookPath = hook,
            };
            using var session = new PreviewerSession(p, line => _out.WriteLine("[host] " + line));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var exit = await session.RunAsync(cts.Token);
            _out.WriteLine(exit.Output);
            Assert.False(exit.Connected);
            Assert.True(exit.BlockedByPolicy);
            Assert.StartsWith(exit.PolicyAdvice!, exit.Output);
            Assert.Contains("Ctrl+Click helper", exit.PolicyAdvice);
            Assert.Contains("0x800711C7", exit.Output);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    /// <summary>The real host, run from a shadow copy in a custom folder, with the startup hook turned off.</summary>
    [Fact]

    public async Task RealHost_RendersFromCustomShadowFolder_WithoutHook()
    {
        var sampleDir = Path.Combine(RepoRoot, "samples", "SampleApp", "bin", "Debug", "net8.0");
        var app = Path.Combine(sampleDir, "SampleApp.dll");
        var hostApp = Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia", "12.2.0"))
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", "avalonia", "12.2.0", "tools", "net8.0", "designer", "Avalonia.Designer.HostApp.dll")
            : null;
        if (!File.Exists(app) || hostApp == null || !File.Exists(hostApp))
        {
            _out.WriteLine("SKIPPED: build samples/SampleApp (Avalonia 12.2.0) first.");
            return;
        }
        var root = NewTempDir();
        try
        {
            var p = new PreviewerParameters
            {
                Runtime = PreviewerRuntime.NetCore,
                PreviewerPath = hostApp,
                TargetDir = sampleDir + Path.DirectorySeparatorChar,
                TargetName = "SampleApp",
                TargetPath = app,
                XamlAssemblyPath = app,
                WorkingDirectory = sampleDir,
                DesignerHookPath = null, // "Ctrl+Click helper" off
                ShadowCopyRoot = root,
            };
            var copy = ShadowCopy.Create(p, out var shadowDir);
            Assert.StartsWith(root, shadowDir, StringComparison.OrdinalIgnoreCase);

            var xaml = File.ReadAllText(Path.Combine(RepoRoot, "samples", "SampleApp", "Views", "MainWindow.axaml"));
            using var session = new PreviewerSession(copy, line => _out.WriteLine("[host] " + line));
            var frame = new TaskCompletionSource<FrameMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var inspector = false;
            session.InspectorReady += () => inspector = true;
            session.SessionStarted += started =>
            {
                _ = session.SendDpiAsync(96);
                _ = session.UpdateXamlAsync(xaml, "/Views/MainWindow.axaml");
            };
            session.FrameReceived += f =>
            {
                if (f.Width > 0) frame.TrySetResult(f);
                _ = session.AcknowledgeFrameAsync(f);
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var run = session.RunAsync(cts.Token);
            var first = await Task.WhenAny(frame.Task, run);
            Assert.Same(frame.Task, first);
            Assert.True((await frame.Task).Width > 0);
            Assert.False(inspector);
            cts.Cancel();
            await run;
            ShadowCopy.TryDelete(shadowDir);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
