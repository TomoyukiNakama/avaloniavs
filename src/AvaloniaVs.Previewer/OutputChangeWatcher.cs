using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AvaloniaVs.Previewer
{
    /// <summary>
    /// Watches build outputs (the app and XAML assemblies) and raises <see cref="Changed"/> once they have been
    /// rewritten — e.g. by "dotnet build" in a terminal, which Visual Studio's build events don't report.
    /// The counterpart of AvaloniaRider's setupFileSystemWatcher (only meaningful with a shadow copy: otherwise the
    /// previewer locks the files and the external build can't replace them).
    /// </summary>
    public sealed class OutputChangeWatcher : IDisposable
    {
        private readonly object _lock = new object();
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private readonly Dictionary<string, (DateTime WriteTime, long Length)> _baseline;
        private readonly Timer _debounce;
        private readonly TimeSpan _quietPeriod;
        private bool _disposed;

        /// <param name="files">Files to watch.</param>
        /// <param name="quietPeriod">How long the files must stay unchanged before <see cref="Changed"/> fires (a build
        /// writes them several times).</param>
        public OutputChangeWatcher(IEnumerable<string> files, TimeSpan quietPeriod)
        {
            _quietPeriod = quietPeriod;
            var paths = files.Where(f => !string.IsNullOrEmpty(f)).Select(Path.GetFullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            _baseline = paths.ToDictionary(p => p, Stamp, StringComparer.OrdinalIgnoreCase);
            _debounce = new Timer(_ => OnQuiet(), null, Timeout.Infinite, Timeout.Infinite);

            foreach (var group in paths.GroupBy(p => Path.GetDirectoryName(p)!, StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(group.Key)) continue;
                var names = new HashSet<string>(group.Select(Path.GetFileName), StringComparer.OrdinalIgnoreCase);
                var watcher = new FileSystemWatcher(group.Key)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                };
                FileSystemEventHandler onChange = (_, e) => { if (names.Contains(e.Name ?? "")) Poke(); };
                watcher.Changed += onChange;
                watcher.Created += onChange;
                watcher.Deleted += onChange;
                watcher.Renamed += (_, e) => { if (names.Contains(e.Name ?? "") || names.Contains(e.OldName ?? "")) Poke(); };
                watcher.Error += (_, __) => Poke(); // buffer overflow: re-check the stamps
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
        }

        /// <summary>Raised on a thread-pool thread after a watched file's content stamp changed and settled.</summary>
        public event Action? Changed;

        private void Poke()
        {
            lock (_lock)
            {
                if (!_disposed) _debounce.Change(_quietPeriod, Timeout.InfiniteTimeSpan);
            }
        }

        private void OnQuiet()
        {
            lock (_lock)
            {
                if (_disposed) return;
                var changed = false;
                foreach (var path in _baseline.Keys.ToList())
                {
                    var stamp = Stamp(path);
                    if (stamp.Length < 0) return; // missing mid-build: wait for the next event
                    if (stamp != _baseline[path])
                    {
                        _baseline[path] = stamp;
                        changed = true;
                    }
                }
                if (!changed) return; // e.g. touched by an up-to-date build, or our own restart
            }
            Changed?.Invoke();
        }

        private static (DateTime WriteTime, long Length) Stamp(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? (info.LastWriteTimeUtc, info.Length) : (DateTime.MinValue, -1);
            }
            catch (Exception)
            {
                return (DateTime.MinValue, -1);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed) return;
                _disposed = true;
                _debounce.Dispose();
            }
            foreach (var watcher in _watchers) watcher.Dispose();
        }
    }
}
