using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AvaloniaVs.LanguageService
{
    /// <summary>
    /// The properties that styles anywhere in a set of directories set (<c>&lt;Setter Property="..."&gt;</c> in any
    /// XAML file: App.axaml, style and theme files, other views). An attribute that repeats a default value is not
    /// redundant when a style may set that property: it can be there to win over the style. The files are read
    /// again when one of them changes, at most every few seconds.
    /// </summary>
    public sealed class ProjectStyleScanner
    {
        private static readonly Regex Setter = new Regex(@"<Setter\s[^>]*?\bProperty\s*=\s*[""']([^""']+)[""']", RegexOptions.Compiled);
        private static readonly string[] Extensions = { ".axaml", ".xaml", ".paml" };
        private static readonly string[] Skipped = { "bin", "obj", "node_modules", ".git", ".vs", ".vscode" };
        private const int MaxFiles = 3000;

        private readonly List<string> _directories;
        private readonly object _lock = new object();
        private HashSet<string> _properties = new HashSet<string>(StringComparer.Ordinal);
        private string _stamp = "";
        private DateTime _checkedUtc;

        public ProjectStyleScanner(IEnumerable<string> directories) =>
            _directories = directories.Where(d => !string.IsNullOrEmpty(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>
        /// A scanner for the files around a document: from the folder of its solution or repository when there is one
        /// a few levels up (the application's styles are often in another project), else from its project's folder.
        /// </summary>
        public static ProjectStyleScanner ForDocument(string filePath)
        {
            string? project = null;
            try
            {
                var levels = 0;
                for (var dir = Path.GetDirectoryName(filePath); !string.IsNullOrEmpty(dir) && levels < 8; dir = Path.GetDirectoryName(dir), levels++)
                {
                    if (Directory.EnumerateFiles(dir, "*.sln*").Any() || Directory.Exists(Path.Combine(dir, ".git"))) return new ProjectStyleScanner(new[] { dir! });
                    if (project == null && Directory.EnumerateFiles(dir, "*.csproj").Any()) project = dir;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
            return new ProjectStyleScanner(new[] { project ?? Path.GetDirectoryName(filePath) ?? "" });
        }

        public ISet<string> Get()
        {
            lock (_lock)
            {
                if (DateTime.UtcNow - _checkedUtc < TimeSpan.FromSeconds(3)) return _properties;
                _checkedUtc = DateTime.UtcNow;
                var files = Files().ToList();
                var stamp = files.Count + ":" + (files.Count == 0 ? 0 : files.Max(f => SafeTicks(f)));
                if (stamp == _stamp) return _properties;
                var properties = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in files)
                {
                    try
                    {
                        foreach (Match m in Setter.Matches(File.ReadAllText(file))) properties.Add(m.Groups[1].Value);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        // being written: next time
                    }
                }
                _properties = properties;
                _stamp = stamp;
                return _properties;
            }
        }

        private static long SafeTicks(string file)
        {
            try
            {
                return File.GetLastWriteTimeUtc(file).Ticks;
            }
            catch (IOException)
            {
                return 0;
            }
        }

        private IEnumerable<string> Files()
        {
            var count = 0;
            var pending = new Stack<string>(_directories.Where(Directory.Exists));
            while (pending.Count > 0 && count < MaxFiles)
            {
                var dir = pending.Pop();
                string[] files, children;
                try
                {
                    files = Directory.GetFiles(dir);
                    children = Directory.GetDirectories(dir);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (var file in files)
                {
                    if (!Extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                    count++;
                    yield return file;
                }
                foreach (var child in children)
                {
                    if (!Skipped.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)) pending.Push(child);
                }
            }
        }
    }
}
