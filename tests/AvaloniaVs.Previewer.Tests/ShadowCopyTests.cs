using Xunit;

namespace AvaloniaVs.Previewer.Tests;

public class ShadowCopyTests
{
    private static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "avs-shadow-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static PreviewerParameters Parameters(string output, string root) => new()
    {
        TargetDir = output + Path.DirectorySeparatorChar,
        TargetName = "App",
        TargetPath = Path.Combine(output, "App.dll"),
        XamlAssemblyPath = Path.Combine(output, "App.dll"),
        PreviewerPath = Path.Combine(output, "App.dll"),
        ShadowCopyRoot = root,
    };

    [Theory]
    [InlineData("App.dll", true)]
    [InlineData("App.pdb", true)]
    [InlineData("de/App.resources.dll", true)]
    [InlineData("runtimes/win-x64/native/libSkiaSharp.dll", true)]
    [InlineData("runtimes/win/lib/net8.0/System.Drawing.Common.dll", true)]
    [InlineData("runtimes/win-x64/native/libSkiaSharp.pdb", false)]
    [InlineData("runtimes/osx/native/libSkiaSharp.dylib", false)]
    [InlineData("runtimes/linux-musl-x64/native/libSkiaSharp.so", false)]
    [InlineData("runtimes/browser-wasm/native/x.a", false)]
    [InlineData("runtimes/unix/lib/net8.0/Foo.dll", false)]
    [InlineData("runtimes/something/native/x.dll", true)]
    public void IsNeeded_OnWindows(string path, bool expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(expected, ShadowCopy.IsNeeded(path.Replace('/', Path.DirectorySeparatorChar)));
    }

    [Fact]
    public void Copy_IsReused_AndOnlyChangesAreCopied()
    {
        var output = NewTempDir();
        var root = NewTempDir();
        try
        {
            File.WriteAllText(Path.Combine(output, "App.dll"), "v1");
            File.WriteAllText(Path.Combine(output, "Old.dll"), "old");
            Directory.CreateDirectory(Path.Combine(output, "runtimes", "osx", "native"));
            File.WriteAllText(Path.Combine(output, "runtimes", "osx", "native", "lib.dylib"), "mac");

            var first = ShadowCopy.Create(Parameters(output, root), out var dir1);
            Assert.Equal("v1", File.ReadAllText(first.TargetPath));
            Assert.True(File.Exists(Path.Combine(dir1, "Old.dll")));
            if (OperatingSystem.IsWindows()) Assert.False(File.Exists(Path.Combine(dir1, "runtimes", "osx", "native", "lib.dylib")));

            // While the first session runs, a second one gets its own copy.
            ShadowCopy.Create(Parameters(output, root), out var other);
            Assert.NotEqual(dir1, other);
            ShadowCopy.Release(other);

            ShadowCopy.Release(dir1);
            Assert.True(Directory.Exists(dir1)); // kept for the next start

            // Rebuilt: App.dll changed, Old.dll removed.
            File.WriteAllText(Path.Combine(output, "App.dll"), "v2-longer");
            File.Delete(Path.Combine(output, "Old.dll"));
            var second = ShadowCopy.Create(Parameters(output, root), out var dir2);
            Assert.Equal(dir1, dir2);
            Assert.Equal("v2-longer", File.ReadAllText(second.TargetPath));
            Assert.False(File.Exists(Path.Combine(dir2, "Old.dll")));

            // A file held open by a host that hasn't exited yet: that copy can't be refreshed, another one is used.
            File.WriteAllText(Path.Combine(output, "App.dll"), "v3-even-longer");
            ShadowCopy.Release(dir2);
            using (new FileStream(second.TargetPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var third = ShadowCopy.Create(Parameters(output, root), out var dir3);
                Assert.NotEqual(dir2, dir3);
                Assert.Equal("v3-even-longer", File.ReadAllText(third.TargetPath));
                ShadowCopy.TryDelete(dir3);
                Assert.False(Directory.Exists(dir3));
            }
        }
        finally
        {
            Directory.Delete(output, true);
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }
}
