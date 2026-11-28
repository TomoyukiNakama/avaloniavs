using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AvaloniaVs.LanguageService
{
    /// <summary>
    /// Finds the file on disk behind an image reference written in XAML, the way Avalonia resolves it at run time:
    /// "avares://Assembly/Assets/a.png" (an AvaloniaResource of that assembly's project), "/Assets/a.png" (from the root of
    /// the XAML file's project), "Assets/a.png" (next to the XAML file) or a plain file path. Http(s) and resources that
    /// can't be mapped to a project folder return null.
    /// </summary>
    public static class ImageSourceResolver
    {
        private static readonly ConcurrentDictionary<string, string?> ProjectByAssembly = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        private static readonly string[] SkippedFolders = { "bin", "obj", "node_modules", ".git", ".vs", "packages" };

        public static string? Resolve(string source, string xamlFilePath)
        {
            if (string.IsNullOrWhiteSpace(source) || string.IsNullOrEmpty(xamlFilePath)) return null;
            source = source.Trim();
            var xamlDir = Path.GetDirectoryName(Path.GetFullPath(xamlFilePath)) ?? "";
            var project = FindProjectFile(xamlDir);
            var projectDir = project == null ? xamlDir : Path.GetDirectoryName(project)!;

            try
            {
                if (source.StartsWith("avares://", StringComparison.OrdinalIgnoreCase))
                {
                    var rest = source.Substring("avares://".Length);
                    var slash = rest.IndexOf('/');
                    if (slash <= 0) return null;
                    var assembly = Uri.UnescapeDataString(rest.Substring(0, slash));
                    var path = Uri.UnescapeDataString(rest.Substring(slash + 1));
                    var dir = project != null && AssemblyNameOf(project).Equals(assembly, StringComparison.OrdinalIgnoreCase)
                        ? projectDir
                        : FindProjectDirectory(assembly, projectDir);
                    return dir == null ? null : Existing(Path.Combine(dir, ToLocal(path)));
                }
                if (source.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                    return Existing(new Uri(source).LocalPath);
                if (source.IndexOf("://", StringComparison.Ordinal) >= 0) return null; // http, resm, ...
                if (Path.IsPathRooted(source) && source.Length > 2 && source[1] == ':')
                    return Existing(source); // C:\...
                if (source.StartsWith("/", StringComparison.Ordinal))
                    return Existing(Path.Combine(projectDir, ToLocal(source.TrimStart('/'))));
                return Existing(Path.Combine(xamlDir, ToLocal(source))) ?? Existing(Path.Combine(projectDir, ToLocal(source)));
            }
            catch (Exception e) when (e is ArgumentException || e is UriFormatException || e is IOException || e is UnauthorizedAccessException || e is NotSupportedException)
            {
                return null;
            }
        }

        private static string ToLocal(string path) => path.Replace('/', Path.DirectorySeparatorChar);

        private static string? Existing(string path)
        {
            var full = Path.GetFullPath(path);
            return File.Exists(full) ? full : null;
        }

        /// <summary>The nearest *.csproj at or above <paramref name="directory"/>.</summary>
        private static string? FindProjectFile(string directory)
        {
            for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent)
            {
                var project = dir.EnumerateFiles("*.csproj").FirstOrDefault() ?? dir.EnumerateFiles("*.fsproj").FirstOrDefault();
                if (project != null) return project.FullName;
            }
            return null;
        }

        private static string AssemblyNameOf(string projectFile)
        {
            try
            {
                var match = Regex.Match(File.ReadAllText(projectFile), @"<AssemblyName>\s*([^<$]+?)\s*</AssemblyName>");
                if (match.Success) return match.Groups[1].Value;
            }
            catch (IOException)
            {
            }
            return Path.GetFileNameWithoutExtension(projectFile);
        }

        /// <summary>The folder of the project that builds <paramref name="assembly"/>, searched below the solution/repository root.</summary>
        private static string? FindProjectDirectory(string assembly, string nearDirectory)
        {
            var root = FindRoot(nearDirectory);
            var key = root + "|" + assembly;
            return ProjectByAssembly.GetOrAdd(key, _ =>
            {
                foreach (var project in EnumerateProjects(root, depth: 0))
                {
                    if (AssemblyNameOf(project).Equals(assembly, StringComparison.OrdinalIgnoreCase)) return Path.GetDirectoryName(project);
                }
                return null;
            });
        }

        private static string FindRoot(string directory)
        {
            for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent)
            {
                if (dir.EnumerateFiles("*.sln").Any() || dir.EnumerateFiles("*.slnx").Any() || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                    return dir.FullName;
            }
            return directory;
        }

        private static IEnumerable<string> EnumerateProjects(string directory, int depth)
        {
            if (depth > 6) yield break;
            string[] projects, children;
            try
            {
                projects = Directory.GetFiles(directory, "*.csproj").Concat(Directory.GetFiles(directory, "*.fsproj")).ToArray();
                children = Directory.GetDirectories(directory);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var project in projects) yield return project;
            foreach (var child in children)
            {
                if (SkippedFolders.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)) continue;
                foreach (var project in EnumerateProjects(child, depth + 1)) yield return project;
            }
        }
    }
}
