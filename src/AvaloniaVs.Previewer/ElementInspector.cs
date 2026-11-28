using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AvaloniaVs.Previewer
{
    /// <summary>An element found under the mouse: its start tag position in the XAML that was sent, and its bounds.</summary>
    public sealed class ElementHit
    {
        public int Line { get; set; }
        public int Column { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public string TypeName { get; set; } = "";
    }

    public sealed class ElementHitResult
    {
        public ElementHit? Hit { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// IDE side of the AvaloniaVs.DesignerHook startup hook: a named pipe server the hook connects to from inside the
    /// designer host. Line protocol (UTF-8, '\n'):
    /// host → IDE: <c>READY</c>, <c>UNSUPPORTED reason</c>, <c>HIT id line col x y w h type</c>, <c>MISS id reason</c>;
    /// IDE → host: <c>HIT id x y</c> (logical coordinates of the previewed top level).
    /// </summary>
    public sealed class ElementInspector : IDisposable
    {
        public const string PipeVariable = "AVALONIAVS_INSPECTOR_PIPE";
        public const string HookFileName = "AvaloniaVs.DesignerHook.dll";

        private readonly NamedPipeServerStream _pipe;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<int, TaskCompletionSource<ElementHitResult>> _pending =
            new ConcurrentDictionary<int, TaskCompletionSource<ElementHitResult>>();
        private readonly Action<string>? _log;
        private readonly object _writeLock = new object();
        private StreamWriter? _writer;
        private int _nextId;
        private volatile string? _unsupported;

        public ElementInspector(Action<string>? log = null)
        {
            _log = log;
            PipeName = "avaloniavs-" + Guid.NewGuid().ToString("N");
            _pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _ = RunAsync();
        }

        public string PipeName { get; }

        /// <summary>True once the hook wrapped the XAML loader; documents sent after this carry source positions.</summary>
        public bool IsReady { get; private set; }

        /// <summary>Raised (on a background thread) when the hook is ready. Re-send the XAML then.</summary>
        public event Action? Ready;

        private async Task RunAsync()
        {
            try
            {
                await _pipe.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var utf8 = new UTF8Encoding(false);
                lock (_writeLock) _writer = new StreamWriter(_pipe, utf8) { AutoFlush = true, NewLine = "\n" };
                using var reader = new StreamReader(_pipe, utf8);
                while (!_cts.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null) break;
                    Handle(line);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is OperationCanceledException)
            {
            }
            finally
            {
                foreach (var pending in _pending.Values)
                    pending.TrySetResult(new ElementHitResult { Error = "The previewer was closed." });
            }
        }

        private void Handle(string line)
        {
            var space = line.IndexOf(' ');
            var command = space < 0 ? line : line.Substring(0, space);
            var rest = space < 0 ? "" : line.Substring(space + 1);
            switch (command)
            {
                case "READY":
                    IsReady = true;
                    _log?.Invoke("Element inspector ready (Ctrl+Click in the preview to go to an element).");
                    Ready?.Invoke();
                    break;
                case "UNSUPPORTED":
                    _unsupported = rest;
                    _log?.Invoke("Element inspector unavailable: " + rest);
                    break;
                case "HIT":
                case "MISS":
                    var parts = rest.Split(new[] { ' ' }, command == "HIT" ? 8 : 2);
                    if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) return;
                    if (!_pending.TryRemove(id, out var tcs)) return;
                    if (command == "MISS" || parts.Length < 8)
                    {
                        tcs.TrySetResult(new ElementHitResult { Error = parts.Length > 1 ? parts[1] : "No element found." });
                        return;
                    }
                    tcs.TrySetResult(new ElementHitResult
                    {
                        Hit = new ElementHit
                        {
                            Line = int.Parse(parts[1], CultureInfo.InvariantCulture),
                            Column = int.Parse(parts[2], CultureInfo.InvariantCulture),
                            X = ParseDouble(parts[3]),
                            Y = ParseDouble(parts[4]),
                            Width = ParseDouble(parts[5]),
                            Height = ParseDouble(parts[6]),
                            TypeName = parts[7],
                        },
                    });
                    break;
            }
        }

        private static double ParseDouble(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

        /// <summary>Asks the designer host which element of the document is at (x, y).</summary>
        public async Task<ElementHitResult> HitTestAsync(double x, double y, TimeSpan timeout)
        {
            if (_unsupported != null) return new ElementHitResult { Error = _unsupported };
            StreamWriter? writer;
            lock (_writeLock) writer = _writer;
            if (writer == null || !IsReady)
                return new ElementHitResult { Error = "The element inspector is not connected to the previewer (yet)." };

            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<ElementHitResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                var line = string.Format(CultureInfo.InvariantCulture, "HIT {0} {1:R} {2:R}", id, x, y);
                await Task.Run(() =>
                {
                    lock (_writeLock) writer.WriteLine(line);
                }).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                _pending.TryRemove(id, out _);
                return new ElementHitResult { Error = "The previewer connection was lost." };
            }

            var finished = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            if (finished == tcs.Task) return tcs.Task.Result;
            _pending.TryRemove(id, out _);
            return new ElementHitResult { Error = "The previewer did not answer." };
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _pipe.Dispose(); } catch { /* ignore */ }
        }
    }
}
