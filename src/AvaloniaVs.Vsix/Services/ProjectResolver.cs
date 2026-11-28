using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaVs.Previewer;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Shell.Interop;

namespace AvaloniaVs.Services
{
    internal sealed class PreviewerSetupException : Exception
    {
        public PreviewerSetupException(string message) : base(message) { }
    }

    /// <summary>A loaded project in the current solution.</summary>
    internal sealed class VsProject
    {
        public VsProject(IVsHierarchy hierarchy, string name, string filePath)
        {
            Hierarchy = hierarchy;
            Name = name;
            FilePath = filePath;
        }

        public IVsHierarchy Hierarchy { get; }
        public string Name { get; }
        public string FilePath { get; }
        public string Directory => Path.GetDirectoryName(FilePath)!;

        /// <summary>Reads an evaluated MSBuild property for the active configuration. UI thread only.</summary>
        public string? GetProperty(string name)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Hierarchy is IVsBuildPropertyStorage storage)) return null;
            foreach (var config in new[] { ActiveConfigurationName, null })
            {
                if (storage.GetPropertyValue(name, config, (uint)_PersistStorageType.PST_PROJECT_FILE, out var value) == VSConstants.S_OK
                    && !string.IsNullOrEmpty(value))
                    return value;
            }
            return null;
        }

        /// <summary>"Debug|AnyCPU"-style name of the active configuration, or null.</summary>
        public string? ActiveConfigurationName
        {
            get
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    if (Hierarchy.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_ExtObject, out var ext) == VSConstants.S_OK
                        && ext is EnvDTE.Project project)
                    {
                        var config = project.ConfigurationManager?.ActiveConfiguration;
                        if (config != null) return $"{config.ConfigurationName}|{config.PlatformName}";
                    }
                }
                catch (Exception)
                {
                    // Some project types don't expose a DTE configuration manager.
                }
                return null;
            }
        }

        public string? Configuration => ActiveConfigurationName?.Split('|')[0];

        public bool IsExecutable
        {
            get
            {
                var type = GetProperty("OutputType");
                return string.Equals(type, "Exe", StringComparison.OrdinalIgnoreCase)
                       || string.Equals(type, "WinExe", StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool UsesAvalonia =>
            !string.IsNullOrEmpty(GetProperty("AvaloniaPreviewerNetCoreToolPath"))
            || !string.IsNullOrEmpty(GetProperty("AvaloniaPreviewerNetFullToolPath"));

        public override string ToString() => Name;
    }

    /// <summary>
    /// Finds the projects involved in previewing a XAML file and computes the designer host parameters.
    /// The VS counterpart of AvaloniaRider's AvaloniaRiderProjectModelHost + MsBuildParameterCollector.
    /// </summary>
    internal static class ProjectResolver
    {
        private static readonly string[] RunnableProperties =
        {
            "AvaloniaPreviewerNetCoreToolPath", "AvaloniaPreviewerNetFullToolPath", "TargetDir", "TargetName", "TargetPath",
            "TargetFrameworkIdentifier", "TargetFramework", "TargetFrameworks", "RunWorkingDirectory",
        };

        public static VsProject? FindProjectOfFile(string filePath)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(Package.GetGlobalService(typeof(SVsUIShellOpenDocument)) is IVsUIShellOpenDocument openDoc)) return null;
            if (openDoc.IsDocumentInAProject(filePath, out var hierarchy, out _, out _, out var found) != VSConstants.S_OK
                || found == 0 || hierarchy == null)
                return null;
            return Create(hierarchy);
        }

        public static IReadOnlyList<VsProject> GetAllProjects()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var result = new List<VsProject>();
            if (!(Package.GetGlobalService(typeof(SVsSolution)) is IVsSolution solution)) return result;
            var empty = Guid.Empty;
            if (solution.GetProjectEnum((uint)__VSENUMPROJFLAGS.EPF_LOADEDINSOLUTION, ref empty, out var enumerator) != VSConstants.S_OK)
                return result;
            var buffer = new IVsHierarchy[1];
            while (enumerator.Next(1, buffer, out var fetched) == VSConstants.S_OK && fetched == 1)
            {
                var project = Create(buffer[0]);
                if (project != null) result.Add(project);
            }
            return result;
        }

        public static VsProject? GetStartupProject()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Package.GetGlobalService(typeof(SVsSolutionBuildManager)) is IVsSolutionBuildManager manager
                && manager.get_StartupProject(out var hierarchy) == VSConstants.S_OK && hierarchy != null)
                return Create(hierarchy);
            return null;
        }

        public static string? GetSolutionDirectory()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (Package.GetGlobalService(typeof(SVsSolution)) is IVsSolution solution
                && solution.GetSolutionInfo(out var dir, out _, out _) == VSConstants.S_OK)
                return dir;
            return null;
        }

        /// <summary>
        /// Avalonia executables that can host the XAML file, best candidate first (see HostProjectSelector): the XAML's
        /// own project when it is an app, then apps referencing it, then the rest; test projects last.
        /// </summary>
        public static IReadOnlyList<VsProject> GetRunnableCandidates(VsProject xamlProject)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var all = GetAllProjects().ToList();
            if (!all.Any(p => string.Equals(p.FilePath, xamlProject.FilePath, StringComparison.OrdinalIgnoreCase)))
                all.Insert(0, xamlProject);

            var descriptors = new Dictionary<ProjectDescriptor, VsProject>();
            foreach (var project in all)
            {
                var executable = project.IsExecutable;
                descriptors[new ProjectDescriptor
                {
                    FilePath = project.FilePath,
                    Name = project.Name,
                    IsExecutable = executable,
                    UsesAvalonia = executable && project.UsesAvalonia,
                    IsTestProject = string.Equals(project.GetProperty("IsTestProject"), "true", StringComparison.OrdinalIgnoreCase),
                    ProjectReferences = HostProjectSelector.ReadProjectReferences(project.FilePath),
                }] = project;
            }

            return HostProjectSelector.Rank(descriptors.Keys.ToList(), xamlProject.FilePath, GetStartupProject()?.FilePath)
                .Select(d => descriptors[d])
                .ToList();
        }

        /// <summary>
        /// Path of the XAML file inside its project, e.g. "/Views/MainWindow.axaml" (what Avalonia's
        /// UpdateXamlMessage.XamlFileProjectPath expects; used to resolve relative resources).
        /// </summary>
        public static string GetProjectRelativePath(VsProject project, string filePath)
        {
            var dir = project.Directory.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(filePath);
            var relative = full.StartsWith(dir, StringComparison.OrdinalIgnoreCase) ? full.Substring(dir.Length) : Path.GetFileName(full);
            return "/" + relative.Replace('\\', '/');
        }

        public static async Task<PreviewerParameters> CreateParametersAsync(
            VsProject runnable, VsProject xamlProject, PreviewerOptions options, CancellationToken ct)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(ct);

            // 1. Fast path: the project system's evaluation of the active configuration.
            var props = RunnableProperties.ToDictionary(n => n, n => runnable.GetProperty(n) ?? "", StringComparer.OrdinalIgnoreCase);
            var xamlAssembly = ReferenceEquals(runnable, xamlProject) || runnable.FilePath == xamlProject.FilePath
                ? props["TargetPath"]
                : xamlProject.GetProperty("TargetPath") ?? "";
            var configuration = runnable.Configuration;
            var xamlConfiguration = xamlProject.Configuration;
            var solutionDir = GetSolutionDirectory();

            // 2. Fallback: "dotnet msbuild -getProperty", e.g. for multi-targeted projects whose outer evaluation has
            //    no TargetPath. Rider does the same through its MSBuild evaluator.
            await TaskScheduler.Default;
            if (string.IsNullOrEmpty(props["TargetPath"]) || string.IsNullOrEmpty(props["TargetName"]))
            {
                var global = new Dictionary<string, string>();
                if (configuration != null) global["Configuration"] = configuration;
                var tfm = FirstTargetFramework(props["TargetFramework"], props["TargetFrameworks"]);
                if (tfm != null) global["TargetFramework"] = tfm;
                OutputLog.Write($"{runnable.Name}: reading properties with dotnet msbuild ({string.Join(", ", global.Select(p => p.Key + "=" + p.Value))})");
                var evaluated = await MsBuildPropertyReader.ReadAsync(runnable.FilePath, RunnableProperties, global, ct);
                foreach (var pair in evaluated) props[pair.Key] = pair.Value;
            }
            if (string.IsNullOrEmpty(xamlAssembly))
            {
                var global = new Dictionary<string, string>();
                if (xamlConfiguration != null) global["Configuration"] = xamlConfiguration;
                var tfm = FirstTargetFramework(props["TargetFramework"], null);
                if (tfm != null) global["TargetFramework"] = tfm;
                var evaluated = await MsBuildPropertyReader.ReadAsync(xamlProject.FilePath, new[] { "TargetPath" }, global, ct);
                xamlAssembly = evaluated.TryGetValue("TargetPath", out var tp) ? tp : "";
            }

            var runtime = PreviewerParameters.DetectRuntime(props["TargetFrameworkIdentifier"], props["TargetFramework"]);
            var previewerPath = props[PreviewerParameters.PreviewerPathProperty(runtime)];
            if (string.IsNullOrEmpty(previewerPath))
                throw new PreviewerSetupException(
                    $"Project '{runnable.Name}' doesn't define $({PreviewerParameters.PreviewerPathProperty(runtime)}). " +
                    "Make sure it references the Avalonia NuGet package and that packages are restored.");

            var targetDir = props["TargetDir"];
            var workingDirectory = options.WorkingDirectory == WorkingDirectoryKind.SolutionDirectory && !string.IsNullOrEmpty(solutionDir)
                ? solutionDir!
                : !string.IsNullOrEmpty(props["RunWorkingDirectory"]) ? props["RunWorkingDirectory"] : targetDir;

            return new PreviewerParameters
            {
                Runtime = runtime,
                PreviewerPath = Path.GetFullPath(previewerPath),
                TargetDir = targetDir,
                TargetName = props["TargetName"],
                TargetPath = props["TargetPath"],
                XamlAssemblyPath = xamlAssembly,
                WorkingDirectory = workingDirectory,
            };
        }

        private static string? FirstTargetFramework(string? targetFramework, string? targetFrameworks)
        {
            if (!string.IsNullOrEmpty(targetFramework)) return targetFramework;
            return (targetFrameworks ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim()).FirstOrDefault(t => t.Length > 0);
        }

        private static VsProject? Create(IVsHierarchy hierarchy)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!(hierarchy is IVsProject project)) return null;
            if (project.GetMkDocument(VSConstants.VSITEMID_ROOT, out var path) != VSConstants.S_OK || string.IsNullOrEmpty(path)) return null;
            if (!File.Exists(path)) return null; // solution folders, misc files, etc.
            hierarchy.GetProperty(VSConstants.VSITEMID_ROOT, (int)__VSHPROPID.VSHPROPID_Name, out var nameObj);
            return new VsProject(hierarchy, nameObj as string ?? Path.GetFileNameWithoutExtension(path), path);
        }
    }
}
