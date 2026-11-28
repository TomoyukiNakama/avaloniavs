using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaVs.Previewer.Protocol;

namespace AvaloniaVs.Previewer
{
    public sealed class PreviewerExitInfo
    {
        public int? ExitCode { get; set; }
        public bool Connected { get; set; }
        public bool Cancelled { get; set; }
        public string Output { get; set; } = "";

        /// <summary>A security policy or antivirus blocked the host; <see cref="Output"/> starts with this advice.</summary>
        public string? PolicyAdvice { get; set; }

        public bool BlockedByPolicy => PolicyAdvice != null;
    }

    /// <summary>
    /// One designer host process plus its tcp-bson connection. Combines AvaloniaRider's AvaloniaPreviewerSession
    /// (socket + message dispatch) and the process half of AvaloniaPreviewerSessionController.
    /// Events are raised on a background thread; the consumer must marshal to its UI thread and must call
    /// <see cref="AcknowledgeFrameAsync"/> after showing each frame, otherwise the host stops sending new frames.
    /// </summary>
    public sealed class PreviewerSession : IDisposable
    {
        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(60);

        private readonly PreviewerParameters _parameters;
        private readonly Action<string>? _log;
        private readonly OutputCollector _output = new OutputCollector();
        private readonly CancellationTokenSource _disposeCts = new CancellationTokenSource();

        private MessageStream? _stream;
        private Process? _process;
        private TcpClient? _client;
        private TcpListener? _listener;
        private ElementInspector? _inspector;

        public PreviewerSession(PreviewerParameters parameters, Action<string>? log = null)
        {
            _parameters = parameters;
            _log = log;
        }

        public event Action<StartDesignerSessionMessage>? SessionStarted;
        public event Action<FrameMessage>? FrameReceived;
        public event Action<UpdateXamlResultMessage>? XamlResultReceived;
        public event Action<RequestViewportResizeMessage>? ViewportResizeRequested;

        /// <summary>HTML method only: the host serves the preview at this URL.</summary>
        public event Action<HtmlTransportStartedMessage>? HtmlTransportStarted;

        /// <summary>
        /// The designer host can now map elements to source positions (see <see cref="HitTestAsync"/>). Documents sent
        /// before this don't carry positions: re-send the XAML.
        /// </summary>
        public event Action? InspectorReady;

        public PreviewerParameters Parameters => _parameters;
        public bool IsConnected => _stream != null;
        public int? ProcessId => _process?.Id;

        /// <summary>Raised (on a background thread) with the host's process id right after it was started.</summary>
        public event Action<int>? ProcessStarted;

        /// <summary>Starts the host and processes messages until the host exits or <paramref name="ct"/> is cancelled.</summary>
        public async Task<PreviewerExitInfo> RunAsync(CancellationToken ct)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
            var token = linked.Token;
            var result = new PreviewerExitInfo();

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _log?.Invoke($"Listening for the designer host on 127.0.0.1:{port}");

            using var registration = token.Register(Shutdown);
            try
            {
                try
                {
                    _process = PreviewerProcess.Start(_parameters, port, line =>
                    {
                        _output.Append(line);
                        _log?.Invoke(line);
                    }, CreateInspectorEnvironment());
                }
                catch (Exception ex) when (PolicyBlockDiagnostics.IsPolicyBlock(ex))
                {
                    // e.g. AppLocker refusing dotnet.exe: report it like a host failure, with advice.
                    _output.Append($"The designer host could not be started: {ex.Message}");
                    _log?.Invoke($"The designer host could not be started: {ex.Message}");
                    return Finish(result, token);
                }
                ProcessStarted?.Invoke(_process.Id);
                var exitTask = WaitForExitAsync(_process);
                var acceptTask = _listener.AcceptTcpClientAsync();

                var connectTimeout = ConnectTimeout + TimeSpan.FromSeconds(Math.Max(0, _parameters.WaitForDebuggerSeconds));
                var first = await Task.WhenAny(acceptTask, exitTask, Task.Delay(connectTimeout, token)).ConfigureAwait(false);
                if (first != acceptTask || acceptTask.Status != TaskStatus.RanToCompletion)
                {
                    if (!token.IsCancellationRequested && first != exitTask)
                        _output.Append($"The designer host did not connect within {connectTimeout.TotalSeconds:0} s.");
                    return Finish(result, token);
                }

                _listener.Stop();
                _client = acceptTask.Result;
                _client.NoDelay = true;
                _stream = new MessageStream(_client.GetStream());
                result.Connected = true;
                _log?.Invoke("Designer host connected.");

                try
                {
                    await ReadLoopAsync(_stream, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is OperationCanceledException)
                {
                    if (!token.IsCancellationRequested) _log?.Invoke($"Designer connection closed: {ex.Message}");
                }

                // The socket is gone; give the process a moment to exit on its own so we can report its exit code.
                await Task.WhenAny(exitTask, Task.Delay(2000)).ConfigureAwait(false);
                return Finish(result, token);
            }
            finally
            {
                Shutdown();
            }
        }

        private PreviewerExitInfo Finish(PreviewerExitInfo result, CancellationToken token)
        {
            result.Cancelled = token.IsCancellationRequested;
            try
            {
                if (_process != null && _process.HasExited)
                {
                    _process.WaitForExit(); // flush redirected output
                    result.ExitCode = _process.ExitCode;
                }
            }
            catch (InvalidOperationException)
            {
            }
            result.Output = _output.Content();
            if (!result.Cancelled && PolicyBlockDiagnostics.IsPolicyBlock(result.Output))
            {
                result.PolicyAdvice = PolicyBlockDiagnostics.Explain(_parameters, result.Output);
                result.Output = result.PolicyAdvice + "\n\n" + result.Output;
            }
            return result;
        }

        private async Task ReadLoopAsync(MessageStream stream, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var (typeId, message) = await stream.ReadAsync(ct).ConfigureAwait(false);
                if (typeId == Guid.Empty) return; // end of stream

                switch (message)
                {
                    case FrameMessage frame:
                        FrameReceived?.Invoke(frame);
                        break;
                    case StartDesignerSessionMessage started:
                        await SendAsync(new ClientSupportedPixelFormatsMessage
                        {
                            Formats = new[] { PixelFormat.Bgra8888, PixelFormat.Rgba8888 },
                        }).ConfigureAwait(false);
                        SessionStarted?.Invoke(started);
                        break;
                    case UpdateXamlResultMessage xamlResult:
                        await OnUpdateFinishedAsync(xamlResult.Error == null && xamlResult.Exception == null).ConfigureAwait(false);
                        XamlResultReceived?.Invoke(xamlResult);
                        break;
                    case RequestViewportResizeMessage resize:
                        ViewportResizeRequested?.Invoke(resize);
                        break;
                    case HtmlTransportStartedMessage html:
                        HtmlTransportStarted?.Invoke(html);
                        break;
                    case null:
                        _log?.Invoke($"Ignored designer message {typeId}");
                        break;
                }
            }
        }

        public async Task SendAsync(OutgoingMessage message)
        {
            var stream = _stream;
            if (stream == null) return;
            try
            {
                await stream.WriteAsync(message, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is ObjectDisposedException || ex is OperationCanceledException)
            {
                _log?.Invoke($"Failed to send {message.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Finds the document element at (x, y), in logical coordinates of the previewed content.</summary>
        public Task<ElementHitResult> HitTestAsync(double x, double y)
        {
            var inspector = _inspector;
            if (inspector == null)
            {
                var reason = _parameters.Runtime == PreviewerRuntime.NetFramework
                    ? "Going to elements is not supported for .NET Framework projects."
                    : "The element inspector is not available.";
                return Task.FromResult(new ElementHitResult { Error = reason });
            }
            return inspector.HitTestAsync(x, y, TimeSpan.FromSeconds(5));
        }

        /// <summary>Must match AvaloniaVs.DesignerHook.Wire.WaitForDebuggerVariable.</summary>
        internal const string WaitForDebuggerVariable = "AVALONIAVS_WAIT_FOR_DEBUGGER";
        internal const string WaitForDebuggerAssemblyVariable = "AVALONIAVS_WAIT_FOR_DEBUGGER_ASSEMBLY";

        private System.Collections.Generic.Dictionary<string, string>? CreateInspectorEnvironment()
        {
            var hook = _parameters.DesignerHookPath;
            if (_parameters.Runtime != PreviewerRuntime.NetCore || string.IsNullOrEmpty(hook) || !File.Exists(hook))
                return null;
            _inspector = new ElementInspector(_log);
            _inspector.Ready += () => InspectorReady?.Invoke();
            var existing = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            var environment = new System.Collections.Generic.Dictionary<string, string>
            {
                ["DOTNET_STARTUP_HOOKS"] = string.IsNullOrEmpty(existing) ? hook! : existing + Path.PathSeparator + hook,
                [ElementInspector.PipeVariable] = _inspector.PipeName,
            };
            if (_parameters.WaitForDebuggerSeconds > 0)
            {
                environment[WaitForDebuggerVariable] = _parameters.WaitForDebuggerSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                environment[WaitForDebuggerAssemblyVariable] = Path.GetFileNameWithoutExtension(_parameters.TargetPath);
            }
            return environment;
        }

        // Every XAML update makes the host create a new window, whose frame numbers start again at 1. An
        // acknowledgement for a frame of the old window that reaches the new one makes it believe that a frame is
        // still unacknowledged, and it never renders: the preview freezes. So while an update is under way (sent,
        // result not received yet) acknowledgements are held back: dropped when the update succeeded (the old window
        // is gone), sent when it failed (the old window stays).
        private readonly object _ackLock = new object();
        private int _pendingUpdates;
        private DateTime _lastUpdateSent;
        private FrameMessage? _heldAck;

        public Task UpdateXamlAsync(string xaml, string xamlFileProjectPath)
        {
            lock (_ackLock)
            {
                _pendingUpdates++;
                _lastUpdateSent = DateTime.UtcNow;
            }
            return SendAsync(new UpdateXamlMessage
            {
                Xaml = xaml,
                AssemblyPath = _parameters.XamlAssemblyPath,
                XamlFileProjectPath = xamlFileProjectPath,
            });
        }

        /// <summary>The result of an update arrived: decide what happens to a held acknowledgement.</summary>
        private async Task OnUpdateFinishedAsync(bool succeeded)
        {
            FrameMessage? held;
            lock (_ackLock)
            {
                if (_pendingUpdates > 0) _pendingUpdates--;
                held = _heldAck;
                if (succeeded || _pendingUpdates == 0) _heldAck = null;
                if (succeeded || _pendingUpdates > 0) held = null;
            }
            if (held != null) await SendAsync(new FrameReceivedMessage { SequenceId = held.SequenceId }).ConfigureAwait(false);
        }

        public Task SendDpiAsync(double dpi) => SendAsync(new ClientRenderInfoMessage { DpiX = dpi, DpiY = dpi });

        /// <summary>
        /// Tells the host that a frame was shown, so that it renders the next one. False when the acknowledgement
        /// was held back because an XAML update is under way (see <see cref="UpdateXamlAsync"/>).
        /// </summary>
        public async Task<bool> AcknowledgeFrameAsync(FrameMessage frame)
        {
            lock (_ackLock)
            {
                // (An update whose result never came must not freeze the preview for good.)
                if (_pendingUpdates > 0 && DateTime.UtcNow - _lastUpdateSent > TimeSpan.FromSeconds(5)) _pendingUpdates = 0;
                if (_pendingUpdates > 0)
                {
                    _heldAck = frame;
                    return false;
                }
            }
            await SendAsync(new FrameReceivedMessage { SequenceId = frame.SequenceId }).ConfigureAwait(false);
            return true;
        }

        private void Shutdown()
        {
            try { _listener?.Stop(); } catch { /* ignore */ }
            try { _client?.Close(); } catch { /* ignore */ }
            try { _inspector?.Dispose(); } catch { /* ignore */ }
            _stream = null;
            var process = _process;
            if (process != null) PreviewerProcess.KillTree(process);
        }

        public void Dispose()
        {
            _disposeCts.Cancel();
            Shutdown();
            _process?.Dispose();
        }

        private static Task WaitForExitAsync(Process process)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            process.Exited += (_, __) => tcs.TrySetResult(true);
            if (process.HasExited) tcs.TrySetResult(true);
            return tcs.Task;
        }

        private sealed class OutputCollector
        {
            private const int MaxChars = 32 * 1024;
            private readonly StringBuilder _buffer = new StringBuilder();

            public void Append(string line)
            {
                lock (_buffer)
                {
                    _buffer.AppendLine(line);
                    if (_buffer.Length > MaxChars) _buffer.Remove(0, _buffer.Length - MaxChars);
                }
            }

            public string Content()
            {
                lock (_buffer) return _buffer.ToString();
            }
        }
    }
}
