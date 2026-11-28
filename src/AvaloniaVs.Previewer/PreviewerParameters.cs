using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AvaloniaVs.Previewer
{
    /// <summary>How the designer host shows the preview (AvaloniaRider's "Previewer method" setting).</summary>
    public enum PreviewerMethod
    {
        /// <summary>Frames are sent to the IDE over the tcp-bson connection and drawn there.</summary>
        AvaloniaRemote,
        /// <summary>The host serves the preview as a web page (open it in a browser); the IDE only sends XAML.</summary>
        Html,
    }

    public enum PreviewerRuntime
    {
        /// <summary>The designer host is a .NET (Core) dll launched through "dotnet exec".</summary>
        NetCore,
        /// <summary>The designer host is a .NET Framework exe launched directly.</summary>
        NetFramework,
    }

    /// <summary>Everything needed to launch Avalonia's designer host. Mirrors AvaloniaPreviewerParameters in AvaloniaRider.</summary>
    public sealed class PreviewerParameters
    {
        public PreviewerRuntime Runtime { get; set; }

        /// <summary>Avalonia.Designer.HostApp.dll (NetCore) or .exe (NetFramework). From $(AvaloniaPreviewerNetCoreToolPath) / $(AvaloniaPreviewerNetFullToolPath).</summary>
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
        /// AvaloniaVs.DesignerHook.dll, loaded into .NET (Core) hosts as a startup hook to support Ctrl+Click
        /// navigation. Null disables it.
        /// </summary>
        public string? DesignerHookPath { get; set; }

        /// <summary>
        /// Parent folder of the shadow copies (<see cref="ShadowCopy"/>). Environment variables are expanded. Null or empty:
        /// %TEMP%valoniavs-previewer-shadow. Lets locked-down machines (AppLocker/WDAC rules that forbid running code
        /// from %TEMP%) move the copies to an allowed folder.
        /// </summary>
        public string? ShadowCopyRoot { get; set; }

        /// <summary>Path to dotnet.exe. When null, it is located automatically.</summary>
        public string? DotNetHostPath { get; set; }

        public PreviewerMethod Method { get; set; } = PreviewerMethod.AvaloniaRemote;

        /// <summary>
        /// Hold the host before the app's code runs until a debugger attaches (at most this many seconds; 0 = don't wait).
        /// Needs <see cref="DesignerHookPath"/> (.NET hosts only).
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
