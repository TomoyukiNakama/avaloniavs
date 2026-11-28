using Xunit;

namespace AvaloniaVs.Previewer.Tests;

public class OutputChangeWatcherTests : IDisposable
{
    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "avaloniavs-watch", Guid.NewGuid().ToString("N"));

    public OutputChangeWatcherTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string File(string name, string content = "v1")
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    private static int CountEvents(OutputChangeWatcher watcher, Action act, TimeSpan wait)
    {
        var count = 0;
        watcher.Changed += () => Interlocked.Increment(ref count);
        act();
        Thread.Sleep(wait);
        return count;
    }

    [Fact]
    public void RewritingAWatchedFile_RaisesOnce_AfterItSettles()
    {
        var app = File("App.dll");
        using var watcher = new OutputChangeWatcher(new[] { app }, Quiet);
        var count = CountEvents(watcher, () =>
        {
            // A build writes the file several times in a row.
            for (var i = 0; i < 5; i++)
            {
                System.IO.File.WriteAllText(app, "v2-" + new string('x', i));
                Thread.Sleep(50);
            }
        }, TimeSpan.FromSeconds(2));
        Assert.Equal(1, count);
    }

    [Fact]
    public void OtherFilesInTheSameFolder_AreIgnored()
    {
        var app = File("App.dll");
        File("Other.dll");
        using var watcher = new OutputChangeWatcher(new[] { app }, Quiet);
        var count = CountEvents(watcher, () => System.IO.File.WriteAllText(Path.Combine(_dir, "Other.dll"), "changed"), TimeSpan.FromSeconds(1.5));
        Assert.Equal(0, count);
    }

    [Fact]
    public void ReplacedViaDeleteAndCreate_Raises()
    {
        var app = File("App.dll");
        using var watcher = new OutputChangeWatcher(new[] { app }, Quiet);
        var count = CountEvents(watcher, () =>
        {
            System.IO.File.Delete(app);
            Thread.Sleep(100);
            System.IO.File.WriteAllText(app, "rebuilt with a different size");
        }, TimeSpan.FromSeconds(2));
        Assert.Equal(1, count);
    }

    [Fact]
    public void TouchWithoutChange_DoesNotRaise()
    {
        var app = File("App.dll");
        var stamp = System.IO.File.GetLastWriteTimeUtc(app);
        using var watcher = new OutputChangeWatcher(new[] { app }, Quiet);
        var count = CountEvents(watcher, () => System.IO.File.SetLastWriteTimeUtc(app, stamp), TimeSpan.FromSeconds(1.5));
        Assert.Equal(0, count);
    }

    [Fact]
    public void Dispose_StopsEvents()
    {
        var app = File("App.dll");
        var watcher = new OutputChangeWatcher(new[] { app }, Quiet);
        var count = 0;
        watcher.Changed += () => Interlocked.Increment(ref count);
        watcher.Dispose();
        System.IO.File.WriteAllText(app, "changed after dispose");
        Thread.Sleep(1000);
        Assert.Equal(0, count);
    }
}
