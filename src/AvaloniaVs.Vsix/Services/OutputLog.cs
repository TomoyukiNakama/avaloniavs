using System;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace AvaloniaVs.Services
{
    /// <summary>"Avalonia Previewer" pane in the Output window (the counterpart of AvaloniaRider's previewer console).</summary>
    internal static class OutputLog
    {
        private static readonly Guid PaneGuid = new Guid("c1d6a8f4-2b3e-4f5a-8c7d-9e0f1a2b3c4d");
        private static IVsOutputWindowPane? _pane;
        private static readonly object FileLock = new object();

        /// <summary>Everything written to the pane is also appended here, for diagnosing the extension itself.</summary>
        public static readonly string FilePath =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "avaloniavs", "previewer.log");

        public static void Write(string message) => Write(LogVerbosity.Information, message);

        /// <summary>The file always gets the line; the Output pane only from the configured minimum verbosity up.</summary>
        public static void Write(LogVerbosity level, string message)
        {
            var line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}";
            AppendToFile(line);
            if (level < AvaloniaVsPackage.Options.LogVerbosity) return;
            var pane = _pane;
            if (pane != null)
            {
                pane.OutputStringThreadSafe(line);
                return;
            }

            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                GetPane()?.OutputStringThreadSafe(line);
            }).FileAndForget("avaloniavs/outputlog");
        }

        private static void AppendToFile(string line)
        {
            try
            {
                lock (FileLock)
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
                    var info = new System.IO.FileInfo(FilePath);
                    if (info.Exists && info.Length > 4 * 1024 * 1024) info.Delete(); // keep it bounded
                    System.IO.File.AppendAllText(FilePath, line);
                }
            }
            catch (Exception)
            {
                // Logging must never break the previewer.
            }
        }

        public static void Show()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            GetPane()?.Activate();
            if (Package.GetGlobalService(typeof(SVsUIShell)) is IVsUIShell shell)
            {
                var outputWindow = new Guid(ToolWindowGuids80.Outputwindow);
                if (shell.FindToolWindow((uint)__VSFINDTOOLWIN.FTW_fForceCreate, ref outputWindow, out var frame) == 0)
                    frame?.Show();
            }
        }

        private static IVsOutputWindowPane? GetPane()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_pane != null) return _pane;
            if (!(Package.GetGlobalService(typeof(SVsOutputWindow)) is IVsOutputWindow window)) return null;
            var guid = PaneGuid;
            if (window.GetPane(ref guid, out var pane) != 0 || pane == null)
            {
                window.CreatePane(ref guid, "Avalonia Previewer", 1, 1);
                window.GetPane(ref guid, out pane);
            }
            _pane = pane;
            return pane;
        }
    }
}
