using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace AvaloniaVs.Previewer
{
    /// <summary>Builds the preview host command line and launches it.</summary>
    public static class PreviewerProcess
    {
        /// <summary>
        /// .NET: <c>dotnet exec --runtimeconfig app.runtimeconfig.json --depsfile app.deps.json AvaloniaVs.PreviewHost.dll ...</c>,
        /// so the host runs on the app's runtime with the app's Avalonia. .NET Framework: the host exe itself. Either way it
        /// connects back to the named pipe <paramref name="pipeName"/>. See <see cref="PreviewerParameters.ResolvePreviewHost"/>.
        /// </summary>
        public static (string FileName, IReadOnlyList<string> Arguments) GetCommandLine(PreviewerParameters p, string pipeName)
        {
            var (hostPath, isExecutable, error) = p.ResolvePreviewHost();
            if (hostPath == null) throw new InvalidOperationException(error);
            var hostArgs = new List<string>
            {
                "--pipe", pipeName,
                "--app", Path.GetFullPath(p.TargetPath),
                "--xaml-compiler", Path.GetFullPath(p.PreviewerPath),
            };
            if (p.WaitForDebuggerSeconds > 0)
                hostArgs.AddRange(new[] { "--wait-for-debugger", p.WaitForDebuggerSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            if (isExecutable) return (Path.GetFullPath(hostPath), hostArgs);

            var args = new List<string>
            {
                "exec",
                "--runtimeconfig", Path.GetFullPath(p.RuntimeConfigPath),
                "--depsfile", Path.GetFullPath(p.DepsFilePath),
                Path.GetFullPath(hostPath),
            };
            args.AddRange(hostArgs);
            // A host of the app's architecture: an x86-only app can't be loaded by the x64 dotnet.exe.
            var host = p.DotNetHostPath ?? DotNetHostLocator.ForAssembly(p.TargetPath).HostPath ?? FindDotNetHost();
            return (host, args);
        }

        public static Process Start(PreviewerParameters p, string pipeName, Action<string>? output)
        {
            var (fileName, args) = GetCommandLine(p, pipeName);
            var psi = new ProcessStartInfo(fileName, string.Join(" ", args.Select(QuoteArgument)))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = string.IsNullOrEmpty(p.WorkingDirectory) ? p.TargetDir : p.WorkingDirectory,
            };
            // Don't let the IDE's own environment leak a different runtime into the previewer.
            psi.EnvironmentVariables.Remove("MSBuildExtensionsPath");
            psi.EnvironmentVariables.Remove("MSBUILD_EXE_PATH");
            psi.EnvironmentVariables.Remove("MSBuildSDKsPath");

            output?.Invoke($"> \"{fileName}\" {psi.Arguments}");
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) output?.Invoke(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) output?.Invoke(e.Data); };
            process.Start();
            ChildProcessTracker.Track(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }

        public static string FindDotNetHost()
        {
            var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrEmpty(root))
            {
                var candidate = Path.Combine(root, "dotnet.exe");
                if (File.Exists(candidate)) return candidate;
            }

            var programFiles = Environment.GetEnvironmentVariable("ProgramW6432")
                               ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var defaultPath = Path.Combine(programFiles, "dotnet", "dotnet.exe");
            if (File.Exists(defaultPath)) return defaultPath;

            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim(), "dotnet.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException)
                {
                    // Malformed PATH entry.
                }
            }
            return "dotnet";
        }

        /// <summary>Quotes a single argument following the MSVCRT/CommandLineToArgvW rules.</summary>
        internal static string QuoteArgument(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
                return arg;

            var sb = new StringBuilder("\"");
            var backslashes = 0;
            foreach (var c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }
                if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                }
                else
                {
                    sb.Append('\\', backslashes);
                }
                backslashes = 0;
                sb.Append(c);
            }
            sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        public static void KillTree(Process process)
        {
            try
            {
                if (process.HasExited) return;
                // Process.Kill(entireProcessTree) doesn't exist on .NET Framework; use taskkill /T.
                using var killer = Process.Start(new ProcessStartInfo("taskkill", $"/PID {process.Id} /T /F")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                killer?.WaitForExit(5000);
                if (!process.HasExited) process.Kill();
                // As in AvaloniaRider: wait so that the output assemblies are unlocked before a build starts.
                process.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Access denied / exiting.
            }
        }
    }

    /// <summary>
    /// Puts launched previewers into a Windows Job object with KILL_ON_JOB_CLOSE, so they die together with the IDE
    /// even if it crashes — otherwise orphaned previewers keep the user's output assemblies locked.
    /// </summary>
    internal static class ChildProcessTracker
    {
        private static readonly IntPtr Job = CreateJob();

        public static void Track(Process process)
        {
            if (Job == IntPtr.Zero) return;
            try
            {
                AssignProcessToJobObject(Job, process.Handle);
            }
            catch
            {
                // Best effort only.
            }
        }

        private static IntPtr CreateJob()
        {
            if (Environment.OSVersion.Platform != PlatformID.Win32NT) return IntPtr.Zero;
            try
            {
                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return IntPtr.Zero;
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = { LimitFlags = 0x2000 /* JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE */ },
                };
                var length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                var ptr = Marshal.AllocHGlobal(length);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)length);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                return job;
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }
    }
}
