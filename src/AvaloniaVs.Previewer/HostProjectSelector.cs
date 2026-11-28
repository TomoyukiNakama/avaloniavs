using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AvaloniaVs.Previewer
{
    /// <summary>What the selector needs to know about one project of the solution.</summary>
    public sealed class ProjectDescriptor
    {
        public string FilePath { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsExecutable { get; set; }
        public bool UsesAvalonia { get; set; }
        public bool IsTestProject { get; set; }
        /// <summary>Full paths of directly referenced projects (ProjectReference items).</summary>
        public IReadOnlyCollection<string> ProjectReferences { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// Picks the executable project that hosts a XAML file in the previewer. The designer host boots an Avalonia app
    /// and loads the XAML's assembly into it, so the best host is an app that (transitively) references the XAML's
    /// project. Test projects often reference Avalonia (e.g. Avalonia.Headless) and are executables too, but make
    /// poor hosts, so they only come last.
    /// </summary>
    public static class HostProjectSelector
    {
        public static IReadOnlyList<ProjectDescriptor> Rank(
            IReadOnlyCollection<ProjectDescriptor> projects,
            string xamlProjectPath,
            string? startupProjectPath)
        {
            var byPath = new Dictionary<string, ProjectDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in projects) byPath[Normalize(p.FilePath)] = p;
            var xamlKey = Normalize(xamlProjectPath);
            var startupKey = startupProjectPath == null ? null : Normalize(startupProjectPath);

            int Score(ProjectDescriptor p)
            {
                var key = Normalize(p.FilePath);
                var score = 0;
                if (string.Equals(key, xamlKey, StringComparison.OrdinalIgnoreCase)) score += 1000; // the XAML's own app
                else if (References(p, xamlKey, byPath)) score += 500;
                if (string.Equals(key, startupKey, StringComparison.OrdinalIgnoreCase)) score += 100;
                if (p.IsTestProject) score -= 2000;
                return score;
            }

            return projects
                .Where(p => p.IsExecutable && p.UsesAvalonia)
                .Select((p, index) => (Project: p, Score: Score(p), Index: index))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Index) // keep solution order for ties
                .Select(x => x.Project)
                .ToList();
        }

        private static bool References(ProjectDescriptor from, string targetKey, Dictionary<string, ProjectDescriptor> byPath)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<ProjectDescriptor>();
            queue.Enqueue(from);
            while (queue.Count > 0)
            {
                foreach (var reference in queue.Dequeue().ProjectReferences)
                {
                    var key = Normalize(reference);
                    if (string.Equals(key, targetKey, StringComparison.OrdinalIgnoreCase)) return true;
                    if (visited.Add(key) && byPath.TryGetValue(key, out var next)) queue.Enqueue(next);
                }
            }
            return false;
        }

        private static readonly Regex ProjectReferenceRegex =
            new Regex("<ProjectReference\\s+Include\\s*=\\s*\"([^\"]+)\"", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Reads ProjectReference items straight from the project file (items using MSBuild properties are skipped).</summary>
        public static IReadOnlyCollection<string> ReadProjectReferences(string projectFilePath)
        {
            try
            {
                var dir = Path.GetDirectoryName(projectFilePath) ?? "";
                return ProjectReferenceRegex.Matches(File.ReadAllText(projectFilePath))
                    .Cast<Match>()
                    .Select(m => m.Groups[1].Value)
                    .SelectMany(v => v.Split(';'))
                    .Select(v => v.Trim())
                    .Where(v => v.Length > 0 && v.IndexOf("$(", StringComparison.Ordinal) < 0)
                    // Project files use '\' whatever the platform; MSBuild accepts it on Linux and macOS too.
                    .Select(v => Path.DirectorySeparatorChar == '\\' ? v : v.Replace('\\', Path.DirectorySeparatorChar))
                    .Select(v => Path.GetFullPath(Path.Combine(dir, v)))
                    .ToList();
            }
            catch (Exception)
            {
                return Array.Empty<string>();
            }
        }

        private static string Normalize(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path;
            }
        }
    }
}
