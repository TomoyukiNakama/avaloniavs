using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AvaloniaVs.Previewer
{
    public enum PreviewerRuntime
    {
        /// <summary>A .NET (Core) application: previewed by the own host launched through "dotnet exec".</summary>
        NetCore,
        /// <summary>A .NET Framework application: cannot be previewed (the own host needs .NET).</summary>
        NetFramework,
    }

    /// <summary>Everything needed to launch the preview host for an application.</summary>
    public sealed class PreviewerParameters
    {
        public PreviewerRuntime Runtime { get; set; }

        /// <summary>
        /// Avalonia.Designer.HostApp.dll, from $(AvaloniaPreviewerNetCoreToolPath). Used only as a library: the preview
        /// host takes the runtime XAML compiler from it.
        /// </summary>
        public string PreviewerPath { get; set; } = "";

        /// <summary>$(TargetDir) of the runnable (executable) project.</summary>
        public string TargetDir { get; set; } = "";

        /// <summary>$(TargetName) of the runnable project.</summary>
        public string TargetName { get; set; } = "";

        /// <summary>$(TargetPath) of the runnable project: the app the previewer boots.</summary>
        public string TargetPath { get; set; } = "";

        /// <summary>$(TargetPath) of the project that contains the XAML file (may be a library).</summary>
        public string XamlAssemblyPath { get; set; } = "";

        public string WorkingDirectory { get; set; } = "";

        /// <summary>
        /// AvaloniaVs.PreviewHost.dll: avaloniavs' own preview host for Avalonia 12 (renders the XAML, talks over a named
        /// pipe). The hosts for Avalonia 11 live next to it (see <see cref="ResolvePreviewHost"/>).
        /// </summary>
        public string PreviewHostPath
        {
            get => string.IsNullOrEmpty(_previewHostPath) ? DefaultPreviewHostPath : _previewHostPath;
            set => _previewHostPath = value;
        }

        private string _previewHostPath = "";

        /// <summary>PreviewHost\AvaloniaVs.PreviewHost.dll next to this assembly: where the VSIX, the server and the tests ship it.</summary>
        public static string DefaultPreviewHostPath =>
            Path.Combine(Path.GetDirectoryName(typeof(PreviewerParameters).Assembly.Location) ?? "", "PreviewHost", "AvaloniaVs.PreviewHost.dll");

        /// <summary>
        /// Parent folder of the shadow copies (<see cref="ShadowCopy"/>). Environment variables are expanded. Null or empty:
        /// %TEMP%valoniavs-previewer-shadow. Lets locked-down machines (AppLocker/WDAC rules that forbid running code
        /// from %TEMP%) move the copies to an allowed folder.
        /// </summary>
        public string? ShadowCopyRoot { get; set; }

        /// <summary>Path to dotnet.exe. When null, it is located automatically.</summary>
        public string? DotNetHostPath { get; set; }

        /// <summary>
        /// Hold the host before the app's code runs until a debugger attaches (at most this many seconds; 0 = don't wait).
        /// </summary>
        public int WaitForDebuggerSeconds { get; set; }

        public PreviewerParameters Clone() => (PreviewerParameters)MemberwiseClone();

        /// <summary>The MSBuild property that holds the designer host path for the given runtime.</summary>
        public static string PreviewerPathProperty(PreviewerRuntime runtime) =>
            runtime == PreviewerRuntime.NetCore ? "AvaloniaPreviewerNetCoreToolPath" : "AvaloniaPreviewerNetFullToolPath";

        /// <summary>Guesses the runtime of a project from $(TargetFrameworkIdentifier) or $(TargetFramework).</summary>
        public static PreviewerRuntime DetectRuntime(string? targetFrameworkIdentifier, string? targetFramework)
        {
            if (!string.IsNullOrEmpty(targetFrameworkIdentifier))
                return targetFrameworkIdentifier!.Equals(".NETFramework", StringComparison.OrdinalIgnoreCase)
                    ? PreviewerRuntime.NetFramework
                    : PreviewerRuntime.NetCore;
            var tfm = targetFramework ?? "";
            // net4x / net4xx TFMs are .NET Framework; net5.0+ and netcoreapp are .NET (Core).
            if (tfm.StartsWith("net4", StringComparison.OrdinalIgnoreCase) && !tfm.Contains("."))
                return PreviewerRuntime.NetFramework;
            return PreviewerRuntime.NetCore;
        }

        /// <summary>The application's Avalonia version, from Avalonia.Base.dll in its output folder (null: not found).</summary>
        public Version? ReadAvaloniaVersion()
        {
            var path = Path.Combine(TargetDir ?? "", "Avalonia.Base.dll");
            try
            {
                return File.Exists(path) ? System.Reflection.AssemblyName.GetAssemblyName(path).Version : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// The preview host for this application, by its Avalonia version and runtime:
        /// Avalonia 12 (.NET): <see cref="PreviewHostPath"/>;
        /// Avalonia 11 on .NET: PreviewHost\a11-netcore\AvaloniaVs.PreviewHost.Avalonia11.dll;
        /// Avalonia 11 on .NET Framework: PreviewHost\a11-netfx\AvaloniaVs.PreviewHost.Avalonia11.exe (a11-netfx-x86 for
        /// x86-only apps). Error: why the application can't be previewed.
        /// </summary>
        public (string? Path, bool IsExecutable, string? Error) ResolvePreviewHost()
        {
            var version = ReadAvaloniaVersion();
            var dir = Path.GetDirectoryName(Path.GetFullPath(PreviewHostPath)) ?? "";
            if (version != null && version.Major < 11)
                return (null, false, $"Avalonia {version} is not supported: the previewer needs Avalonia 11 or later.");
            if (version != null && version.Major == 11)
            {
                if (Runtime == PreviewerRuntime.NetFramework)
                {
                    var x86 = DotNetHostLocator.ReadPlatform(TargetPath) == AssemblyPlatform.X86;
                    return (Path.Combine(dir, x86 ? "a11-netfx-x86" : "a11-netfx", "AvaloniaVs.PreviewHost.Avalonia11.exe"), true, null);
                }
                return (Path.Combine(dir, "a11-netcore", "AvaloniaVs.PreviewHost.Avalonia11.dll"), false, null);
            }
            if (Runtime == PreviewerRuntime.NetFramework)
                return (null, false, "Avalonia 12 and later do not run on .NET Framework: nothing to preview.");
            return (PreviewHostPath, false, null);
        }

        /// <summary>Returns a list of human-readable problems, empty when the parameters look usable.</summary>
        public IReadOnlyList<string> Validate()
        {
            var problems = new List<string>();
            if (string.IsNullOrEmpty(PreviewerPath))
                problems.Add($"$({PreviewerPathProperty(Runtime)}) is not defined. Does the project reference the Avalonia package?");
            else if (!File.Exists(PreviewerPath))
                problems.Add($"Designer host not found: {PreviewerPath}. Restore NuGet packages and build the project.");
            if (string.IsNullOrEmpty(TargetPath) || !File.Exists(TargetPath))
                problems.Add($"Output assembly not found: {TargetPath}. Build the project first.");
            if (Runtime == PreviewerRuntime.NetCore)
            {
                foreach (var file in new[] { RuntimeConfigPath, DepsFilePath }.Where(f => !File.Exists(f)))
                    problems.Add($"Required file not found: {file}");
            }
            return problems;
        }

        public string RuntimeConfigPath => Path.Combine(TargetDir, TargetName + ".runtimeconfig.json");
        public string DepsFilePath => Path.Combine(TargetDir, TargetName + ".deps.json");
    }
}
